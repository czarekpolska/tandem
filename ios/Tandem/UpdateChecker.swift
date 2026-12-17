import Foundation

/// „Jest nowa wersja”: porównuje wersje z publicznych wydań na GitHubie (version.json obok Tandem.ipa
/// i TandemSetup.exe) z tą aplikacją i z Tandem na PC. Bez tokenów – repo jest publiczne.
@MainActor
final class UpdateChecker: ObservableObject {
    static let shared = UpdateChecker()

    static let ipaURL = URL(string: "https://github.com/czarekpolska/tandem/releases/download/ios/Tandem.ipa")!
    private static let base = "https://github.com/czarekpolska/tandem/releases/download/"

    struct Release: Decodable {
        let version: String
        let build: Int?
    }

    @Published private(set) var latestPhone: Release?
    @Published private(set) var latestPC: Release?
    @Published private(set) var checking = false
    @Published private(set) var failed = false
    private var lastCheck: Date?

    nonisolated static var currentVersion: String {
        Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "0"
    }

    nonisolated static var currentBuild: Int {
        Int(Bundle.main.infoDictionary?["CFBundleVersion"] as? String ?? "") ?? 0
    }

    /// Nowsza aplikacja na iPhone'a (wersja albo ta sama wersja z nowszej kompilacji).
    var phoneUpdate: Release? {
        guard let latest = latestPhone else { return nil }
        let order = Self.compare(latest.version, Self.currentVersion)
        if order == .orderedDescending { return latest }
        if order == .orderedSame, let build = latest.build, build > Self.currentBuild { return latest }
        return nil
    }

    /// Nowsza wersja dla PC niż ta, która na nim działa (wersja z /api/pc/info).
    func pcUpdate(installed: String?) -> Release? {
        guard let latest = latestPC, let installed else { return nil }
        return Self.compare(latest.version, installed) == .orderedDescending ? latest : nil
    }

    /// Sprawdza najwyżej raz na 6 godzin (chyba że force).
    func check(force: Bool = false) async {
        if checking { return }
        if !force, let lastCheck, Date().timeIntervalSince(lastCheck) < 6 * 3600 { return }
        checking = true
        defer { checking = false }
        async let phone = Self.fetch("ios")
        async let pc = Self.fetch("windows")
        let (p, w) = await (phone, pc)
        failed = p == nil && w == nil
        if let p { latestPhone = p }
        if let w { latestPC = w }
        if !failed { lastCheck = Date() }
    }

    private static func fetch(_ tag: String) async -> Release? {
        guard let url = URL(string: base + tag + "/version.json") else { return nil }
        var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 15)
        request.setValue("Tandem-iOS/\(currentVersion)", forHTTPHeaderField: "User-Agent")
        guard let result = try? await URLSession.shared.data(for: request),
              (result.1 as? HTTPURLResponse)?.statusCode == 200
        else { return nil }
        let data = result.0
        return try? JSONDecoder().decode(Release.self, from: data)
    }

    /// „0.9.10” > „0.9.9” (liczbowo, nie jak tekst).
    static func compare(_ a: String, _ b: String) -> ComparisonResult {
        let x = a.split(separator: ".").map { Int($0) ?? 0 }
        let y = b.split(separator: ".").map { Int($0) ?? 0 }
        for i in 0..<max(x.count, y.count) {
            let l = i < x.count ? x[i] : 0, r = i < y.count ? y[i] : 0
            if l != r { return l < r ? .orderedAscending : .orderedDescending }
        }
        return .orderedSame
    }
}
