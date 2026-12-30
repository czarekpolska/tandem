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
    /// Czy iOS pozwala Tandem pokazywać powiadomienia (nil = jeszcze nie wiadomo).
    @Published private(set) var notesAllowed: Bool?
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
        static let clipboard = "tandem.background.clipboard"
        static let camera = "tandem.background.camera"
        static let paste = "tandem.background.paste"
    }

    /// Powiadomienia o schowku mają wyskakiwać na ekranie (Ustawienia → Powiadomienia w tle).
    static var clipboardBanner: Bool { UserDefaults.standard.bool(forKey: AppSettings.noteClipboardBanner) }

    nonisolated static func isClipboardNote(_ id: String) -> Bool { id == NoteID.paste || id == NoteID.clipboard }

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
    private var notedClip: String?
    private var clipboardNoteExpiry: Task<Void, Never>?
    private var lastCameraNote = Date.distantPast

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
        var notes = [NoteID.stopped, NoteID.file, NoteID.phone, NoteID.clipboard, NoteID.camera, NoteID.paste]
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
            try? AVAudioSession.sharedInstance().setPreferredIOBufferDuration(0) // 0 = domyślny
        }
        finishSession()
        if Self.enabled { askForNotes() } // 0.9.14 pytało bez dźwięku; przy udzielonej zgodzie iOS nie pyta drugi raz
    }

    /// Przy włączaniu przełącznika: zgoda na powiadomienia. Bez niej tryb działa, ale bez napisów i bez Zadzwoń / SMS.
    func askForNotes() {
        UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound]) { _, _ in
            Task { @MainActor in await self.refreshNotesAllowed() }
        }
    }

    func refreshNotesAllowed() async {
        let settings = await UNUserNotificationCenter.current().notificationSettings()
        notesAllowed = settings.authorizationStatus == .notDetermined ? nil : settings.authorizationStatus == .authorized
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

    /// „Wyślij do schowka iPhone'a” z PC, gdy aplikacja jest w tle: po stuknięciu otwiera się Tandem i wkleja wpis
    /// (`ActivityStore.applyPending`). false = brak zgody na powiadomienia – wpis i tak czeka na otwarcie aplikacji.
    static func askToPaste(_ preview: String) async -> Bool {
        let center = UNUserNotificationCenter.current()
        let settings = await center.notificationSettings()
        guard settings.authorizationStatus == .authorized, settings.alertSetting == .enabled else { return false }
        let content = UNMutableNotificationContent()
        content.title = "Stuknij, aby wkleić z PC"
        content.body = preview
        content.sound = .default
        do {
            try await center.add(UNNotificationRequest(identifier: NoteID.paste, content: content, trigger: nil))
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
            // Jak najrzadsze wybudzenia procesora: ciszy nie trzeba dostarczać co ~20 ms (iOS da najdłuższy bufor, jaki może).
            try? audio.setPreferredIOBufferDuration(0.2)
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
        // Komputer wrócił, a na iPhonie czeka coś skopiowanego bez połączenia.
        LinkClient.shared.$connected.removeDuplicates().filter { $0 }.sink { [weak self] _ in
            Task { @MainActor in
                guard let self, self.running else { return }
                await self.store?.deliverInBackground()
            }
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
        guard !fresh.isEmpty, UserDefaults.standard.bool(forKey: AppSettings.noteFiles) else { return }
        post(NoteID.file, title: fresh.count == 1 ? "Plik z PC czeka" : "Z PC czeka \(plikow(fresh.count))",
             body: "Stuknij, aby otworzyć Tandem i pobrać.", quiet: false)
    }

    /// Na PC skopiowano coś nowego. Bez dźwięku i w jednym wpisie (na PC kopiuje się bardzo często); baner tylko na życzenie.
    func noteClipboard(_ item: ClipboardItem) {
        guard running, notedClip != item.id, UserDefaults.standard.bool(forKey: AppSettings.noteClipboard) else { return }
        notedClip = item.id
        post(NoteID.clipboard, title: item.kind == "image" ? "Nowy obraz z PC" : "Nowy tekst z PC",
             body: "Stuknij, aby mieć go w schowku.", banner: Self.clipboardBanner)
        // Wpis sam znika po 15 minutach (nowszy tekst liczy czas od nowa).
        clipboardNoteExpiry?.cancel()
        clipboardNoteExpiry = Task { @MainActor in
            try? await Task.sleep(nanoseconds: 15 * 60 * 1_000_000_000)
            guard !Task.isCancelled else { return }
            UNUserNotificationCenter.current().removeDeliveredNotifications(withIdentifiers: [NoteID.clipboard])
        }
    }

    /// Aplikacja na PC chce obrazu z kamery, a w tle iOS nie daje aparatu. Najwyżej raz na minutę.
    func noteCamera() {
        guard running, UserDefaults.standard.bool(forKey: AppSettings.noteCamera),
              Date().timeIntervalSince(lastCameraNote) > 60 else { return }
        lastCameraNote = Date()
        post(NoteID.camera, title: "PC prosi o kamerę", body: "Stuknij, aby włączyć obraz.", quiet: false,
             info: [NoteRouter.cameraKey: true])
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
                LinkClient.shared.checkAlive()
                if minute % 5 == 0 { self.scheduleStoppedNote() }
                minute += 1
                try? await Task.sleep(nanoseconds: 60_000_000_000)
            }
        }
    }

    private var isCharging: Bool { [.charging, .full].contains(UIDevice.current.batteryState) }

    // MARK: - Napisy

    private func postRunningNote() {
        Task { @MainActor [weak self] in
            // Chwila po wyjściu iOS potrafi jeszcze uważać aplikację za otwartą i wtedy pomija powiadomienie.
            for _ in 0..<5 {
                try? await Task.sleep(nanoseconds: 1_500_000_000)
                guard let self, self.running else { return }
                if Self.inBackground { break }
            }
            guard let self, self.running else { return }
            // Za każdym razem nowy identyfikator: usuwanie poprzedniego wpisu jest asynchroniczne i mogłoby trafić w nowy.
            let id = "tandem.background.running." + UUID().uuidString
            UserDefaults.standard.set(id, forKey: Keys.runningNote)
            self.post(id, title: "Tandem działa w tle", body: "Dotknij, aby otworzyć.")
        }
    }

    /// Odsuwany co 5 minut. Pokaże się tylko wtedy, gdy iOS zamknął aplikację i nie ma jej kto odsunąć.
    private func scheduleStoppedNote() {
        post(NoteID.stopped, title: "Tandem nie działa już w tle", body: "Otwórz go, aby znów połączyć się z PC.", after: 12 * 60)
    }

    /// quiet = cichy wpis w Centrum powiadomień: bez dźwięku, bez banera i bez wybudzania ekranu.
    /// banner = baner na ekranie, ale nadal bez dźwięku.
    private func post(_ id: String, title: String, body: String, after seconds: TimeInterval? = nil, quiet: Bool = true,
                      banner: Bool = false, info: [String: Any] = [:]) {
        let content = UNMutableNotificationContent()
        content.title = title
        content.body = body
        content.userInfo = info
        if quiet {
            content.interruptionLevel = banner ? .active : .passive
            content.threadIdentifier = "tandem.background"
        } else {
            content.sound = .default
        }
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

/// Stuknięcie w powiadomienie: „Zadzwoń: …” / „SMS: …” otwiera Telefon albo Wiadomości, „PC prosi o kamerę” – Kamerę.
/// Pozostałe tylko otwierają Tandem (schowek i pliki uzgadniają się wtedy same).
final class NoteRouter: NSObject, UNUserNotificationCenterDelegate {
    static let shared = NoteRouter()
    static let urlKey = "url"
    static let cameraKey = "camera"

    /// Bez tego iOS po cichu wyrzuca powiadomienia wysłane, gdy uważa aplikację za otwartą (np. tuż po wyjściu z niej).
    func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification,
                                withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void) {
        let id = notification.request.identifier
        let banner = BackgroundKeeper.isClipboardNote(id) && UserDefaults.standard.bool(forKey: AppSettings.noteClipboardBanner)
        completionHandler(banner ? [.list, .banner, .sound] : [.list])
    }

    func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse,
                                withCompletionHandler completionHandler: @escaping () -> Void) {
        let info = response.notification.request.content.userInfo
        let raw = info[Self.urlKey] as? String
        let camera = info[Self.cameraKey] as? Bool == true
        let tapped = response.actionIdentifier == UNNotificationDefaultActionIdentifier
        completionHandler()
        guard tapped else { return }
        if camera {
            LinkClient.shared.openCamera()
            return
        }
        guard let raw, let url = URL(string: raw), ["tel", "sms"].contains(url.scheme ?? "") else { return }
        Task { @MainActor in
            // Aplikacja dopiero wraca na ekran – otwieranie innych aplikacji działa, gdy jest już aktywna.
            for _ in 0..<30 where UIApplication.shared.applicationState != .active {
                try? await Task.sleep(nanoseconds: 100_000_000)
            }
            UIApplication.shared.open(url, options: [:], completionHandler: nil)
        }
    }
}
