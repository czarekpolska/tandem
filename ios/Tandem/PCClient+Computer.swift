import Foundation
import UIKit

/// Informacje o komputerze (GET /api/pc/info) – arkusz „Komputer”, Ustawienia, sekcja „Ekran”.
struct PCInfo: Decodable {
    struct Screen: Decodable {
        let enabled: Bool
        let ready: Bool
        let name: String
        let streaming: Bool
        let audio: Bool
    }

    let name: String
    let user: String?
    let version: String
    let os: String?
    let ips: [String]
    let port: Int
    let uptimeSeconds: Int64
    let tandemUptimeSeconds: Int64?
    let screen: Screen?
    /// Nowsza wersja, którą Tandem na PC już znalazł (od 0.9.9).
    let updateAvailable: String?
    /// Od 0.12.0: czy PC pozwala na Ekran PC i czy pyta o zgodę na pliki.
    let pcScreen: Bool?
    let askBeforeReceive: Bool?
}

struct PCMonitor: Decodable, Identifiable, Equatable {
    let index: Int
    let name: String
    let width: Int
    let height: Int
    var id: Int { index }
}

extension PCClient {
    /// Starsza wersja Tandem na PC nie zna /api/pc/info (404) – wtedy nil.
    static func info(_ pairing: Pairing) async throws -> PCInfo? {
        let r = try await request(pairing, method: "GET", path: "/api/pc/info")
        if r.status == 404 { return nil }
        guard r.status == 200 else { throw PCClientError.badResponse(r.status) }
        return try JSONDecoder().decode(PCInfo.self, from: r.data)
    }

    /// Monitory do wyboru przed sterowaniem. Pusta lista = starszy Tandem na PC.
    static func screens(_ pairing: Pairing) async throws -> [PCMonitor] {
        let r = try await request(pairing, method: "GET", path: "/api/pc/screens")
        guard r.status == 200 else { return [] }
        return try JSONDecoder().decode([PCMonitor].self, from: r.data)
    }

    /// Małe zdjęcie monitora; nil, gdy komputer jest zablokowany.
    static func screenImage(_ pairing: Pairing, index: Int) async -> UIImage? {
        guard let data = try? await getData(pairing, path: "/api/pc/screens/\(index)/image") else { return nil }
        return UIImage(data: data)
    }

    static func setAskBeforeReceive(_ pairing: Pairing, _ on: Bool) async throws {
        let body = try JSONEncoder().encode(["askBeforeReceive": on])
        let r = try await request(pairing, method: "POST", path: "/api/pc/settings", body: body)
        guard r.status == 200 else { throw PCClientError.badResponse(r.status) }
    }

    /// „Rozłącz komputer” na iPhonie: PC zmienia klucz i pokazuje nowy kod QR. Starszy Tandem na PC tego nie zna (404).
    static func unpair(_ pairing: Pairing) async throws {
        _ = try await request(pairing, method: "POST", path: "/api/unpair", body: Data("{}".utf8))
    }

    /// Blokada komputera (jak Win+L).
    static func lockPC(_ pairing: Pairing) async throws {
        let r = try await request(pairing, method: "POST", path: "/api/pc/lock", body: Data("{}".utf8))
        if r.status == 404 { throw PCClientError.badResponse(404) }
        guard r.status == 200 else { throw PCClientError.badResponse(r.status) }
    }
}

enum DurationText {
    /// 3725 s → „1 godz. 2 min”, 200 000 s → „2 dni 7 godz.”.
    static func uptime(_ seconds: Int64) -> String {
        let days = seconds / 86400, hours = (seconds % 86400) / 3600, minutes = (seconds % 3600) / 60
        if days > 0 { return "\(days) \(days == 1 ? "dzień" : "dni") \(hours) godz." }
        if hours > 0 { return "\(hours) godz. \(minutes) min" }
        return "\(max(minutes, 1)) min"
    }
}
