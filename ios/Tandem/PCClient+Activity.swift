import Foundation

/// Wpis wspólnej historii schowka (na PC: ClipboardHistory).
struct ClipEntry: Codable, Identifiable, Equatable {
    let id: String
    /// "text" albo "image".
    let kind: String
    let text: String
    /// "pc" albo "phone".
    let source: String
    let at: Date
    var pinned: Bool

    var isImage: Bool { kind == "image" }
}

/// Plik z historii przesyłania na PC (zakładka Aktywność).
struct TransferItem: Codable, Identifiable, Equatable {
    let id: String
    /// "in" = z iPhone'a na PC, "out" = z PC na iPhone'a.
    let direction: String
    let name: String
    let size: Int64
    let at: Date
    let delivered: Bool
    let dismissed: Bool
    let exists: Bool
    /// Z PC, jeszcze nie odebrany – da się pobrać.
    let waiting: Bool
    let outboxId: String?
}

/// Daty z PC (.NET DateTimeOffset: do 7 cyfr ułamka sekundy) i nasze (ISO 8601).
enum PCDate {
    private static let fractional: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f
    }()

    private static let plain: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime]
        return f
    }()

    static func parse(_ text: String) -> Date? {
        // ".1234567" → ".123" (ISO8601DateFormatter zna tylko milisekundy).
        let trimmed = text.replacingOccurrences(of: #"(\.\d{3})\d+"#, with: "$1", options: .regularExpression)
        return fractional.date(from: trimmed) ?? plain.date(from: trimmed)
    }

    static func string(_ date: Date) -> String { fractional.string(from: date) }

    static let decoder: JSONDecoder = {
        let d = JSONDecoder()
        d.dateDecodingStrategy = .custom { decoder in
            let container = try decoder.singleValueContainer()
            let text = try container.decode(String.self)
            guard let date = PCDate.parse(text) else {
                throw DecodingError.dataCorruptedError(in: container, debugDescription: "Zła data: \(text)")
            }
            return date
        }
        return d
    }()

    static let encoder: JSONEncoder = {
        let e = JSONEncoder()
        e.dateEncodingStrategy = .custom { date, encoder in
            var container = encoder.singleValueContainer()
            try container.encode(PCDate.string(date))
        }
        return e
    }()
}

extension PCClient {
    private struct ClipboardPush: Encodable {
        let text: String
        let force: Bool
        /// PC też ma coś nowego: tylko do historii, bez nadpisywania jego schowka (od 0.9.15).
        let historyOnly: Bool
        /// Ile sekund temu to skopiowano (rzecz czekała na połączenie). nil = przed chwilą. Od 0.14.0.
        var ageSeconds: Double?
    }

    /// newest = false: na komputerze skopiowano coś później, więc nasza rzecz jest tylko w historii (od 0.14.0).
    struct ApplyResult: Decodable {
        var applied: Bool?
        var newest: Bool?
    }

    /// Tekst do schowka PC. force = „Wklej na PC” (niezależnie od ustawienia na komputerze).
    /// Zwraca adres, który zadziałał, i czy PC wstawił tekst do swojego schowka.
    @discardableResult
    static func sendClipboard(_ pairing: Pairing, text: String, force: Bool, historyOnly: Bool = false, age: Double? = nil) async throws -> (ip: String, result: ApplyResult) {
        let body = try JSONEncoder().encode(ClipboardPush(text: text, force: force, historyOnly: historyOnly, ageSeconds: age))
        let r = try await request(pairing, method: "POST", path: "/api/clipboard", body: body)
        guard r.status == 200 else { throw PCClientError.badResponse(r.status) }
        return (r.ip, (try? JSONDecoder().decode(ApplyResult.self, from: r.data)) ?? ApplyResult())
    }

    /// Obraz do schowka PC (PNG/JPEG/HEIC).
    @discardableResult
    static func sendClipboardImage(_ pairing: Pairing, data: Data, force: Bool, historyOnly: Bool = false, age: Double? = nil) async throws -> ApplyResult {
        let ip = pairing.candidateIPs.first ?? ""
        var query: [String] = []
        if historyOnly { query.append("history=1") } else if force { query.append("force=1") }
        if let age { query.append("age=\(Int(age))") }
        guard let url = pairing.url(ip: ip, path: "/api/clipboard/image" + (query.isEmpty ? "" : "?" + query.joined(separator: "&"))) else {
            throw PCClientError.needsRepair
        }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.setValue(pairing.token, forHTTPHeaderField: tokenHeader)
        request.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        request.timeoutInterval = 30
        let (data, response) = try await pinnedSession.upload(for: request, from: data)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        if status == 401 { throw PCClientError.unauthorized }
        guard status == 200 else { throw PCClientError.badResponse(status) }
        return (try? JSONDecoder().decode(ApplyResult.self, from: data)) ?? ApplyResult()
    }

    static func clipboardHistory(_ pairing: Pairing) async throws -> (ip: String, items: [ClipEntry]) {
        let r = try await request(pairing, method: "GET", path: "/api/clipboard/history")
        guard r.status == 200 else { throw PCClientError.badResponse(r.status) }
        return (r.ip, try PCDate.decoder.decode([ClipEntry].self, from: r.data))
    }

    static func clipboardImage(_ pairing: Pairing, id: String) async throws -> Data {
        try await getData(pairing, path: "/api/clipboard/\(id)/image")
    }

    static func toggleClipPin(_ pairing: Pairing, id: String) async throws {
        _ = try await request(pairing, method: "POST", path: "/api/clipboard/\(id)/pin")
    }

    static func deleteClip(_ pairing: Pairing, id: String) async throws {
        _ = try await request(pairing, method: "DELETE", path: "/api/clipboard/\(id)")
    }

    /// Wpis z historii od razu do schowka PC.
    static func applyClipOnPC(_ pairing: Pairing, id: String) async throws {
        let r = try await request(pairing, method: "POST", path: "/api/clipboard/\(id)/apply")
        guard r.status == 200 else { throw PCClientError.badResponse(r.status) }
    }

    static func transfers(_ pairing: Pairing) async throws -> [TransferItem] {
        let r = try await request(pairing, method: "GET", path: "/api/transfers")
        guard r.status == 200 else { throw PCClientError.badResponse(r.status) }
        return try PCDate.decoder.decode([TransferItem].self, from: r.data)
    }

    static func transferThumb(_ pairing: Pairing, id: String) async throws -> Data {
        try await getData(pairing, path: "/api/transfers/\(id)/thumb")
    }

    /// GET z dłuższym limitem (obrazy), przez ostatni działający adres PC.
    static func getData(_ pairing: Pairing, path: String) async throws -> Data {
        let ip = pairing.candidateIPs.first ?? ""
        guard let url = pairing.url(ip: ip, path: path) else { throw PCClientError.needsRepair }
        var request = URLRequest(url: url)
        request.setValue(pairing.token, forHTTPHeaderField: tokenHeader)
        request.timeoutInterval = 20
        let (data, response) = try await pinnedSession.data(for: request)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        if status == 401 { throw PCClientError.unauthorized }
        guard status == 200 else { throw PCClientError.badResponse(status) }
        return data
    }
}
