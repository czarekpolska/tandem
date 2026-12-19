import Combine
import Foundation
import UIKit

/// Stan aplikacji: sparowany komputer, połączenie, schowek i paski z komunikatami.
@MainActor
final class PairingStore: ObservableObject {
    enum Status: Equatable {
        case idle
        case connecting
        case connected(pcName: String)
        case failed(String)
    }

    struct Banner: Identifiable, Equatable {
        let id = UUID()
        let icon: String
        let text: String
        var isError = false
    }

    @Published private(set) var pairing: Pairing?
    @Published private(set) var status: Status = .idle
    @Published private(set) var banner: Banner?
    @Published private(set) var clipboardBusy = false
    /// Ostatni tekst wymieniony przez schowek (do podglądu na ekranie).
    @Published private(set) var lastClipboardText: String?

    /// Trwające wysyłanie plików na PC (nil = nic się nie dzieje).
    @Published var transfer: Transfer?
    /// Pliki czekające na PC na pobranie.
    @Published var inbox: [OutboxEntry] = []
    /// Id pliku, który właśnie się pobiera.
    @Published var downloadingID: String?

    struct Transfer: Equatable {
        var title: String
        var subtitle: String
        /// nil = postęp nieznany (kręcące się kółko).
        var progress: Double?
    }

    private let lastAppliedKey = "lastAppliedClipboardID"

    /// Był sparowany komputer sprzed szyfrowania – ekran startowy prosi o nowy kod QR.
    @Published private(set) var needsRepair = false

    init() {
        pairing = Pairing.loadSaved()
        needsRepair = pairing == nil && Pairing.hasLegacySaved
        ActivityStore.shared.store = self
        // Kabel podłączony / odłączony: krótki komunikat i sprawdzenie połączenia nową drogą.
        cableWatch = CableMonitor.shared.$overCable.removeDuplicates().dropFirst().sink { [weak self] cable in
            Task { @MainActor in self?.cableChanged(cable) }
        }
        routeWatch = NotificationCenter.default.publisher(for: CableMonitor.routeChanged).sink { [weak self] _ in
            Task { @MainActor in
                guard let self, !self.isConnected || CableMonitor.preferredIP == nil else { return }
                await self.connect()
            }
        }
    }

    private var cableWatch: AnyCancellable?
    private var routeWatch: AnyCancellable?

    private func cableChanged(_ cable: Bool) {
        guard pairing != nil else { return }
        if cable {
            show("cable.connector", "Połączono kablem")
        } else {
            show("wifi", "Kabel odłączony – wracam na Wi-Fi")
        }
    }

    var isConnected: Bool {
        if case .connected = status { return true }
        return false
    }

    // MARK: - Parowanie

    /// Link z kodu QR. Zwraca false, jeśli to nie jest nasz kod.
    @discardableResult
    func pair(with url: URL) -> Bool {
        guard let newPairing = Pairing(url: url) else {
            status = .failed("To nie jest kod QR z Tandem.")
            return false
        }
        guard newPairing.fingerprint != nil else {
            status = .failed("Ten kod jest ze starszej wersji Tandem na PC. Zaktualizuj Tandem na komputerze i pokaż nowy kod.")
            return false
        }
        needsRepair = false
        pairing = newPairing
        newPairing.save()
        UserDefaults.standard.removeObject(forKey: lastAppliedKey)
        Task { await connect() }
        return true
    }

    func unpair() {
        ActivityStore.shared.clearCache()
        pairing = nil
        status = .idle
        inbox = []
        Pairing.clearSaved()
    }

    /// Sprawdza połączenie, a potem pobiera świeży schowek z PC (jeśli jest nowy).
    func connect() async {
        guard let current = pairing else { return }
        if case .connecting = status { return }
        status = .connecting
        do {
            let (ip, response) = try await PCClient.hello(current, deviceName: UIDevice.current.name)
            remember(ip: ip, pcName: response.pcName)
            status = .connected(pcName: response.pcName)
        } catch {
            status = .failed(error.localizedDescription)
            return
        }
        // Najpierw to, co skopiowano na iPhonie (żeby nie zginęło), potem nowości z PC.
        await ActivityStore.shared.captureOnActivate()
        await fetchClipboard(automatic: true)
        await refreshInbox()
        await ActivityStore.shared.refresh()
        await announceUpdate()
    }

