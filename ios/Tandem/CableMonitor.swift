import Combine
import Foundation

/// Połączenie kablem: iPhone podłączony przez USB z włączonym Hotspotem osobistym jest dla Windowsa kartą sieciową
/// (sieć 172.20.10.0/28: iPhone = .1, komputer = któryś z .2–.14).
///
/// Gdy aplikacja jest otwarta, co kilka sekund sprawdzamy, czy hotspot działa, i szukamy w tej sieci sparowanego PC.
/// Każde pytanie idzie po TLS z przypiętym odciskiem certyfikatu, więc obcy komputer na hotspocie nie dostanie klucza.
/// Znaleziony adres ma pierwszeństwo przed Wi-Fi (`Pairing.candidateIPs`); po odłączeniu kabla wracamy na Wi-Fi.
final class CableMonitor: ObservableObject {
    static let shared = CableMonitor()

    /// Zmienił się adres PC w sieci hotspotu (pojawił się albo zniknął) – stałe połączenia mają się przełączyć.
    static let routeChanged = Notification.Name("tandem.routeChanged")

    /// true = PC potwierdził, że to kabel (a nie hotspot przez Wi-Fi).
    @Published private(set) var overCable = false

    private static let prefix = "172.20.10."
    private static let savedKey = "cableIP"

    private let lock = NSLock()
    private var foundIP: String?
    /// Było już pełne szukanie – wtedy nie zgadujemy na podstawie zapamiętanego adresu.
    private var searched = false

    /// Działanie w tle: sprawdzamy rzadziej (bateria).
    private var slow = false
    private var task: Task<Void, Never>?
    private var watchedToken: String?

    private static let session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 2
        config.timeoutIntervalForResource = 3
        config.waitsForConnectivity = false
        return TLSPin.session(config)
    }()

    private init() {}

    // MARK: - Adresy

    static func isHotspotAddress(_ ip: String) -> Bool { ip.hasPrefix(prefix) }

    /// Adres PC w sieci hotspotu, od którego warto zacząć. nil = hotspot wyłączony albo PC w nim nie ma.
    /// Akcje Skrótów działają bez szukania – dostają adres zapamiętany z ostatniego razu.
    static var preferredIP: String? {
        guard hotspotActive else { return nil }
        let (ip, searched) = shared.snapshot()
        return ip ?? (searched ? nil : UserDefaults.standard.string(forKey: savedKey))
    }

    /// Czy ten iPhone prowadzi teraz hotspot (ma adres 172.20.10.1).
    static var hotspotActive: Bool {
        var first: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&first) == 0 else { return false }
        defer { freeifaddrs(first) }
        var next = first
        while let item = next {
            next = item.pointee.ifa_next
            guard let address = item.pointee.ifa_addr, address.pointee.sa_family == UInt8(AF_INET) else { continue }
            var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            guard getnameinfo(address, socklen_t(address.pointee.sa_len), &host, socklen_t(host.count),
                              nil, 0, NI_NUMERICHOST) == 0 else { continue }
            if String(cString: host) == prefix + "1" { return true }
        }
        return false
    }

    private func snapshot() -> (ip: String?, searched: Bool) {
        lock.lock()
        defer { lock.unlock() }
        return (foundIP, searched)
    }

    // MARK: - Pilnowanie kabla

    /// Aplikacja na pierwszym planie i sparowana.
    @MainActor
    func start(_ pairing: Pairing?, slow: Bool = false) {
        guard let pairing, pairing.fingerprint != nil else {
            stop()
            update(ip: nil, cable: false)
            return
        }
        if task != nil, watchedToken == pairing.token, self.slow == slow { return }
        stop()
        watchedToken = pairing.token
        self.slow = slow
        task = Task.detached(priority: .utility) { [weak self] in
            var misses = 0
            while !Task.isCancelled {
                await self?.check(pairing, misses: &misses)
                try? await Task.sleep(nanoseconds: slow ? 60_000_000_000 : 4_000_000_000)
            }
        }
    }

    @MainActor
    func stop() {
        task?.cancel()
        task = nil
        watchedToken = nil
    }

    private func check(_ pairing: Pairing, misses: inout Int) async {
        guard Self.hotspotActive else {
            misses = 0
            update(ip: nil, cable: false)
            return
        }
        if let ip = snapshot().ip {
            let cable = await Self.ping(pairing, ip: ip)
            guard !Task.isCancelled else { return }
            if let cable {
                misses = 0
                update(ip: ip, cable: cable)
                return
            }
            misses += 1
            if misses < 2 { return } // pojedyncza zgubiona odpowiedź to jeszcze nie odłączony kabel
        }
        let found = await Self.search(pairing)
        guard !Task.isCancelled else { return }
        misses = 0
        update(ip: found?.ip, cable: found?.cable ?? false)
    }

    /// Pyta naraz wszystkie adresy, które hotspot może przydzielić.
    private static func search(_ pairing: Pairing) async -> (ip: String, cable: Bool)? {
        await withTaskGroup(of: (ip: String, cable: Bool)?.self) { group in
            for host in 2...14 {
                let ip = prefix + String(host)
                group.addTask {
                    guard let cable = await ping(pairing, ip: ip) else { return nil }
                    return (ip: ip, cable: cable)
                }
            }
            var best: (ip: String, cable: Bool)?
            for await result in group {
                guard let result else { continue }
                best = result
                if result.cable { break }
            }
            group.cancelAll()
            return best
        }
    }

    /// nil = pod tym adresem nie ma naszego PC; inaczej: czy PC widzi iPhone'a po kablu.
    private static func ping(_ pairing: Pairing, ip: String) async -> Bool? {
        struct Answer: Decodable { let cable: Bool? }
        guard let url = pairing.url(ip: ip, path: "/api/ping") else { return nil }
        var request = URLRequest(url: url)
        request.setValue(pairing.token, forHTTPHeaderField: PCClient.tokenHeader)
        guard let (data, response) = try? await session.data(for: request),
              (response as? HTTPURLResponse)?.statusCode == 200 else { return nil }
        // Tandem na PC do 0.9.10 odpowiada pusto – adres działa, ale nie wiemy, czy to kabel.
        return (try? JSONDecoder().decode(Answer.self, from: data))?.cable ?? false
    }

    private func update(ip: String?, cable: Bool) {
        lock.lock()
        let changed = foundIP != ip
        foundIP = ip
        searched = true
        lock.unlock()
        if let ip, changed { UserDefaults.standard.set(ip, forKey: Self.savedKey) }
        DispatchQueue.main.async {
            if self.overCable != cable { self.overCable = cable }
            if changed { NotificationCenter.default.post(name: Self.routeChanged, object: nil) }
        }
    }
}
