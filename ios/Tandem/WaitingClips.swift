import Foundation
import UIKit

/// Rzecz skopiowana na iPhonie, która czeka na komputer (nie było połączenia).
struct WaitingClip: Codable, Identifiable, Equatable {
    let id: String
    /// nil = obraz, leży w pliku obok listy.
    let text: String?
    /// Kiedy Tandem ją zobaczył – iOS nie mówi, kiedy naprawdę coś skopiowano.
    let at: Date
    /// „Wklej na PC”: do schowka komputera także przy wyłączonym automatycznym wklejaniu.
    var force: Bool

    static let prefix = "czeka-"

    var entry: ClipEntry {
        ClipEntry(id: id, kind: text == nil ? "image" : "text", text: text ?? "", source: "phone", at: at, pinned: false)
    }
}

extension ClipEntry {
    /// Jeszcze tylko na iPhonie.
    var isWaiting: Bool { id.hasPrefix(WaitingClip.prefix) }

    /// „Z iPhone'a, 12:41” albo „Z iPhone'a, 12:41, czeka na komputer”.
    func origin(_ time: String) -> String {
        (source == "phone" ? "Z iPhone'a, " : "Z komputera, ") + time + (isWaiting ? ", czeka na komputer" : "")
    }
}

/// Lista czekających rzeczy na dysku. Osobno od pamięci podręcznej, bo tę iOS może w każdej chwili wyczyścić.
struct WaitingClipFile {
    private static let limit = 40

    private static var folder: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("waiting-clips", isDirectory: true)
    }

    private static var list: URL { folder.appendingPathComponent("list.json") }
    static func imageURL(_ id: String) -> URL { folder.appendingPathComponent(id + ".img") }

    /// Od najnowszej.
    private(set) var clips: [WaitingClip]

    init() {
        clips = (try? Data(contentsOf: Self.list)).flatMap { try? JSONDecoder().decode([WaitingClip].self, from: $0) } ?? []
    }

    /// Ta sama rzecz nie czeka dwa razy. Zwraca false, gdy już jest na górze.
    @discardableResult
    mutating func add(text: String, force: Bool) -> Bool {
        if let first = clips.first, first.text == text {
            if force, !first.force { clips[0].force = true; save() }
            return false
        }
        clips.removeAll { $0.text == text }
        insert(WaitingClip(id: WaitingClip.prefix + UUID().uuidString, text: text, at: Date(), force: force))
        return true
    }

    /// Zwraca id nowego wpisu; nil = nie udało się zapisać obrazu.
    mutating func add(image data: Data, force: Bool) -> String? {
        let clip = WaitingClip(id: WaitingClip.prefix + UUID().uuidString, text: nil, at: Date(), force: force)
        do {
            try FileManager.default.createDirectory(at: Self.folder, withIntermediateDirectories: true)
            try data.write(to: Self.imageURL(clip.id), options: .atomic)
        } catch {
            return nil
        }
        insert(clip)
        return clip.id
    }

    mutating func remove(_ id: String) {
        clips.removeAll { $0.id == id }
        try? FileManager.default.removeItem(at: Self.imageURL(id))
        save()
    }

    mutating func clear() {
        clips = []
        try? FileManager.default.removeItem(at: Self.folder)
    }

    private mutating func insert(_ clip: WaitingClip) {
        clips.insert(clip, at: 0)
        for old in clips.dropFirst(Self.limit) { try? FileManager.default.removeItem(at: Self.imageURL(old.id)) }
        clips = Array(clips.prefix(Self.limit))
        save()
    }

    private func save() {
        try? FileManager.default.createDirectory(at: Self.folder, withIntermediateDirectories: true)
        try? JSONEncoder().encode(clips).write(to: Self.list, options: .atomic)
    }
}
