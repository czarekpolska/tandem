import Foundation

enum PCClientError: LocalizedError {
    case unreachable
    case unauthorized
    case badResponse(Int)

    var errorDescription: String? {
        switch self {
        case .unreachable:
            return "Nie widzę komputera. Sprawdź, czy ConnectToPC działa na PC i czy oba urządzenia są w tej samej sieci Wi-Fi."
        case .unauthorized:
            return "Komputer odrzucił klucz. Zeskanuj kod QR jeszcze raz."
        case .badResponse(let code):
            return "Komputer odpowiedział błędem (\(code))."
        }
    }
}

/// Rozmowa z aplikacją na Windowsie przez HTTP w sieci lokalnej.
struct PCClient {
    static let tokenHeader = "X-ConnectToPC-Token"

    private struct HelloRequest: Encodable { let deviceName: String }
    struct HelloResponse: Decodable { let pcName: String; let version: String }

    private static let session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 3
        config.timeoutIntervalForResource = 10
        config.waitsForConnectivity = false
        return URLSession(configuration: config)
    }()

    /// Próbuje kolejne adresy komputera. Zwraca adres, który zadziałał, i odpowiedź.
    static func hello(_ pairing: Pairing, deviceName: String) async throws -> (ip: String, response: HelloResponse) {
        let body = try JSONEncoder().encode(HelloRequest(deviceName: deviceName))
        var sawUnauthorized = false

        for ip in pairing.candidateIPs {
            guard let url = URL(string: "http://\(ip):\(pairing.port)/api/hello") else { continue }
            var request = URLRequest(url: url)
            request.httpMethod = "POST"
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.setValue(pairing.token, forHTTPHeaderField: tokenHeader)
            request.httpBody = body

            do {
                let (data, response) = try await session.data(for: request)
                let status = (response as? HTTPURLResponse)?.statusCode ?? 0
                if status == 401 { sawUnauthorized = true; continue }
                guard status == 200 else { throw PCClientError.badResponse(status) }
                return (ip, try JSONDecoder().decode(HelloResponse.self, from: data))
            } catch let error as PCClientError {
                throw error
            } catch {
                continue // ten adres nie odpowiada - próbujemy następny
            }
        }
        throw sawUnauthorized ? PCClientError.unauthorized : PCClientError.unreachable
    }
}
