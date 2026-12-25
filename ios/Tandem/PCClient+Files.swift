import Foundation

/// Plik czekający na PC na pobranie przez iPhone'a.
struct OutboxEntry: Decodable, Identifiable, Equatable {
    let id: String
    let name: String
    let size: Int64
}

/// Przekazuje postęp wysyłania (0...1) z URLSession.
final class UploadProgressDelegate: NSObject, URLSessionTaskDelegate {
    private let onProgress: ((Double) -> Void)?

    init(onProgress: ((Double) -> Void)?) {
        self.onProgress = onProgress
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didSendBodyData bytesSent: Int64,
                    totalBytesSent: Int64, totalBytesExpectedToSend: Int64) {
        guard totalBytesExpectedToSend > 0 else { return }
        onProgress?(Double(totalBytesSent) / Double(totalBytesExpectedToSend))
    }

    // Delegat zadania dostaje pytanie o certyfikat przed sesją – to samo przypinanie co w TLSPin.
    func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let (disposition, credential) = TLSPin.evaluate(challenge)
        completionHandler(disposition, credential)
    }
}

extension PCClient {
    static let filenameHeader = "X-Tandem-Filename"
    /// "1" = plik zamówiony z okna PC (galeria) – PC nie pokazuje dymka.
    static let quietHeader = "X-Tandem-Quiet"
    /// "cache" = do pamięci podręcznej PC (przeciąganie z galerii) – bez historii.
    static let storeHeader = "X-Tandem-Store"
    /// "1" = PC nie zmienia pliku (części Live Photo – PC sam je łączy).
    static let rawHeader = "X-Tandem-Raw"
    /// Przepustka z `askToReceive`, gdy komputer pyta o zgodę na pliki.
    static let ticketHeader = "X-Tandem-Ticket"

    /// Długie połączenia na pliki (duże filmy) - osobna sesja z luźnymi limitami czasu.
    private static let transferSession: URLSession = {
        let config = URLSessionConfiguration.default
        config.timeoutIntervalForRequest = 60
        config.timeoutIntervalForResource = 6 * 60 * 60
        return TLSPin.session(config)
    }()

    /// Szybkie sprawdzenie, który adres PC odpowiada.
    static func ping(_ pairing: Pairing) async throws -> String {
        let r = try await request(pairing, method: "GET", path: "/api/ping")
        guard r.status == 200 else { throw PCClientError.badResponse(r.status) }
        return r.ip
    }

    /// Pyta komputer, czy przyjmie całą paczkę. Zwraca przepustkę (nil = komputer nie pyta albo to starszy Tandem).
    static func askToReceive(names: [String], size: Int64, ip: String, pairing: Pairing) async throws -> String? {
        struct Question: Encodable { let names: [String]; let count: Int; let size: Int64 }
        struct Answer: Decodable { let answer: String; let ticket: String? }
        guard let url = pairing.url(ip: ip, path: "/api/files/request") else { throw PCClientError.needsRepair }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.timeoutInterval = 70 // komputer czeka na kliknięcie 50 s
        request.setValue(pairing.token, forHTTPHeaderField: tokenHeader)
        request.setValue("application/json; charset=utf-8", forHTTPHeaderField: "Content-Type")
        request.httpBody = try JSONEncoder().encode(Question(names: Array(names.prefix(5)), count: names.count, size: size))
        let (data, response) = try await transferSession.data(for: request)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        if status == 401 { throw PCClientError.unauthorized }
        if status == 404 { return nil }
        guard status == 200 else { throw PCClientError.badResponse(status) }
        let answer = try JSONDecoder().decode(Answer.self, from: data)
        switch answer.answer {
        case "yes": return answer.ticket
        case "no": throw TransferError.rejected
        default: throw TransferError.noAnswer
        }
    }

