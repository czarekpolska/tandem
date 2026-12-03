import Foundation

/// Dane sparowanego komputera (z kodu QR).
struct Pairing: Codable, Equatable {
    var pcName: String
    var ips: [String]
    var port: Int
    var token: String
    /// Adres, który ostatnio zadziałał - próbujemy go jako pierwszy.
    var lastGoodIP: String?

    /// Kolejność prób: najpierw ostatnio działający adres, potem reszta.
    var candidateIPs: [String] {
        guard let last = lastGoodIP else { return ips }
        return [last] + ips.filter { $0 != last }
    }

    /// connecttopc://pair?name=...&ips=a,b&port=...&token=...
    init?(url: URL) {
        guard url.scheme?.lowercased() == "connecttopc",
              url.host?.lowercased() == "pair",
              let items = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems
        else { return nil }

        func value(_ name: String) -> String? {
            items.first(where: { $0.name == name })?.value
        }

        guard let token = value("token"), !token.isEmpty,
              let portText = value("port"), let port = Int(portText),
              let ipsText = value("ips")
        else { return nil }

        let ips = ipsText.split(separator: ",").map(String.init).filter { !$0.isEmpty }
        guard !ips.isEmpty else { return nil }

        self.pcName = value("name") ?? "Komputer"
        self.ips = ips
        self.port = port
        self.token = token
        self.lastGoodIP = nil
    }
}
