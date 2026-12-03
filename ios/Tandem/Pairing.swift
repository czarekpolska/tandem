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

    /// tandem://pair?name=...&ips=a,b&port=...&token=...
    init?(url: URL) {
        guard url.scheme?.lowercased() == "tandem",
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

// MARK: - Zapis (wspólny dla aplikacji i akcji w Skrótach)

extension Pairing {
    private static let defaultsKey = "pairing"

    static func loadSaved() -> Pairing? {
        guard let data = UserDefaults.standard.data(forKey: defaultsKey) else { return nil }
        return try? JSONDecoder().decode(Pairing.self, from: data)
    }

    func save() {
        guard let data = try? JSONEncoder().encode(self) else { return }
        UserDefaults.standard.set(data, forKey: Self.defaultsKey)
    }

    static func clearSaved() {
        UserDefaults.standard.removeObject(forKey: defaultsKey)
    }
}