    /// Wysyła plik prosto z dysku (strumieniowo - nie ładuje całości do pamięci).
    /// Zwraca nazwę, pod jaką PC zapisał plik (może się różnić, np. "zdjęcie (2).jpg").
    @discardableResult
    static func upload(fileURL: URL, name: String, ip: String, pairing: Pairing, quiet: Bool = false,
                       store: String? = nil, raw: Bool = false, ticket: String? = nil,
                       progress: ((Double) -> Void)? = nil) async throws -> String? {
        guard let url = pairing.url(ip: ip, path: "/api/files") else { throw PCClientError.needsRepair }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.setValue(pairing.token, forHTTPHeaderField: tokenHeader)
        request.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        // Nagłówki HTTP muszą być w ASCII - polskie znaki kodujemy jak w adresie URL.
        let encodedName = name.addingPercentEncoding(withAllowedCharacters: .alphanumerics) ?? "plik"
        request.setValue(encodedName, forHTTPHeaderField: filenameHeader)
        if quiet { request.setValue("1", forHTTPHeaderField: quietHeader) }
        if let store { request.setValue(store, forHTTPHeaderField: storeHeader) }
        if raw { request.setValue("1", forHTTPHeaderField: rawHeader) }
        if let ticket { request.setValue(ticket, forHTTPHeaderField: ticketHeader) }

        let delegate = UploadProgressDelegate(onProgress: progress)
        let (data, response) = try await transferSession.upload(for: request, fromFile: fileURL, delegate: delegate)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        if status == 401 { throw PCClientError.unauthorized }
        if status == 403 { throw TransferError.rejected }
        guard status == 200 else { throw PCClientError.badResponse(status) }
        struct Saved: Decodable { let savedAs: String }
        return (try? JSONDecoder().decode(Saved.self, from: data))?.savedAs
    }

    static func outbox(_ pairing: Pairing) async throws -> (ip: String, entries: [OutboxEntry]) {
        let r = try await request(pairing, method: "GET", path: "/api/outbox")
        guard r.status == 200 else { throw PCClientError.badResponse(r.status) }
        return (r.ip, try JSONDecoder().decode([OutboxEntry].self, from: r.data))
    }

    /// Pobiera plik z PC do folderu tymczasowego, z prawdziwą nazwą pliku.
    static func download(_ entry: OutboxEntry, ip: String, pairing: Pairing) async throws -> URL {
        let folder = FileManager.default.temporaryDirectory
            .appendingPathComponent("incoming/\(UUID().uuidString)", isDirectory: true)
        return try await download(path: "/api/outbox/\(entry.id)", name: entry.name, ip: ip, pairing: pairing, to: folder)
    }

    /// Plik z historii przesyłania (przeciąganie do innej aplikacji, od 0.9.21) – kolejki na PC nie zmienia.
    static func downloadTransfer(_ item: TransferItem, ip: String, pairing: Pairing, to folder: URL) async throws -> URL {
        try await download(path: "/api/transfers/\(item.id)/file", name: item.name, ip: ip, pairing: pairing, to: folder)
    }

    private static func download(path: String, name: String, ip: String, pairing: Pairing, to folder: URL) async throws -> URL {
        guard let url = pairing.url(ip: ip, path: path) else { throw PCClientError.needsRepair }
        var request = URLRequest(url: url)
        request.setValue(pairing.token, forHTTPHeaderField: tokenHeader)

        let (tempURL, response) = try await transferSession.download(for: request)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        if status == 401 { throw PCClientError.unauthorized }
        if status == 404 { throw TransferError.missingOnPC }
        guard status == 200 else { throw PCClientError.badResponse(status) }

        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let destination = folder.appendingPathComponent(name)
        try? FileManager.default.removeItem(at: destination)
        try FileManager.default.moveItem(at: tempURL, to: destination)
        return destination
    }

    static func removeFromOutbox(_ pairing: Pairing, id: String) async throws {
        _ = try await request(pairing, method: "DELETE", path: "/api/outbox/\(id)")
    }
}

enum TransferError: LocalizedError {
    case missingOnPC
    case noFiles
    case rejected
    case noAnswer

    var errorDescription: String? {
        switch self {
        case .missingOnPC: return "Tego pliku nie ma już na komputerze (usunięty albo przeniesiony)."
        case .noFiles: return "Nie wybrano żadnych plików."
        case .rejected: return "Komputer odrzucił pliki."
        case .noAnswer: return "Nikt nie kliknął „Przyjmij” na komputerze. Wyślij jeszcze raz."
        }
    }
}

/// "1 plik", "2 pliki", "5 plików".
func plikow(_ n: Int) -> String {
    if n == 1 { return "1 plik" }
    let last = n % 10, lastTwo = n % 100
    let few = (2...4).contains(last) && !(12...14).contains(lastTwo)
    return few ? "\(n) pliki" : "\(n) plików"
}
