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

    init() {
        pairing = Pairing.loadSaved()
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
        pairing = newPairing
        newPairing.save()
        UserDefaults.standard.removeObject(forKey: lastAppliedKey)
        Task { await connect() }
        return true
    }

    func unpair() {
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
        await fetchClipboard(automatic: true)
        await refreshInbox()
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
            if automatic && (item.id == lastApplied || item.source == "phone") {
                // Nic nowego albo to tekst, który sami wysłaliśmy z telefonu.
                UserDefaults.standard.set(item.id, forKey: lastAppliedKey)
                return
            }

            UIPasteboard.general.string = item.text
            UserDefaults.standard.set(item.id, forKey: lastAppliedKey)
            lastClipboardText = item.text
            UINotificationFeedbackGenerator().notificationOccurred(.success)
            show("arrow.down.doc.on.clipboard", "Skopiowano z PC: \(preview(item.text))")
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
            let ip = try await PCClient.sendClipboard(current, text: text)
            remember(ip: ip)
            lastClipboardText = text
            UINotificationFeedbackGenerator().notificationOccurred(.success)
            show("arrow.up.doc.on.clipboard", "Wysłano na PC: \(preview(text))")
        } catch {
            showError(error)
        }
    }

    // MARK: - Pomocnicze

    func remember(ip: String, pcName: String? = nil) {
        pairing?.lastGoodIP = ip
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
