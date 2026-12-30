import Foundation

enum PCClientError: LocalizedError {
    case notPaired
    case unreachable
    case unauthorized
    case badResponse(Int)
    case needsRepair

    /// Komputera po prostu nie widać (a nie: odmówił).
    static func isOffline(_ error: Error) -> Bool {
        if case PCClientError.unreachable = error { return true }
        return error is URLError
    }

    var errorDescription: String? {
        switch self {
        case .notPaired:
            return "Najpierw sparuj Tandem z komputerem."
        case .unreachable:
            return "Nie widzę komputera. Sprawdź, czy Tandem działa na PC i czy oba urządzenia są w tej samej sieci Wi-Fi (albo iPhone jest podłączony kablem z włączonym Hotspotem osobistym)."
        case .unauthorized:
            return "Komputer odrzucił klucz. Zeskanuj kod QR jeszcze raz."
        case .needsRepair:
            return "Tandem szyfruje teraz połączenie z komputerem. Zaktualizuj Tandem na PC i zeskanuj nowy kod QR."
        case .badResponse(let code):
            return "Komputer odpowiedział błędem (\(code))."
        }
    }
}

/// Wpis schowka z PC.
struct ClipboardItem: Decodable {
    let id: String
    let text: String
    /// "pc" - skopiowane na komputerze, "phone" - przysłane wcześniej z telefonu.
    let source: String
    /// "text" albo "image" (starsza wersja na PC nie wysyła – wtedy tekst).
    let kind: String

    private enum CodingKeys: String, CodingKey { case id, text, source, kind }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(String.self, forKey: .id)
        text = try c.decodeIfPresent(String.self, forKey: .text) ?? ""
        source = try c.decodeIfPresent(String.self, forKey: .source) ?? "pc"
        kind = try c.decodeIfPresent(String.self, forKey: .kind) ?? "text"
    }
}

/// Rozmowa z aplikacją Tandem na Windowsie przez HTTPS w sieci lokalnej (certyfikat PC przypięty – SecureConnection.swift).
enum PCClient {
    static let tokenHeader = "X-Tandem-Token"

    struct HelloResponse: Decodable { let pcName: String; let version: String }

    /// Odpowiedź + adres komputera, który odpowiedział (zapamiętujemy go na przyszłość).
    struct Response {
        let data: Data
        let status: Int
        let ip: String
    }

    private static let session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 4
        config.timeoutIntervalForResource = 15
        config.waitsForConnectivity = false
        return TLSPin.session(config)
    }()

    /// Zwykłe zapytania z dłuższym limitem (obrazy schowka itp.) – też tylko do przypiętego certyfikatu PC.
    static let pinnedSession = TLSPin.session(.default)

    /// Próbuje kolejne adresy komputera, aż któryś odpowie.
    static func request(_ pairing: Pairing, method: String, path: String, body: Data? = nil) async throws -> Response {
        var sawUnauthorized = false
        guard pairing.fingerprint != nil else { throw PCClientError.needsRepair }

        for ip in pairing.candidateIPs {
            guard let url = pairing.url(ip: ip, path: path) else { continue }
            var request = URLRequest(url: url)
            request.httpMethod = method
            request.setValue(pairing.token, forHTTPHeaderField: tokenHeader)
            if let body {
                request.setValue("application/json; charset=utf-8", forHTTPHeaderField: "Content-Type")
                request.httpBody = body
            }

            let result: (Data, URLResponse)
            do {
                result = try await session.data(for: request)
            } catch {
                continue // ten adres nie odpowiada - próbujemy następny
            }

            let status = (result.1 as? HTTPURLResponse)?.statusCode ?? 0
            if status == 401 {
                sawUnauthorized = true
                continue
            }
            return Response(data: result.0, status: status, ip: ip)
        }
        throw sawUnauthorized ? PCClientError.unauthorized : PCClientError.unreachable
    }

    static func hello(_ pairing: Pairing, deviceName: String) async throws -> (ip: String, response: HelloResponse) {
        let body = try JSONEncoder().encode(["deviceName": deviceName])
        let r = try await request(pairing, method: "POST", path: "/api/hello", body: body)
        guard r.status == 200 else { throw PCClientError.badResponse(r.status) }
        return (r.ip, try JSONDecoder().decode(HelloResponse.self, from: r.data))
    }

    /// Schowek z PC. nil = pusto (albo udostępnianie wyłączone na PC).
    static func getClipboard(_ pairing: Pairing) async throws -> (ip: String, item: ClipboardItem?) {
        let r = try await request(pairing, method: "GET", path: "/api/clipboard")
        if r.status == 204 { return (r.ip, nil) }
        guard r.status == 200 else { throw PCClientError.badResponse(r.status) }
        return (r.ip, try JSONDecoder().decode(ClipboardItem.self, from: r.data))
    }

}
