import Foundation
import SwiftUI
import UIKit

/// Ustawienia aplikacji na iPhonie (UserDefaults, domyślne w TandemApp).
enum AppSettings {
    /// Przy otwarciu Tandem: nowa rzecz ze schowka iPhone'a leci do wspólnej historii (i na PC).
    static let autoReadPhoneClipboard = "autoReadPhoneClipboard"
    /// Nowa rzecz skopiowana na PC od razu trafia do schowka iPhone'a.
    static let autoCopyFromPC = "autoCopyFromPC"
    /// Eksperyment: połączenie z PC także po wyjściu z aplikacji (BackgroundKeeper). Domyślnie wyłączone.
    static let background = "backgroundMode"
    /// Powiadomienia, gdy Tandem działa w tle – każde z osobnym przełącznikiem.
    static let noteClipboard = "noteClipboard"
    /// Powiadomienia o schowku jako baner na ekranie. Wyłączone = nowy tekst tylko po cichu w Centrum powiadomień.
    static let noteClipboardBanner = "noteClipboardBanner"
    static let noteFiles = "noteFiles"
    static let noteCamera = "noteCamera"
    /// Eksperyment: powiadomienia iPhone'a na PC przez Bluetooth (BluetoothBeacon). Domyślnie wyłączone.
    static let phoneNotifications = "phoneNotifications"

    static func registerDefaults() {
        UserDefaults.standard.register(defaults: [
            autoReadPhoneClipboard: true,
            autoCopyFromPC: true,
            noteClipboard: true,
            noteClipboardBanner: false,
            noteFiles: true,
            noteCamera: true,
        ])
    }
}

/// Wspólna historia schowka i plików (z PC) + automatyczne czytanie schowka iPhone'a.
/// Lista jest zapamiętana w pamięci podręcznej, więc widać ją od razu, także bez połączenia.
@MainActor
final class ActivityStore: ObservableObject {
    static let shared = ActivityStore()

    @Published private(set) var clips: [ClipEntry] = []
    @Published private(set) var transfers: [TransferItem] = []
    /// Obrazy schowka (klucz = id wpisu) i miniatury plików (klucz = "t:" + id).
    @Published private(set) var images: [String: UIImage] = [:]
    @Published private(set) var loaded = false
    @Published private(set) var busy = false

    weak var store: PairingStore?

    private let changeCountKey = "lastPasteboardChangeCount"
    private var refreshing = false
    private var refreshAgain = false
    private var loadingImages: Set<String> = []

    private init() {
        loadCache()
    }

    private var pairing: Pairing? { store?.pairing }

    // MARK: - Odświeżanie

    func refresh() async {
        guard let pairing else { return }
        if refreshing {
            refreshAgain = true
            return
        }
        refreshing = true
        defer { refreshing = false }
        repeat {
            refreshAgain = false
            do {
                let (ip, history) = try await PCClient.clipboardHistory(pairing)
                store?.remember(ip: ip)
                clips = history
                transfers = (try? await PCClient.transfers(pairing)) ?? transfers
                loaded = true
                saveCache()
            } catch {
                // Bez połączenia zostaje lista z pamięci podręcznej.
            }
        } while refreshAgain
    }

    // MARK: - Schowek iPhone'a → historia

