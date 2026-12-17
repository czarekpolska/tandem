import Foundation

/// Dane sparowanego komputera (z kodu QR).
struct Pairing: Codable, Equatable {
    var pcName: String
    var ips: [String]
    var port: Int
    var token: String
    /// Odcisk SHA-256 certyfikatu TLS komputera (z kodu QR). nil = parowanie sprzed szyfrowania (do 0.9.8).
    var fingerprint: String?
    /// Adres, który ostatnio zadziałał - próbujemy go jako pierwszy.
    var lastGoodIP: String?

    /// Kolejność prób: najpierw ostatnio działający adres, potem reszta.
    var candidateIPs: [String] {
        guard let last = lastGoodIP else { return ips }
        return [last] + ips.filter { $0 != last }
    }

    /// tandem://pair?name=...&ips=a,b&port=...&token=...&fp=...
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
        self.fingerprint = value("fp").flatMap { $0.isEmpty ? nil : $0 }
        self.lastGoodIP = nil
    }
}

// MARK: - Zapis (wspólny dla aplikacji i akcji w Skrótach)

extension Pairing {
    private static let defaultsKey = "pairing"

    /// Zapisany komputer. Parowanie bez odcisku certyfikatu (sprzed szyfrowania) się nie liczy – trzeba zeskanować nowy kod.
    static func loadSaved() -> Pairing? {
        guard let data = UserDefaults.standard.data(forKey: defaultsKey),
              let pairing = try? JSONDecoder().decode(Pairing.self, from: data),
              pairing.fingerprint != nil
        else { return nil }
        return pairing
    }

    /// Był sparowany komputer, ale jeszcze bez szyfrowania – pokażemy „sparuj ponownie”.
    static var hasLegacySaved: Bool {
        guard let data = UserDefaults.standard.data(forKey: defaultsKey),
              let pairing = try? JSONDecoder().decode(Pairing.self, from: data)
        else { return false }
        return pairing.fingerprint == nil
    }

    func save() {
        guard let data = try? JSONEncoder().encode(self) else { return }
        UserDefaults.standard.set(data, forKey: Self.defaultsKey)
    }

    static func clearSaved() {
        UserDefaults.standard.removeObject(forKey: defaultsKey)
    }
}
