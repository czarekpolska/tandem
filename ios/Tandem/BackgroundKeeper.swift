import AVFoundation
import Combine
import UIKit
import UserNotifications

/// EKSPERYMENT „Działaj w tle” (Ustawienia, domyślnie wyłączone).
///
/// iOS wstrzymuje aplikację kilka sekund po wyjściu, chyba że odtwarza ona dźwięk. Odtwarzamy więc ciszę, zmieszaną
/// z innymi aplikacjami (`mixWithOthers` – Spotify gra dalej), i dzięki temu połączenie z PC zostaje.
/// Aparatu ani odczytu schowka iPhone'a iOS w tle nie daje. System i tak może zamknąć aplikację, kiedy zechce.
@MainActor
final class BackgroundKeeper: ObservableObject {
    static let shared = BackgroundKeeper()

    /// Wynik ostatniej pracy w tle: czas i bateria (do oceny eksperymentu).
    @Published private(set) var summary = UserDefaults.standard.string(forKey: Keys.summary)
    private(set) var running = false

    private enum Keys {
        static let summary = "backgroundSummary"
        static let session = "backgroundSession"
        static let runningNote = "backgroundRunningNote"
    }

    private enum NoteID {
        static let stopped = "tandem.background.stopped"
        static let file = "tandem.background.file"
        static let phone = "tandem.background.phone"
    }

    /// Zapis trwającej pracy w tle – przetrwa zamknięcie aplikacji przez iOS.
    private struct Session: Codable {
        var start: Date
        var startLevel: Float
        var last: Date
        var lastLevel: Float
        var charged: Bool
    }

    private var player: AVAudioPlayer?
    private var heartbeat: Task<Void, Never>?
    private var observers: Set<AnyCancellable> = []
    private weak var store: PairingStore?
    private var knownFiles: Set<String> = []

    private init() {}

    static var inBackground: Bool { UIApplication.shared.applicationState == .background }

    private static var enabled: Bool { UserDefaults.standard.bool(forKey: AppSettings.background) }

    // MARK: - Wejście i wyjście

    /// Aplikacja zaraz zejdzie z ekranu: ciszę włączamy już teraz, bo w tle iOS potrafi odmówić startu dźwięku.
    func prepare() {
        guard Self.enabled, !running, !Self.inBackground else { return }
        _ = play()
    }

    /// Aplikacja schodzi w tło. false = wyłączone albo się nie udało – połączenia trzeba zamknąć jak zwykle.
    func enter(_ store: PairingStore) -> Bool {
        guard Self.enabled, store.pairing != nil else { return false }
        if running { return true }
        guard play() else { return false }
        running = true
        self.store = store
        knownFiles = Set(store.inbox.map(\.id))

        UIDevice.current.isBatteryMonitoringEnabled = true
        let level = UIDevice.current.batteryLevel
        save(Session(start: Date(), startLevel: level, last: Date(), lastLevel: level, charged: isCharging))
        watch()
        postRunningNote()
        startHeartbeat()
        return true
    }

    /// Aplikacja wróciła na ekran (albo wystartowała od nowa po tym, jak iOS ją zamknął).
    func leave() {
        let center = UNUserNotificationCenter.current()
        var notes = [NoteID.stopped, NoteID.file, NoteID.phone]
        if let id = UserDefaults.standard.string(forKey: Keys.runningNote) { notes.append(id) }
        center.removeDeliveredNotifications(withIdentifiers: notes)
        center.removePendingNotificationRequests(withIdentifiers: notes)
        if running {
            running = false
            heartbeat?.cancel()
            heartbeat = nil
            observers.removeAll()
        }
        if let player {
            player.stop()
            self.player = nil
            try? AVAudioSession.sharedInstance().setActive(false, options: [.notifyOthersOnDeactivation])
        }
        finishSession()
        if Self.enabled { askForNotes() } // 0.9.14 pytało bez dźwięku; przy udzielonej zgodzie iOS nie pyta drugi raz
    }