    /// Zmiana w schowku iPhone'a od ostatniego razu: wysyłamy ją do historii (PC wkleja wg swojego ustawienia).
    /// changeCount nie wywołuje pytania o zgodę – pytanie (albo nic, gdy w Ustawieniach jest „Zezwalaj”) pojawia się
    /// dopiero przy odczycie, czyli tylko wtedy, gdy naprawdę jest coś nowego.
    ///
    /// historyOnly: na PC też jest coś nowego – dopisujemy tylko do historii. pcText: ten nowy tekst z PC.
    /// Zwraca false, gdy na iPhonie jest dokładnie to samo co na PC (nie ma o czym mówić).
    @discardableResult
    func captureOnActivate(historyOnly: Bool = false, pcText: String? = nil) async -> Bool {
        guard hasNewPhoneClipboard, let pairing else { return true }
        let pasteboard = UIPasteboard.general
        UserDefaults.standard.set(pasteboard.changeCount, forKey: changeCountKey)

        if pasteboard.hasStrings {
            guard let text = pasteboard.string, !text.isEmpty else { return true }
            if text == pcText { return false }
            if clips.first(where: { !$0.isImage })?.text == text { return true } // już jest na górze historii
            do {
                let (ip, applied) = try await PCClient.sendClipboard(pairing, text: text, force: false, historyOnly: historyOnly)
                store?.remember(ip: ip)
                if !historyOnly {
                    store?.show(applied ? "arrow.up.doc.on.clipboard" : "clock.arrow.circlepath",
                                applied ? "Schowek iPhone'a jest już na PC" : "Schowek iPhone'a dodany do historii")
                }
            } catch {
                return true
            }
        } else {
            guard let image = pasteboard.image, let data = Self.encode(image) else { return true }
            do {
                let applied = try await PCClient.sendClipboardImage(pairing, data: data, force: false, historyOnly: historyOnly)
                if !historyOnly {
                    store?.show("photo.on.rectangle", applied ? "Obraz ze schowka jest już na PC" : "Obraz ze schowka dodany do historii")
                }
            } catch {
                return true
            }
        }
        await refresh()
        return true
    }

    /// Na iPhonie skopiowano tekst albo obraz, którego Tandem jeszcze nie wysłał (samo sprawdzenie, bez czytania treści).
    var hasNewPhoneClipboard: Bool {
        let pasteboard = UIPasteboard.general
        return UserDefaults.standard.bool(forKey: AppSettings.autoReadPhoneClipboard)
            && pasteboard.changeCount != UserDefaults.standard.integer(forKey: changeCountKey)
            && (pasteboard.hasStrings || pasteboard.hasImages)
    }

    /// „Wklej na PC” z przycisku (PasteButton – bez pytania o zgodę).
    func sendToPC(text: String) async {
        guard let pairing, !text.isEmpty else { return }
        busy = true
        defer { busy = false }
        do {
            let (ip, _) = try await PCClient.sendClipboard(pairing, text: text, force: true)
            store?.remember(ip: ip)
            UserDefaults.standard.set(UIPasteboard.general.changeCount, forKey: changeCountKey)
            UINotificationFeedbackGenerator().notificationOccurred(.success)
            store?.show("arrow.up.doc.on.clipboard", "Wklejono na PC: \(Self.preview(text))")
            await refresh()
        } catch {
            store?.showError(error)
        }
    }

    func sendToPC(image: UIImage) async {
        guard let pairing, let data = Self.encode(image) else { return }
        busy = true
        defer { busy = false }
        do {
            try await PCClient.sendClipboardImage(pairing, data: data, force: true)
            UserDefaults.standard.set(UIPasteboard.general.changeCount, forKey: changeCountKey)
            UINotificationFeedbackGenerator().notificationOccurred(.success)
            store?.show("photo.on.rectangle", "Obraz jest w schowku PC")
            await refresh()
        } catch {
            store?.showError(error)
        }
    }

    /// Zapis schowka przez Tandem (np. tekst z PC) – żeby nie odesłać go z powrotem jako „nowej kopii”.
    func notePasteboardWritten() {
        UserDefaults.standard.set(UIPasteboard.general.changeCount, forKey: changeCountKey)
    }

    // MARK: - Akcje na wpisach

    /// Wpis z historii do schowka iPhone'a.
    func copyToPhone(_ entry: ClipEntry) async {
        if entry.isImage {
            guard let image = await loadImage(entry) else {
                store?.show("exclamationmark.triangle.fill", "Nie udało się pobrać obrazu", isError: true)
                return
            }
            UIPasteboard.general.image = image
        } else {
            UIPasteboard.general.string = entry.text
        }
        notePasteboardWritten()
        UINotificationFeedbackGenerator().notificationOccurred(.success)
        store?.show("doc.on.doc", entry.isImage ? "Obraz skopiowany" : "Skopiowano: \(Self.preview(entry.text))")
    }

