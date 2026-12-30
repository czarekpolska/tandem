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
        /// Przycisk „Kopiuj” – bierze najnowszą rzecz ze schowka PC.
        var offersPCClipboard = false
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
    private let backgroundWriteKey = "backgroundClipboardWrite"
    private var clipboardSyncing = false

    /// Zapis schowka zrobiony w tle. iOS mógł go odrzucić bez błędu, więc sprawdzamy go po otwarciu aplikacji.
    private struct BackgroundWrite: Codable {
        let id: String
        let before: Int
        let after: Int
    }

    private var backgroundWrite: BackgroundWrite? {
        get {
            guard let data = UserDefaults.standard.data(forKey: backgroundWriteKey) else { return nil }
            return try? JSONDecoder().decode(BackgroundWrite.self, from: data)
        }
        set {
            if let newValue, let data = try? JSONEncoder().encode(newValue) {
                UserDefaults.standard.set(data, forKey: backgroundWriteKey)
            } else {
                UserDefaults.standard.removeObject(forKey: backgroundWriteKey)
            }
        }
    }

    /// Był sparowany komputer sprzed szyfrowania – ekran startowy prosi o nowy kod QR.
    @Published private(set) var needsRepair = false
    /// Nazwa komputera, który sam zakończył połączenie – ekran parowania mówi, co się stało.
    @Published private(set) var endedBy: String?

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
        endedBy = nil
        pairing = newPairing
        newPairing.save()
        UserDefaults.standard.removeObject(forKey: lastAppliedKey)
        Task { await connect() }
        return true
    }

    /// „Rozłącz komputer” w Ustawieniach. Komputer też się o tym dowiaduje (jeśli jest w zasięgu).
    func unpair() {
        if let pairing {
            Task { try? await PCClient.unpair(pairing) }
        }
        forgetPC()
    }

    /// Parowanie skończył komputer: powiedział to sam albo nie przyjmuje już naszego klucza.
    /// token: klucz, którego to dotyczy – spóźniona odpowiedź nie może skasować nowego parowania.
    func unpairedByPC(token: String) {
        guard let current = pairing, current.token == token else { return }
        let name = current.pcName
        forgetPC()
        endedBy = name
        UINotificationFeedbackGenerator().notificationOccurred(.warning)
    }

    private func forgetPC() {
        ActivityStore.shared.clearCache()
        pairing = nil
        status = .idle
        inbox = []
        Pairing.clearSaved()
    }

    /// Sprawdza połączenie, a potem pobiera świeży schowek z PC (jeśli jest nowy).
    func connect() async {
        guard let current = pairing else { return }
        await stashPhoneClipboard() // zanim cokolwiek: skopiowana rzecz nie może przepaść, nawet gdy komputera nie ma
        if case .connecting = status { return }
        status = .connecting
        await ActivityStore.shared.applyPending() // „Stuknij, aby wkleić z PC” – najpierw, bez czekania na połączenie
        do {
            let (ip, response) = try await PCClient.hello(current, deviceName: UIDevice.current.name)
            guard pairing?.token == current.token else { return } // rozłączono albo sparowano od nowa w trakcie łączenia
            remember(ip: ip, pcName: response.pcName)
            status = .connected(pcName: response.pcName)
        } catch PCClientError.unauthorized {
            // Odpowiedział nasz komputer (certyfikat się zgadza), ale klucz jest już nieważny – ponawianie nic nie da.
            unpairedByPC(token: current.token)
            return
        } catch {
            guard pairing?.token == current.token else { return }
            status = .failed(error.localizedDescription)
            if let kept = ActivityStore.shared.newestWaiting, Date().timeIntervalSince(kept.at) < 30 {
                show("clock", "Schowek zapisany. Trafi na PC, gdy się połączy")
            }
            return
        }
        await syncClipboards()
        await refreshInbox()
        // W trakcie łączenia mogło dojść coś nowego (np. szybkie wyjście z aplikacji i powrót).
        if ActivityStore.shared.newestWaiting != nil { await syncClipboards() }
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

    private func stashPhoneClipboard() async {
        // Zaraz po powrocie iOS potrafi jeszcze uważać aplikację za nieaktywną i wtedy nie daje schowka.
        for _ in 0..<10 where UIApplication.shared.applicationState == .inactive {
            try? await Task.sleep(nanoseconds: 100_000_000)
        }
        guard !BackgroundKeeper.inBackground else { return }
        // Tekst z PC wstawiony w tle to nie jest nowa rzecz z iPhone'a.
        if let write = backgroundWrite, write.after == UIPasteboard.general.changeCount { return }
        ActivityStore.shared.stashPhoneClipboard()
    }

    /// Połączenie wróciło, gdy aplikacja działa w tle: to, co czekało na komputer, leci od razu.
    /// Schowka iPhone'a w tle nie ruszamy – uzgodni go następne otwarcie.
    func deliverInBackground() async {
        guard pairing != nil, !clipboardSyncing else { return }
        _ = await ActivityStore.shared.deliver()
    }

    /// Po otwarciu aplikacji: uzgodnienie obu schowków.
    /// Nowe tylko po jednej stronie – kopiuje się na drugą. Nowe po obu: rzecz, która czekała na połączenie, ma swoją
    /// godzinę, więc wygrywa nowsza. Skopiowanej przed tym otwarciem nikt nie nadpisuje (iOS nie mówi, kiedy ją skopiowano):
    /// iPhone trafia do historii, a o PC mówi pasek z „Kopiuj”.
    private func syncClipboards() async {
        guard let current = pairing, !clipboardSyncing else { return }
        clipboardSyncing = true
        defer { clipboardSyncing = false }

        let defaults = UserDefaults.standard
        let item: ClipboardItem?
        do {
            item = try await PCClient.getClipboard(current).item
        } catch {
            return // bez wiedzy, co jest na PC, niczego nie wysyłamy – następne otwarcie spróbuje znowu
        }
        let activity = ActivityStore.shared
        if activity.takePendingApplied() {
            // W schowku jest wpis wybrany ręcznie na PC – ani bieżący schowek PC, ani czekające rzeczy go nie zastępują.
            backgroundWrite = nil
            if let item { defaults.set(item.id, forKey: lastAppliedKey) }
            _ = await activity.deliver(historyOnly: true)
            return
        }
        let applied = defaults.string(forKey: lastAppliedKey)
        var pcNew = item.map { $0.source != "phone" && $0.id != applied } ?? false

        if let write = backgroundWrite {
            backgroundWrite = nil
            let count = UIPasteboard.general.changeCount
            if let item, pcNew, write.id == item.id {
                if count == write.after {
                    // Zapis w tle jest ostatnią zmianą. Powtarzamy go po cichu, bo iOS mógł go przyjąć tylko pozornie.
                    _ = await activity.deliver(historyOnly: true)
                    await apply(item, from: current, quiet: true)
                    return
                }
                if count != write.before { pcNew = false } // przyjęty, a potem skopiowano coś na iPhonie
            }
            if count == write.after { activity.notePasteboardWritten() }
        }

        guard let newest = activity.newestWaiting else {
            guard let item else { return }
            if pcNew, defaults.bool(forKey: AppSettings.autoCopyFromPC) {
                await apply(item, from: current)
            } else {
                defaults.set(item.id, forKey: lastAppliedKey)
            }
            return
        }

        // Oznaczamy od razu: wysłanie schowka iPhone'a zmienia historię i wywołałoby kolejne pobranie.
        if let item { defaults.set(item.id, forKey: lastAppliedKey) }
        if let item, pcNew, item.kind != "image", newest.text == item.text {
            activity.dropNewestWaiting() // po obu stronach to samo
            _ = await activity.deliver(historyOnly: true)
            return
        }
        // Zapamiętane przy tym otwarciu: nie wiadomo, kiedy naprawdę to skopiowano. Starsze mają swoją godzinę.
        let unsure = pcNew && !newest.force && Date().timeIntervalSince(newest.at) < 60
        switch await activity.deliver(historyOnly: unsure) {
        case .nothing:
            break
        case .failed:
            defaults.set(applied, forKey: lastAppliedKey) // następne połączenie zacznie od początku
        case .done(_, _, _) where unsure:
            show("doc.on.clipboard", item?.kind == "image" ? "Na PC też jest nowy obraz" : "Na PC też jest nowy tekst",
                 offersPCClipboard: true)
        case .done(_, true, _):
            // Na komputerze skopiowano coś później: to ono jest teraz w obu schowkach, a rzecz z iPhone'a w historii.
            if let item, pcNew, defaults.bool(forKey: AppSettings.autoCopyFromPC) { await apply(item, from: current) }
        case .done(let onPC, false, let image):
            if image {
                show("photo.on.rectangle", onPC ? "Obraz ze schowka jest już na PC" : "Obraz ze schowka dodany do historii")
            } else {
                show(onPC ? "arrow.up.doc.on.clipboard" : "clock.arrow.circlepath",
                     onPC ? "Schowek iPhone'a jest już na PC" : "Schowek iPhone'a dodany do historii")
            }
        }
    }

    /// Schowek PC -> iPhone.
    /// automatic: zmiana na PC przy działającym Tandem - tylko jeśli skopiowano coś nowego.
    func fetchClipboard(automatic: Bool) async {
        guard let current = pairing else { return }
        if automatic, clipboardSyncing { return }
        if !automatic { clipboardBusy = true }
        defer { if !automatic { clipboardBusy = false } }

        do {
            let (ip, item) = try await PCClient.getClipboard(current)
            remember(ip: ip)
            if automatic, clipboardSyncing { return }

            guard let item else {
                if !automatic { show("doc.on.clipboard", "Schowek na komputerze jest pusty") }
                return
            }

            if automatic {
                let defaults = UserDefaults.standard
                if item.id == defaults.string(forKey: lastAppliedKey) || item.source == "phone"
                    || !defaults.bool(forKey: AppSettings.autoCopyFromPC) {
                    // Nic nowego albo to tekst, który sami wysłaliśmy z telefonu.
                    defaults.set(item.id, forKey: lastAppliedKey)
                    return
                }
                if BackgroundKeeper.inBackground {
                    if backgroundWrite?.id != item.id { await applyInBackground(item, from: current) }
                    return
                }
            }
            await apply(item, from: current)
        } catch {
            if !automatic { showError(error) }
        }
    }

    private func write(_ item: ClipboardItem, from current: Pairing) async -> Bool {
        if item.kind == "image" {
            guard let data = try? await PCClient.clipboardImage(current, id: item.id),
                  let image = UIImage(data: data) else { return false }
            UIPasteboard.general.image = image
        } else {
            UIPasteboard.general.string = item.text
        }
        return true
    }

    private func apply(_ item: ClipboardItem, from current: Pairing, quiet: Bool = false) async {
        guard await write(item, from: current) else { return }
        ActivityStore.shared.notePasteboardWritten()
        UserDefaults.standard.set(item.id, forKey: lastAppliedKey)
        lastClipboardText = item.text
        guard !quiet else { return }
        UINotificationFeedbackGenerator().notificationOccurred(.success)
        show("arrow.down.doc.on.clipboard", item.kind == "image" ? "Obraz z PC jest w schowku" : "Skopiowano z PC: \(preview(item.text))")
    }

    /// W tle nie oznaczamy wpisu jako pobranego – rozstrzygnie to `syncClipboards` po otwarciu aplikacji.
    private func applyInBackground(_ item: ClipboardItem, from current: Pairing) async {
        let before = UIPasteboard.general.changeCount
        guard await write(item, from: current) else { return }
        let after = UIPasteboard.general.changeCount
        if after != before { backgroundWrite = BackgroundWrite(id: item.id, before: before, after: after) }
        BackgroundKeeper.shared.noteClipboard(item)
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

    func show(_ icon: String, _ text: String, isError: Bool = false, offersPCClipboard: Bool = false) {
        let banner = Banner(icon: icon, text: text, isError: isError, offersPCClipboard: offersPCClipboard)
        self.banner = banner
        Task {
            try? await Task.sleep(nanoseconds: offersPCClipboard ? 8_000_000_000 : 3_500_000_000)
            if self.banner?.id == banner.id { self.banner = nil }
        }
    }
}