    /// Przy włączaniu przełącznika: zgoda na powiadomienia. Bez niej tryb działa, ale bez napisów i bez Zadzwoń / SMS.
    func askForNotes() {
        UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound]) { _, _ in }
    }

    /// Zadzwoń / SMS z PC, gdy aplikacja jest w tle. iOS nie pozwala wtedy otworzyć Telefonu, więc prosimy o stuknięcie
    /// w powiadomienie (dalej NoteRouter). false = użytkownik nie zgodził się na powiadomienia.
    static func askToOpen(_ url: URL, title: String) async -> Bool {
        let center = UNUserNotificationCenter.current()
        let settings = await center.notificationSettings()
        guard settings.authorizationStatus == .authorized, settings.alertSetting == .enabled else { return false }
        let content = UNMutableNotificationContent()
        content.title = title
        content.body = "Stuknij, aby przejść dalej."
        content.sound = .default
        content.userInfo = [NoteRouter.urlKey: url.absoluteString]
        do {
            try await center.add(UNNotificationRequest(identifier: NoteID.phone, content: content, trigger: nil))
            return true
        } catch {
            return false
        }
    }

    /// Czy zapis do schowka się przyjął – w tle iOS może go po cichu odrzucić.
    static func clipboardAccepted(since changeCount: Int) -> Bool {
        !inBackground || UIPasteboard.general.changeCount != changeCount
    }

    // MARK: - Cisza

    private func play() -> Bool {
        do {
            let audio = AVAudioSession.sharedInstance()
            try audio.setCategory(.playback, mode: .default, options: [.mixWithOthers])
            try audio.setActive(true)
            let player = try self.player ?? AVAudioPlayer(data: Self.silence)
            player.numberOfLoops = -1
            self.player = player
            return player.play()
        } catch {
            return false
        }
    }

    /// 10 s ciszy: WAV, 8 kHz, mono, 16 bitów.
    private static let silence: Data = {
        let rate: UInt32 = 8000
        let size: UInt32 = rate * 2 * 10
        var data = Data()
        func add<T: FixedWidthInteger>(_ value: T) {
            withUnsafeBytes(of: value.littleEndian) { data.append(contentsOf: $0) }
        }
        data.append(contentsOf: Array("RIFF".utf8)); add(36 + size)
        data.append(contentsOf: Array("WAVEfmt ".utf8)); add(UInt32(16))
        add(UInt16(1)); add(UInt16(1)); add(rate); add(rate * 2); add(UInt16(2)); add(UInt16(16))
        data.append(contentsOf: Array("data".utf8)); add(size)
        data.append(Data(count: Int(size)))
        return data
    }()

    // MARK: - W trakcie

    private func watch() {
        observers.removeAll()
        let center = NotificationCenter.default
        // Po rozmowie albo alarmie iOS zatrzymuje dźwięk – wznawiamy, żeby nie zasnąć.
        center.publisher(for: AVAudioSession.interruptionNotification).sink { [weak self] note in
            let raw = note.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt
            guard raw == AVAudioSession.InterruptionType.ended.rawValue else { return }
            Task { @MainActor in self?.resume() }
        }.store(in: &observers)
        center.publisher(for: AVAudioSession.mediaServicesWereResetNotification).sink { [weak self] _ in
            Task { @MainActor in
                self?.player = nil
                self?.resume()
            }
        }.store(in: &observers)
        // Na PC coś skopiowano albo wysłano plik. Widoki w tle się nie odświeżają, więc robimy to tutaj.
        LinkClient.shared.$historyEvents.dropFirst().sink { [weak self] _ in
            Task { @MainActor in await self?.historyChanged() }
        }.store(in: &observers)
    }

    private func resume() {
        guard running else { return }
        _ = play()
    }

    private func historyChanged() async {
        guard running, let store else { return }
        await store.fetchClipboard(automatic: true)
        await store.refreshInbox()
        guard running else { return }
        let fresh = store.inbox.filter { !knownFiles.contains($0.id) }
        knownFiles = Set(store.inbox.map(\.id))
        guard let file = fresh.last else { return }
        post(NoteID.file, title: fresh.count == 1 ? "Plik z PC czeka" : "Z PC czeka \(plikow(fresh.count))",
             body: fresh.count == 1 ? file.name : "Otwórz Tandem, aby je pobrać.")
    }

    private func startHeartbeat() {
        heartbeat?.cancel()
        heartbeat = Task { @MainActor [weak self] in
            var minute = 0
            while !Task.isCancelled {
                guard let self, self.running else { return }
                if self.player?.isPlaying != true { self.resume() }
                if var session = self.loadSession() {
                    session.last = Date()
                    session.lastLevel = UIDevice.current.batteryLevel
                    session.charged = session.charged || self.isCharging
                    self.save(session)
                }
                if minute % 5 == 0 { self.scheduleStoppedNote() }
                minute += 1
                try? await Task.sleep(nanoseconds: 60_000_000_000)
            }
        }
    }

    private var isCharging: Bool { [.charging, .full].contains(UIDevice.current.batteryState) }

    // MARK: - Napisy

    private func postRunningNote() {
        // Za każdym razem nowy identyfikator: usuwanie poprzedniego wpisu jest asynchroniczne i mogłoby trafić w nowy.
        let id = "tandem.background.running." + UUID().uuidString
        UserDefaults.standard.set(id, forKey: Keys.runningNote)
        post(id, title: "Tandem działa w tle", body: "Dotknij, aby otworzyć.")
    }

    /// Odsuwany co 5 minut. Pokaże się tylko wtedy, gdy iOS zamknął aplikację i nie ma jej kto odsunąć.
    private func scheduleStoppedNote() {
        post(NoteID.stopped, title: "Tandem nie działa już w tle", body: "Otwórz go, aby znów połączyć się z PC.", after: 12 * 60)
    }

    /// Cichy wpis w Centrum powiadomień: bez dźwięku, bez banera i bez wybudzania ekranu.
    private func post(_ id: String, title: String, body: String, after seconds: TimeInterval? = nil) {
        let content = UNMutableNotificationContent()
        content.title = title
        content.body = body
        content.interruptionLevel = .passive
        content.threadIdentifier = "tandem.background"
        let trigger = seconds.map { UNTimeIntervalNotificationTrigger(timeInterval: $0, repeats: false) }
        UNUserNotificationCenter.current().add(UNNotificationRequest(identifier: id, content: content, trigger: trigger))
    }

    // MARK: - Pomiar

    private func loadSession() -> Session? {
        guard let data = UserDefaults.standard.data(forKey: Keys.session) else { return nil }
        return try? JSONDecoder().decode(Session.self, from: data)
    }

    private func save(_ session: Session) {
        UserDefaults.standard.set(try? JSONEncoder().encode(session), forKey: Keys.session)
    }

    private func finishSession() {
        guard var session = loadSession() else { return }
        UserDefaults.standard.removeObject(forKey: Keys.session)
        // Ostatni znak życia dawniej niż 3 minuty temu = iOS po drodze wstrzymał albo zamknął aplikację.
        let alive = Date().timeIntervalSince(session.last) < 180
        if alive {
            UIDevice.current.isBatteryMonitoringEnabled = true
            session.last = Date()
            session.lastLevel = UIDevice.current.batteryLevel
        }
        let seconds = session.last.timeIntervalSince(session.start)
        guard seconds >= 60 || !alive else { return } // szybkie przełączenie aplikacji nic nie mówi
        var text = "Ostatnio w tle: " + DurationText.uptime(Int64(seconds))
        if session.charged {
            text += ", z ładowaniem"
        } else if session.startLevel >= 0, session.lastLevel >= 0 {
            let used = max(0, Int(((session.startLevel - session.lastLevel) * 100).rounded()))
            text += ", bateria −\(used)% (cały telefon)"
        }
        if !alive { text += ". Potem Tandem został zatrzymany" }
        text += "."
        summary = text
        UserDefaults.standard.set(text, forKey: Keys.summary)
    }
}

/// Stuknięcie w powiadomienie „Zadzwoń: …” / „SMS: …” otwiera Telefon albo Wiadomości.
final class NoteRouter: NSObject, UNUserNotificationCenterDelegate {
    static let shared = NoteRouter()
    static let urlKey = "url"

    func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse,
                                withCompletionHandler completionHandler: @escaping () -> Void) {
        let raw = response.notification.request.content.userInfo[Self.urlKey] as? String
        let tapped = response.actionIdentifier == UNNotificationDefaultActionIdentifier
        completionHandler()
        guard tapped, let raw, let url = URL(string: raw), ["tel", "sms"].contains(url.scheme ?? "") else { return }
        Task { @MainActor in
            // Aplikacja dopiero wraca na ekran – otwieranie innych aplikacji działa, gdy jest już aktywna.
            for _ in 0..<30 where UIApplication.shared.applicationState != .active {
                try? await Task.sleep(nanoseconds: 100_000_000)
            }
            UIApplication.shared.open(url, options: [:], completionHandler: nil)
        }
    }
}