    /// Raz na nową wersję: pasek „Jest nowa wersja Tandem” (szczegóły w Ustawienia → Aktualizacje).
    private func announceUpdate() async {
        let updates = UpdateChecker.shared
        await updates.check()
        guard let update = updates.phoneUpdate else { return }
        let key = "\(update.version)-\(update.build ?? 0)"
        guard UserDefaults.standard.string(forKey: "updateAnnounced") != key else { return }
        UserDefaults.standard.set(key, forKey: "updateAnnounced")
        show("arrow.down.app.fill", "Jest Tandem \(update.version) na iPhone'a – Ustawienia → Aktualizacje")
    }

    // MARK: - Schowek

    /// Schowek PC -> iPhone.
    /// automatic: przy otwarciu aplikacji - tylko jeśli na PC skopiowano coś nowego.
    func fetchClipboard(automatic: Bool) async {
        guard let current = pairing else { return }
        if !automatic { clipboardBusy = true }
        defer { if !automatic { clipboardBusy = false } }

        do {
            let (ip, item) = try await PCClient.getClipboard(current)
            remember(ip: ip)

            guard let item else {
                if !automatic { show("doc.on.clipboard", "Schowek na komputerze jest pusty") }
                return
            }

            let lastApplied = UserDefaults.standard.string(forKey: lastAppliedKey)
            let autoCopy = UserDefaults.standard.bool(forKey: AppSettings.autoCopyFromPC)
            if automatic && (item.id == lastApplied || item.source == "phone" || !autoCopy) {
                // Nic nowego albo to tekst, który sami wysłaliśmy z telefonu.
                UserDefaults.standard.set(item.id, forKey: lastAppliedKey)
                return
            }

            let before = UIPasteboard.general.changeCount
            if item.kind == "image" {
                guard let data = try? await PCClient.clipboardImage(current, id: item.id),
                      let image = UIImage(data: data) else { return }
                UIPasteboard.general.image = image
            } else {
                UIPasteboard.general.string = item.text
            }
            // W tle iOS mógł odrzucić zapis: nie oznaczamy wpisu jako pobranego, wejdzie po otwarciu aplikacji.
            guard BackgroundKeeper.clipboardAccepted(since: before) else { return }
            ActivityStore.shared.notePasteboardWritten()
            UserDefaults.standard.set(item.id, forKey: lastAppliedKey)
            lastClipboardText = item.text
            UINotificationFeedbackGenerator().notificationOccurred(.success)
            show("arrow.down.doc.on.clipboard", item.kind == "image" ? "Obraz z PC jest w schowku" : "Skopiowano z PC: \(preview(item.text))")
        } catch {
            if !automatic { showError(error) }
        }
    }

    /// Schowek iPhone -> PC.
    func sendToPC(text: String) async {
        guard let current = pairing else { return }
        guard !text.isEmpty else {
            show("doc.on.clipboard", "Schowek w telefonie jest pusty")
            return
        }
        clipboardBusy = true
        defer { clipboardBusy = false }

        do {
            let (ip, _) = try await PCClient.sendClipboard(current, text: text, force: true)
            remember(ip: ip)
            ActivityStore.shared.notePasteboardWritten()
            lastClipboardText = text
            UINotificationFeedbackGenerator().notificationOccurred(.success)
            show("arrow.up.doc.on.clipboard", "Wysłano na PC: \(preview(text))")
        } catch {
            showError(error)
        }
    }

    // MARK: - Pomocnicze

    func remember(ip: String, pcName: String? = nil) {
        // Adresu z kabla nie zapisujemy jako „ostatni dobry” – pilnuje go CableMonitor, a po odłączeniu od razu próbujemy Wi-Fi.
        if !CableMonitor.isHotspotAddress(ip) { pairing?.lastGoodIP = ip }
        if let pcName { pairing?.pcName = pcName }
        pairing?.save()
    }

    private func preview(_ text: String) -> String {
        let oneLine = text.replacingOccurrences(of: "\n", with: " ").trimmingCharacters(in: .whitespaces)
        return oneLine.count <= 60 ? oneLine : String(oneLine.prefix(57)) + "…"
    }

    func showError(_ error: Error) {
        UINotificationFeedbackGenerator().notificationOccurred(.error)
        show("exclamationmark.triangle.fill", error.localizedDescription, isError: true)
    }

    func show(_ icon: String, _ text: String, isError: Bool = false) {
        let banner = Banner(icon: icon, text: text, isError: isError)
        self.banner = banner
        Task {
            try? await Task.sleep(nanoseconds: 3_500_000_000)
            if self.banner?.id == banner.id { self.banner = nil }
        }
    }
}