    /// Wpis z historii prosto do schowka PC.
    func applyOnPC(_ entry: ClipEntry) async {
        guard let pairing else { return }
        do {
            try await PCClient.applyClipOnPC(pairing, id: entry.id)
            UINotificationFeedbackGenerator().notificationOccurred(.success)
            store?.show("desktopcomputer", "Jest w schowku PC")
        } catch {
            store?.showError(error)
        }
    }

    func togglePin(_ entry: ClipEntry) async {
        guard let pairing else { return }
        if let index = clips.firstIndex(of: entry) { clips[index].pinned.toggle() }
        try? await PCClient.toggleClipPin(pairing, id: entry.id)
        await refresh()
    }

    func delete(_ entry: ClipEntry) async {
        guard let pairing else { return }
        clips.removeAll { $0.id == entry.id }
        try? await PCClient.deleteClip(pairing, id: entry.id)
        await refresh()
    }

    // MARK: - Wpis z PC czekający na otwarcie aplikacji

    /// W tle iOS nie daje ruszyć schowka (a zapis potrafi przyjąć tylko pozornie). Wpis czeka więc na otwarcie Tandem.
    private struct PendingPaste: Codable {
        var text: String?
        var entryID: String?
        var at: Date
        /// Stan schowka iPhone'a w chwili wysłania – inny później = użytkownik skopiował coś nowszego.
        var changeCount: Int
    }

    private let pendingKey = "pendingPaste"
    /// Wpis właśnie wklejony: najbliższe uzgodnienie schowków nie może go zastąpić bieżącym schowkiem PC.
    private(set) var pendingApplied = false

    /// Zapamiętuje wpis i prosi o stuknięcie. Zwraca, czy powiadomienie poszło.
    func waitWithPaste(text: String?, imageEntryID: String?) async -> Bool {
        let hasText = text?.isEmpty == false
        let paste = PendingPaste(text: hasText ? text : nil, entryID: imageEntryID, at: Date(),
                                 changeCount: UIPasteboard.general.changeCount)
        UserDefaults.standard.set(try? JSONEncoder().encode(paste), forKey: pendingKey)
        return await BackgroundKeeper.askToPaste(hasText ? Self.preview(text ?? "") : "Obraz ze schowka PC")
    }

    /// Po otwarciu aplikacji: wkleja czekający wpis. Obraz trzeba pobrać z PC – bez połączenia czeka dalej.
    func applyPending() async {
        guard !BackgroundKeeper.inBackground,
              let data = UserDefaults.standard.data(forKey: pendingKey),
              let paste = try? JSONDecoder().decode(PendingPaste.self, from: data) else { return }
        guard Date().timeIntervalSince(paste.at) < 3600, UIPasteboard.general.changeCount == paste.changeCount else {
            UserDefaults.standard.removeObject(forKey: pendingKey)
            return
        }
        guard await setFromPC(text: paste.text, imageEntryID: paste.entryID) else { return }
        UserDefaults.standard.removeObject(forKey: pendingKey)
        pendingApplied = true
    }

    func takePendingApplied() -> Bool {
        defer { pendingApplied = false }
        return pendingApplied
    }

    /// PC wymusza wpis w schowku iPhone'a (przycisk „Wyślij na iPhone'a” w historii na PC).
    func setFromPC(text: String?, imageEntryID: String?) async -> Bool {
        let before = UIPasteboard.general.changeCount
        if let text, !text.isEmpty {
            UIPasteboard.general.string = text
            guard BackgroundKeeper.clipboardAccepted(since: before) else { return false }
            notePasteboardWritten()
            store?.show("arrow.down.doc.on.clipboard", "Z PC: \(Self.preview(text))")
            return true
        }
        guard let id = imageEntryID, let pairing,
              let data = try? await PCClient.clipboardImage(pairing, id: id),
              let image = UIImage(data: data) else { return false }
        images[id] = image
        UIPasteboard.general.image = image
        guard BackgroundKeeper.clipboardAccepted(since: before) else { return false }
        notePasteboardWritten()
        store?.show("photo.on.rectangle", "Obraz z PC jest w schowku")
        return true
    }

    // MARK: - Obrazy

    func image(for entry: ClipEntry) -> UIImage? { images[entry.id] }

    @discardableResult
    func loadImage(_ entry: ClipEntry) async -> UIImage? {
        if let cached = images[entry.id] { return cached }
        let file = imageURL(key: entry.id)
        // Duży obraz czytamy poza głównym wątkiem.
        if let disk = await Task.detached(priority: .userInitiated, operation: { (try? Data(contentsOf: file)).flatMap(UIImage.init(data:)) }).value {
            images[entry.id] = disk
            return disk
        }
        guard let pairing, !loadingImages.contains(entry.id) else { return nil }
        loadingImages.insert(entry.id)
        defer { loadingImages.remove(entry.id) }
        guard let data = try? await PCClient.clipboardImage(pairing, id: entry.id),
              let image = UIImage(data: data) else { return nil }
        images[entry.id] = image
        writeImage(data, key: entry.id)
        return image
    }

    /// Jak loadImage, ale czeka też na pobieranie zaczęte gdzie indziej (np. przez podgląd na liście).
    func waitForImage(_ entry: ClipEntry) async -> UIImage? {
        for _ in 0..<100 {
            if let image = await loadImage(entry) { return image }
            guard loadingImages.contains(entry.id) else { return nil }
            try? await Task.sleep(nanoseconds: 200_000_000)
        }
        return nil
    }

    func thumb(for item: TransferItem) -> UIImage? { images["t:" + item.id] }

    func loadThumb(_ item: TransferItem) async {
        let key = "t:" + item.id
        guard images[key] == nil, item.exists, MediaKind(fileName: item.name) != nil else { return }
        if let disk = readImage(key: key) {
            images[key] = disk
            return
        }
        guard let pairing, !loadingImages.contains(key) else { return }
        loadingImages.insert(key)
        defer { loadingImages.remove(key) }
        guard let data = try? await PCClient.transferThumb(pairing, id: item.id), let image = UIImage(data: data) else { return }
        images[key] = image
        writeImage(data, key: key)
    }

    // MARK: - Pamięć podręczna

    private struct CacheFile: Codable {
        var clips: [ClipEntry]
        var transfers: [TransferItem]
    }

    private static var cacheFolder: URL {
        let base = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0]
        return base.appendingPathComponent("activity", isDirectory: true)
    }

    private func loadCache() {
        let url = Self.cacheFolder.appendingPathComponent("history.json")
        guard let data = try? Data(contentsOf: url),
              let file = try? PCDate.decoder.decode(CacheFile.self, from: data) else { return }
        clips = file.clips
        transfers = file.transfers
    }

    private func saveCache() {
        try? FileManager.default.createDirectory(at: Self.cacheFolder, withIntermediateDirectories: true)
        guard let data = try? PCDate.encoder.encode(CacheFile(clips: clips, transfers: transfers)) else { return }
        try? data.write(to: Self.cacheFolder.appendingPathComponent("history.json"), options: .atomic)
    }

    func clearCache() {
        clips = []
        transfers = []
        images = [:]
        try? FileManager.default.removeItem(at: Self.cacheFolder)
    }

    private func imageURL(key: String) -> URL {
        Self.cacheFolder.appendingPathComponent("img-" + key.replacingOccurrences(of: ":", with: "_"))
    }

    private func readImage(key: String) -> UIImage? {
        guard let data = try? Data(contentsOf: imageURL(key: key)) else { return nil }
        return UIImage(data: data)
    }

    private func writeImage(_ data: Data, key: String) {
        try? FileManager.default.createDirectory(at: Self.cacheFolder, withIntermediateDirectories: true)
        try? data.write(to: imageURL(key: key), options: .atomic)
    }

    // MARK: - Pomocnicze

    /// PNG dla zrzutów ekranu (ostre), JPEG dla dużych zdjęć.
    private static func encode(_ image: UIImage) -> Data? {
        if let png = image.pngData(), png.count < 8_000_000 { return png }
        return image.jpegData(compressionQuality: 0.9)
    }

    static func preview(_ text: String) -> String {
        let oneLine = text.replacingOccurrences(of: "\n", with: " ").trimmingCharacters(in: .whitespaces)
        return oneLine.count <= 60 ? oneLine : String(oneLine.prefix(57)) + "…"
    }
}
