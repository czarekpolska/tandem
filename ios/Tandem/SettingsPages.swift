import Contacts
import Photos
import SwiftUI
import UIKit

// Podstrony Ustawień: każda kategoria z listy ma swoją.

/// Wspólny układ podstrony: tytuł u góry, karty jedna pod drugą.
struct SettingsPage<Content: View>: View {
    let title: String
    @ViewBuilder var content: Content

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 22) { content }
                .padding(.horizontal, 16)
                .padding(.top, 12)
                .padding(.bottom, 24)
        }
        .tabBarSpace()
        .background(Theme.window.ignoresSafeArea())
        .navigationTitle(title)
        .navigationBarTitleDisplayMode(.inline)
    }
}

/// Karta z małym nagłówkiem i wyjaśnieniem pod spodem.
struct SettingsGroup<Content: View>: View {
    var title: String?
    var note: LocalizedStringKey?
    @ViewBuilder var content: Content

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            if let title { CardCaption(text: title) }
            RowCard { content }
            if let note { CardNote(text: note) }
        }
    }
}

/// Wiersz, który otwiera ustawienia iOS.
private struct SystemSettingsRow: View {
    let icon: String
    let title: String
    let subtitle: String

    var body: some View {
        Button { LinkPermissions.openSettings() } label: {
            LookRow(icon: icon, title: title, subtitle: subtitle, lines: 2) { RowArrow() }
        }
        .buttonStyle(.plain)
    }
}

// MARK: - Wygląd

struct AppearancePage: View {
    @AppStorage(AppTheme.key) private var theme: AppTheme = .system
    @AppStorage(ThemeSchedule.dayKey) private var day = ThemeSchedule.defaultDay
    @AppStorage(ThemeSchedule.nightKey) private var night = ThemeSchedule.defaultNight

    var body: some View {
        SettingsPage(title: "Wygląd") {
            SettingsGroup(title: "Motyw", note: note) {
                HStack(alignment: .top, spacing: 0) {
                    ForEach(AppTheme.allCases) { option in
                        ThemeOption(option: option, selected: theme == option) { point in
                            guard theme != option else { return }
                            UIImpactFeedbackGenerator(style: .light).impactOccurred()
                            withAnimation(.spring(response: 0.35, dampingFraction: 0.85)) { theme = option }
                            ThemeController.shared.apply(from: point)
                        }
                    }
                }
                .padding(.vertical, 18)
                .padding(.horizontal, 4)
            }

            if theme == .schedule {
                SettingsGroup(title: "Kiedy zmieniać", note: scheduleNote) {
                    TimeRow(icon: "sun.max", title: "Dzień od", minutes: $day)
                    RowDivider()
                    TimeRow(icon: "moon", title: "Noc od", minutes: $night)
                }
                .transition(.opacity.combined(with: .move(edge: .top)))
                .onChange(of: day) { _ in ThemeController.shared.refresh() }
                .onChange(of: night) { _ in ThemeController.shared.refresh() }
            }
        }
    }

    private var note: LocalizedStringKey {
        switch theme {
        case .light, .dark: return "Zawsze taki sam, niezależnie od ustawień iPhone'a."
        case .system: return "Zmienia się razem z wyglądem ustawionym w iPhonie."
        case .schedule: return "W dzień jasny, w nocy ciemny. Godziny ustawiasz niżej."
        }
    }

    private var scheduleNote: LocalizedStringKey {
        let schedule = ThemeSchedule(day: day, night: night)
        guard let next = schedule.nextChange() else { return "Obie godziny są takie same, więc motyw zostaje jasny." }
        let time = TimeText.short(next)
        return schedule.isNight() ? "Teraz jest noc. Jasny wróci o \(time)." : "Teraz jest dzień. Ciemny włączy się o \(time)."
    }
}

/// Wiersz z godziną (zapisaną jako minuty od północy).
private struct TimeRow: View {
    let icon: String
    let title: String
    @Binding var minutes: Int

    var body: some View {
        LookRow(icon: icon, title: title) {
            DatePicker(title, selection: Binding(get: { ThemeSchedule.date(minutes) },
                                                 set: { minutes = ThemeSchedule.minutes($0) }),
                       displayedComponents: .hourAndMinute)
                .labelsHidden()
                .environment(\.locale, Locale(identifier: "pl_PL"))
        }
    }
}

private struct ThemeOption: View {
    let option: AppTheme
    let selected: Bool
    /// Środek rysunku na ekranie – stąd rozlewa się nowy motyw.
    let choose: (CGPoint) -> Void
    @State private var center = CGPoint.zero

    var body: some View {
        Button {
            choose(center)
        } label: {
            VStack(spacing: 10) {
                ThemePreview(theme: option)
                    .padding(3)
                    .overlay(RoundedRectangle(cornerRadius: 17, style: .continuous)
                        .strokeBorder(selected ? Theme.ink : .clear, lineWidth: 2))
                    .onScreenFrame { center = CGPoint(x: $0.midX, y: $0.midY) }
                Text(option.title)
                    .font(.footnote.weight(selected ? .semibold : .regular))
                    .lineLimit(1)
                    .minimumScaleFactor(0.8)
                    .foregroundStyle(Theme.ink)
            }
            .frame(maxWidth: .infinity)
            .contentShape(Rectangle())
        }
        .buttonStyle(PressStyle())
        .accessibilityAddTraits(selected ? [.isSelected] : [])
    }
}

/// Mały rysunek Aktywności w danym motywie („Jak iPhone” = na skos, „Dzień i noc” = góra i dół ze słońcem i księżycem).
private struct ThemePreview: View {
    let theme: AppTheme

    var body: some View {
        ZStack {
            Mini(dark: theme == .dark)
            if theme == .system {
                Mini(dark: true).clipShape(Half())
            }
            if theme == .schedule {
                Mini(dark: true).clipShape(Lower())
                VStack(spacing: 14) {
                    Image(systemName: "sun.max.fill").foregroundStyle(Color(hex: 0xF5A623))
                    Image(systemName: "moon.fill").foregroundStyle(.white)
                }
                .font(.system(size: 17))
                .padding(.vertical, 10)
                .padding(.horizontal, 8)
                .background(Color(hex: 0x6F93B5), in: Capsule())
            }
        }
        .frame(width: 84, height: 172)
        .scaleEffect(68 / 84)
        .frame(width: 68, height: 139)
        .clipShape(RoundedRectangle(cornerRadius: 14, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 14, style: .continuous).strokeBorder(Theme.rim.opacity(0.7), lineWidth: 1))
        .accessibilityHidden(true)
    }

    private struct Lower: Shape {
        func path(in rect: CGRect) -> Path {
            Path(CGRect(x: rect.minX, y: rect.midY, width: rect.width, height: rect.height / 2))
        }
    }

    private struct Half: Shape {
        func path(in rect: CGRect) -> Path {
            var path = Path()
            path.addLines([CGPoint(x: rect.maxX, y: rect.minY), CGPoint(x: rect.maxX, y: rect.maxY), CGPoint(x: rect.minX, y: rect.maxY)])
            path.closeSubpath()
            return path
        }
    }

    /// Kolory na stałe (nie z Theme) – rysunek ma pokazywać drugi motyw, a nie bieżący.
    private struct Mini: View {
        let dark: Bool

        var body: some View {
            Canvas { context, size in
                let ink = Color(hex: dark ? 0xF3F3F2 : 0x171717)
                let card = Color(hex: dark ? 0x29292B : 0xFFFFFF)
                func box(_ x: CGFloat, _ y: CGFloat, _ width: CGFloat, _ height: CGFloat, _ radius: CGFloat, _ color: Color) {
                    context.fill(Path(roundedRect: CGRect(x: x, y: y, width: width, height: height), cornerRadius: radius), with: .color(color))
                }
                context.fill(Path(CGRect(origin: .zero, size: size)), with: .color(Color(hex: dark ? 0x0F0F10 : 0xEDEDEB)))
                box(17, 21, 50, 32, 5, Color(hex: dark ? 0x68686A : 0xB4B4B0))
                box(18, 22, 48, 30, 4, Color(hex: 0x0B0B0C))
                box(21, 25, 42, 24, 2, Color(hex: 0x6F93B5))
                box(38, 53, 8, 5, 0, Color(hex: 0x86867F))
                box(26, 64, 32, 5, 2.5, ink)
                box(10, 76, 34, 13, 6.5, ink)
                box(48.5, 76, 13, 13, 6.5, card)
                box(64.5, 76, 13, 13, 6.5, card)
                box(8, 98, 68, 44, 8, card)
                box(15, 107, 36, 4, 2, ink)
                box(15, 121, 46, 4, 2, ink)
                box(8, 150, 52, 14, 7, card)
                box(62, 150, 14, 14, 7, card)
            }
        }
    }
}

// MARK: - Połączenie

struct ConnectionPage: View {
    let pairing: Pairing
    @EnvironmentObject private var store: PairingStore
    @AppStorage(AppSettings.background) private var background = false
    @AppStorage(AppSettings.phoneNotifications) private var phoneNotifications = false
    @ObservedObject private var keeper = BackgroundKeeper.shared
    @ObservedObject private var cable = CableMonitor.shared
    @ObservedObject private var beacon = BluetoothBeacon.shared
    @State private var showUnpair = false

    var body: some View {
        SettingsPage(title: "Połączenie") {
            SettingsGroup(title: "Teraz", note: "Połączenie jest szyfrowane. iPhone łączy się tylko z komputerem, którego kod QR zeskanował.") {
                ConnectionRow(on: store.isConnected && !cable.overCable, title: "Wi-Fi", detail: wifiText) {
                    Image(systemName: "wifi")
                }
                RowDivider()
                ConnectionRow(on: beacon.shown == .connected, title: "Bluetooth", detail: bluetoothText, color: Theme.bluetooth) {
                    BluetoothShape()
                        .stroke(style: StrokeStyle(lineWidth: 2, lineCap: .round, lineJoin: .round))
                        .frame(width: 24, height: 24)
                }
                RowDivider()
                ConnectionRow(on: store.isConnected && cable.overCable, title: "Kabel",
                              detail: cable.overCable ? "Połączono" : "Niepodłączony") {
                    Image(systemName: "cable.connector")
                }
                RowDivider(inset: 16)
                AddressRow(address: (store.pairing ?? pairing).displayAddress)
            }

            if case .failed(let message) = store.status {
                Text(message)
                    .font(.footnote)
                    .foregroundStyle(Theme.danger)
                    .padding(.horizontal, 14)
                    .fixedSize(horizontal: false, vertical: true)
            }

            SettingsGroup(note: "Zużywa więcej baterii. Nie zamykaj Tandem przesunięciem w górę.") {
                ToggleRow(icon: "moon.zzz", title: "Działaj w tle",
                          subtitle: "Galeria, kontakty i schowek działają też po wyjściu z Tandem", isOn: $background)
                    .onChange(of: background) { on in
                        if on { keeper.askForNotes() }
                    }
                if background, let summary = keeper.summary {
                    RowDivider()
                    Text(summary)
                        .font(.footnote)
                        .foregroundStyle(Theme.inkMuted)
                        .padding(.horizontal, 14)
                        .padding(.vertical, 12)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }

            VStack(spacing: 10) {
                Button(store.status == .connecting ? "Łączę…" : "Połącz ponownie") { Task { await store.connect() } }
                    .buttonStyle(WideStyle())
                    .disabled(store.status == .connecting)
                Button("Rozłącz komputer") { showUnpair = true }
                    .buttonStyle(WideStyle(color: Theme.danger))
                    // Na samym przycisku, bo iOS pokazuje pytanie przy widoku, do którego jest podpięte.
                    .confirmationDialog("Rozłączyć \(pairing.pcName)?", isPresented: $showUnpair, titleVisibility: .visible) {
                        Button("Rozłącz", role: .destructive) { store.unpair() }
                    } message: {
                        Text("Aby połączyć ponownie, zeskanujesz kod QR z komputera.")
                    }
            }
        }
    }

    private var wifiText: String {
        switch store.status {
        case .connected: return cable.overCable ? "Teraz działa kabel" : "Połączono"
        case .connecting: return "Łączę…"
        case .failed, .idle: return "Niepołączone"
        }
    }

    private var bluetoothText: String {
        guard phoneNotifications || beacon.pcReceives else { return "Włączysz w Powiadomieniach" }
        return BluetoothText.of(beacon.shown)
    }
}

private struct ConnectionRow<Icon: View>: View {
    let on: Bool
    let title: String
    let detail: String
    var color = Theme.success
    @ViewBuilder var icon: Icon

    var body: some View {
        HStack(spacing: 14) {
            icon
                .font(.system(size: 20, weight: .medium))
                .foregroundStyle(on ? color : Theme.connectionOff)
                .frame(width: 34, height: 34)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.callout).foregroundStyle(Theme.ink)
                Text(detail).font(.footnote).foregroundStyle(Theme.inkMuted)
            }
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 11)
        .accessibilityElement(children: .combine)
    }
}

private enum BluetoothText {
    static func of(_ status: BluetoothBeacon.Status) -> String {
        switch status {
        case .connected: return "Połączono"
        case .bluetoothOff: return "Włącz Bluetooth na iPhonie"
        case .denied: return "Brak zgody na Bluetooth"
        case .failed: return "Bluetooth nie wystartował"
        case .off, .waiting: return "Czeka na komputer"
        }
    }
}

// MARK: - Schowek

struct ClipboardPage: View {
    @AppStorage(AppSettings.autoReadPhoneClipboard) private var autoRead = true
    @AppStorage(AppSettings.autoCopyFromPC) private var autoCopy = true

    var body: some View {
        SettingsPage(title: "Schowek") {
            SettingsGroup(note: "Każdy wpis skopiujesz też ręcznie w zakładce Schowek.") {
                ToggleRow(icon: "arrow.down.doc", title: "Kopiuj z PC",
                          subtitle: "Nowa rzecz z PC od razu trafia do schowka iPhone'a", isOn: $autoCopy)
                RowDivider()
                ToggleRow(icon: "arrow.up.doc", title: "Czytaj przy otwarciu",
                          subtitle: "To, co skopiujesz na iPhonie, trafi do historii", isOn: $autoRead)
            }
            SettingsGroup(note: "W Ustawieniach iOS wybierz **Wklej z innych aplikacji** → **Zezwalaj**. iPhone przestanie pytać za każdym razem.") {
                SystemSettingsRow(icon: "hand.raised", title: "Wklejanie bez pytania", subtitle: "Włączysz w Ustawieniach iOS")
            }
        }
    }
}

// MARK: - Pliki

struct FilesPage: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var computer = ComputerStore.shared

    var body: some View {
        SettingsPage(title: "Pliki") {
            SettingsGroup(title: "Wysyłanie na komputer", note: note) {
                ToggleRow(icon: "hand.raised", title: "Pytaj o zgodę na komputerze",
                          subtitle: "Zdjęcia i pliki wyślą się dopiero, gdy klikniesz tam „Przyjmij”",
                          isOn: Binding(get: { computer.askBeforeReceive ?? false },
                                        set: { on in Task { await computer.setAskBeforeReceive(on, store) } }))
                    .disabled(computer.askBeforeReceive == nil)
            }
        }
        .task { await computer.refresh(store.pairing) }
    }

    private var note: LocalizedStringKey {
        if computer.askBeforeReceive != nil { return "To samo ustawienie jest w Tandem na komputerze: Ustawienia → Pliki i zdjęcia." }
        if computer.info != nil || computer.unsupported { return "Zaktualizuj Tandem na komputerze, żeby to włączyć." }
        return computer.loading ? "Pytam komputer…" : "Połącz się z komputerem, żeby to zmienić."
    }
}

// MARK: - Ekran PC

struct PCScreenPage: View {
    @AppStorage(PCScreenSettings.direct) private var direct = false
    @AppStorage(PCScreenSettings.height) private var height = 0
    @AppStorage(PCScreenSettings.rotates) private var rotates = true

    var body: some View {
        SettingsPage(title: "Ekran PC") {
            SettingsGroup(title: "Sterowanie na start",
                          note: "Gładzik: palec przesuwa kursor. Dotyk: stukasz wprost w obraz, jak na tablecie.") {
                SegmentRow(options: [(false, "Gładzik"), (true, "Dotyk")], selection: $direct)
            }
            SettingsGroup(title: "Jakość", note: "Auto dobiera jakość do połączenia.") {
                SegmentRow(options: [(0, "Auto"), (720, "720p"), (1080, "1080p")], selection: $height)
            }
            SettingsGroup(note: "Ekranu blokady i pytań administratora nie da się pokazać ani obsłużyć. Gdy działa program przeciw oszustwom, na przykład FACEIT, sterowanie samo się wyłącza.") {
                ToggleRow(icon: "rotate.right", title: "Obracaj sam", subtitle: "Pełny ekran, gdy obrócisz telefon", isOn: $rotates)
            }
        }
    }
}

/// Przełącznik segmentowy na karcie.
private struct SegmentRow<Value: Hashable>: View {
    let options: [(value: Value, title: String)]
    @Binding var selection: Value

    var body: some View {
        HStack(spacing: 0) {
            ForEach(options, id: \.value) { option in
                let selected = option.value == selection
                Button {
                    UISelectionFeedbackGenerator().selectionChanged()
                    withAnimation(.spring(response: 0.3, dampingFraction: 0.85)) { selection = option.value }
                } label: {
                    Text(option.title)
                        .font(.subheadline.weight(selected ? .semibold : .regular))
                        .foregroundStyle(Theme.ink)
                        .frame(maxWidth: .infinity)
                        .frame(height: 36)
                        .background(selected ? Theme.segment : Color.clear, in: Capsule())
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(selected ? [.isSelected] : [])
            }
        }
        .padding(4)
        .background(Theme.control, in: Capsule())
        .padding(14)
    }
}

// MARK: - Powiadomienia

struct NotificationsPage: View {
    @EnvironmentObject private var store: PairingStore
    @Environment(\.scenePhase) private var scenePhase
    @ObservedObject private var keeper = BackgroundKeeper.shared
    @ObservedObject private var beacon = BluetoothBeacon.shared
    @AppStorage(AppSettings.background) private var background = false
    @AppStorage(AppSettings.phoneNotifications) private var phoneNotifications = false
    @AppStorage(AppSettings.noteClipboard) private var noteClipboard = true
    @AppStorage(AppSettings.noteClipboardBanner) private var noteClipboardBanner = false
    @AppStorage(AppSettings.noteFiles) private var noteFiles = true
    @AppStorage(AppSettings.noteCamera) private var noteCamera = true

    var body: some View {
        SettingsPage(title: "Powiadomienia") {
            VStack(alignment: .leading, spacing: 22) {
                if background, keeper.notesAllowed == false {
                    SettingsGroup {
                        SystemSettingsRow(icon: "bell.slash", title: "Powiadomienia są wyłączone", subtitle: "Włącz je dla Tandem w Ustawieniach iOS")
                    }
                }

                SettingsGroup(title: "Na iPhonie, gdy Tandem działa w tle",
                              note: background ? "Powiadomienie o tekście przychodzi bez dźwięku i nie pokazuje treści."
                                               : "Najpierw włącz **Działaj w tle** w Ustawienia → Połączenie.") {
                    ToggleRow(icon: "doc.on.clipboard", title: "Nowy tekst z PC", subtitle: "Cicho, w Centrum powiadomień", isOn: $noteClipboard)
                    RowDivider()
                    ToggleRow(icon: "rectangle.topthird.inset.filled", title: "Schowek jako okienko", subtitle: "Baner u góry ekranu", isOn: $noteClipboardBanner)
                    RowDivider()
                    ToggleRow(icon: "tray.and.arrow.down", title: "Plik z PC czeka", isOn: $noteFiles)
                    RowDivider()
                    ToggleRow(icon: "camera", title: "PC prosi o kamerę", isOn: $noteCamera)
                }
                .disabled(!background)
            }

            SettingsGroup(title: "Na komputerze") {
                ToggleRow(icon: "bell.badge", title: "Pokazuj powiadomienia iPhone'a",
                          subtitle: "Na przykład z Messengera, przez Bluetooth", isOn: $phoneNotifications)
                    .onChange(of: phoneNotifications) { _ in beacon.refresh(store.pairing) }
                if phoneNotifications {
                    RowDivider()
                    bluetoothState
                }
            }
        }
        .task { await keeper.refreshNotesAllowed() }
        .onChange(of: scenePhase) { phase in
            if phase == .active { Task { await keeper.refreshNotesAllowed() } }
        }
    }

    @ViewBuilder
    private var bluetoothState: some View {
        if beacon.status == .denied {
            SystemSettingsRow(icon: "hand.raised", title: "Zezwól Tandem na Bluetooth", subtitle: "Włączysz w Ustawieniach iOS")
        } else {
            let color = beacon.shown == .connected ? Theme.bluetooth
                : beacon.status == .bluetoothOff || beacon.status == .failed ? Theme.warning : Theme.inkMuted
            Text(BluetoothText.of(beacon.shown))
                .font(.subheadline)
                .foregroundStyle(color)
                .padding(.leading, 62)
                .padding(.vertical, 13)
        }
    }
}

// MARK: - Galeria i kontakty

/// Zgody i liczby: co widzi okno Tandem na PC (Galeria, Kontakty).
struct AccessPage: View {
    @Environment(\.scenePhase) private var scenePhase
    @State private var photosGranted = LinkPermissions.photosGranted
    @State private var contactsGranted = LinkPermissions.contactsGranted
    @State private var photos: Int?
    @State private var videos: Int?
    @State private var contacts: Int?

    var body: some View {
        SettingsPage(title: "Galeria i kontakty") {
            SettingsGroup(title: "Komputer może przeglądać",
                          note: "Działa, gdy Tandem jest otwarty na iPhonie albo działa w tle. Dane nie wychodzą poza Twoje urządzenia.") {
                accessRow(icon: "photo", title: "Zdjęcia i filmy", detail: photosText, granted: photosGranted,
                          asked: LinkPermissions.photosAsked) { await LinkPermissions.requestPhotos() }
                RowDivider()
                accessRow(icon: "person.2", title: "Kontakty", detail: contacts.map { $0.formatted() }, granted: contactsGranted,
                          asked: LinkPermissions.contactsAsked) { await LinkPermissions.requestContacts() }
            }
            SettingsGroup(title: "Co da się zrobić na PC") {
                LookRow(icon: "photo.on.rectangle.angled", title: "Oglądać całą galerię i albumy")
                RowDivider()
                LookRow(icon: "arrow.down.to.line", title: "Pobierać i przeciągać na pulpit")
                RowDivider()
                LookRow(icon: "plus", title: "Dodawać zdjęcia do iPhone'a")
                RowDivider()
                LookRow(icon: "phone", title: "Dzwonić i pisać do kontaktów", subtitle: "iPhone pyta o potwierdzenie")
            }
        }
        .task { await count() }
        .onChange(of: scenePhase) { phase in
            if phase == .active { Task { await refresh() } }
        }
    }

    private var photosText: String? {
        guard let photos, let videos else { return nil }
        return "Zdjęcia: \(photos.formatted()), filmy: \(videos.formatted())"
    }

    private func accessRow(icon: String, title: String, detail: String?, granted: Bool, asked: Bool,
                           request: @escaping () async -> Void) -> some View {
        LookRow(icon: icon, title: title, subtitle: granted ? detail : "Brak dostępu") {
            if granted {
                Image(systemName: "checkmark")
                    .font(.callout.weight(.semibold))
                    .foregroundStyle(Theme.success)
                    .accessibilityLabel("Dostęp włączony")
            } else {
                Button(asked ? "Ustawienia" : "Zezwól") {
                    if asked {
                        LinkPermissions.openSettings()
                    } else {
                        Task {
                            await request()
                            await refresh()
                        }
                    }
                }
                .buttonStyle(SmallPillStyle(primary: true))
            }
        }
    }

    private func refresh() async {
        photosGranted = LinkPermissions.photosGranted
        contactsGranted = LinkPermissions.contactsGranted
        await count()
    }

    private func count() async {
        let counts = await Task.detached(priority: .utility) { () -> (Int?, Int?, Int?) in
            var p: Int?, v: Int?, c: Int?
            if LinkPermissions.photosGranted {
                p = PHAsset.fetchAssets(with: .image, options: nil).count
                v = PHAsset.fetchAssets(with: .video, options: nil).count
            }
            if LinkPermissions.contactsGranted {
                var n = 0
                let request = CNContactFetchRequest(keysToFetch: [CNContactIdentifierKey as CNKeyDescriptor])
                try? CNContactStore().enumerateContacts(with: request) { _, _ in n += 1 }
                c = n
            }
            return (p, v, c)
        }.value
        photos = counts.0
        videos = counts.1
        contacts = counts.2
    }
}

// MARK: - Ekran iPhone'a na PC (klonowanie przez AirPlay)

/// Stan odbiornika na PC + instrukcja. iOS nie pozwala włączyć klonowania z aplikacji – robi się to w Centrum sterowania.
struct MirrorPage: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var computer = ComputerStore.shared

    private var screen: PCInfo.Screen? { computer.info?.screen }

    var body: some View {
        SettingsPage(title: "Ekran iPhone'a") {
            SettingsGroup {
                LookRow(icon: "desktopcomputer", title: title, subtitle: subtitle, lines: 2) {
                    if screen?.enabled == true, screen?.ready == true {
                        Image(systemName: "checkmark")
                            .font(.callout.weight(.semibold))
                            .foregroundStyle(Theme.success)
                            .accessibilityHidden(true)
                    }
                }
            }
            if screen?.enabled ?? true {
                SettingsGroup(title: "Jak włączyć",
                              note: "Obraz i dźwięk trafią do okna „Ekran iPhone'a” na PC. W Discordzie: Udostępnij ekran → Aplikacje → „Ekran iPhone'a”.") {
                    PairStep(number: 1, text: "Otwórz **Centrum sterowania** (przesuń z prawego górnego rogu w dół)")
                    RowDivider()
                    PairStep(number: 2, text: "Stuknij **Klonowanie ekranu** \(Image(systemName: "rectangle.on.rectangle"))")
                    RowDivider()
                    PairStep(number: 3, text: "Wybierz **\(screen?.name ?? "nazwa komputera (Tandem)")**")
                }
            }
        }
        .task { await computer.refresh(store.pairing) }
    }

    private var title: String {
        guard let screen else { return "Klonowanie ekranu" }
        if !screen.enabled { return "Wyłączone na PC" }
        if screen.streaming { return "Klonowanie trwa" }
        return screen.ready ? "Komputer czeka na obraz" : "Odbiornik nie działa"
    }

    private var subtitle: String {
        guard let screen else { return "Pokaż ekran iPhone'a na komputerze" }
        if !screen.enabled { return "Włącz w Tandem na PC, zakładka Ekran" }
        if screen.streaming { return screen.audio ? "Obraz i dźwięk są na PC" : "Obraz jest na PC, bez dźwięku" }
        return screen.name
    }
}

// MARK: - Skróty

struct ShortcutsPage: View {
    @Environment(\.openURL) private var openURL

    var body: some View {
        SettingsPage(title: "Skróty") {
            SettingsGroup(note: "Przy każdym jest filmik krok po kroku.") {
                NavigationLink { BackTapGuideView() } label: {
                    LookRow(icon: "hand.tap", title: "Stuknięcie w tył", subtitle: "Dwa stuknięcia wysyłają schowek na PC") { RowArrow() }
                }
                .buttonStyle(.plain)
                RowDivider()
                NavigationLink { ShareGuideView() } label: {
                    LookRow(icon: "square.and.arrow.up", title: "Menu Udostępnij", subtitle: "Pliki na PC ze Zdjęć, Safari i Plików") { RowArrow() }
                }
                .buttonStyle(.plain)
            }
            Button("Otwórz aplikację Skróty") {
                if let url = URL(string: "shortcuts://") { openURL(url) }
            }
            .buttonStyle(WideStyle())
        }
    }
}

// MARK: - O programie

/// Wersje na iPhonie i na PC, z informacją, co zrobić, gdy jest nowsza.
struct AboutPage: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var updates = UpdateChecker.shared
    @ObservedObject private var computer = ComputerStore.shared
    @State private var result: CheckResult?
    @State private var busy = false

    private enum CheckResult: Equatable {
        case upToDate, found, failed

        var text: String {
            switch self {
            case .upToDate: return "Masz najnowszą wersję"
            case .found: return "Jest nowa wersja"
            case .failed: return "Nie udało się sprawdzić. Brak internetu?"
            }
        }
    }

    /// Nowsza wersja dla PC niż ta, która na nim teraz działa.
    private var pcUpdate: String? {
        guard let info = computer.info else { return nil }
        if let latest = updates.pcUpdate(installed: info.version) { return latest.version }
        guard let known = info.updateAvailable,
              UpdateChecker.compare(known, info.version) == .orderedDescending else { return nil }
        return known
    }

    var body: some View {
        SettingsPage(title: "O programie") {
            VStack(spacing: 6) {
                TandemMark(size: 84)
                Text("Tandem")
                    .font(.title2.weight(.bold))
                    .foregroundStyle(Theme.ink)
                    .padding(.top, 6)
                if let result, !busy {
                    Text(result.text)
                        .font(.subheadline)
                        .foregroundStyle(result == .failed ? Theme.danger : Theme.inkMuted)
                }
            }
            .frame(maxWidth: .infinity)
            .padding(.top, 8)

            SettingsGroup {
                ValueRow(title: "Na iPhonie", value: "\(UpdateChecker.currentVersion) (\(UpdateChecker.currentBuild))")
                RowDivider(inset: 16)
                ValueRow(title: "Na komputerze", value: computer.info?.version ?? "–")
            }

            if let phone = updates.phoneUpdate {
                SettingsGroup(note: "Pobierz Tandem.ipa na komputer i zainstaluj przez Sideloadly. Ustawienia i parowanie zostają.") {
                    Link(destination: UpdateChecker.ipaURL) {
                        LookRow(icon: "arrow.down.app", title: "Jest Tandem \(phone.version) na iPhone'a", subtitle: "Link do Tandem.ipa", lines: 2) { RowArrow() }
                    }
                }
            }
            if let pc = pcUpdate {
                SettingsGroup {
                    LookRow(icon: "desktopcomputer", title: "Jest Tandem \(pc) na PC",
                            subtitle: "Na komputerze: Ustawienia → O programie → Aktualizuj", lines: 2)
                }
            }

            Button { check() } label: {
                if busy { ProgressView() } else { Text("Sprawdź aktualizacje") }
            }
            .buttonStyle(WideStyle())
            .disabled(busy)

            CreditLine()
        }
        .task {
            await computer.refresh(store.pairing)
            await updates.check()
        }
    }

    private func check() {
        Task {
            busy = true
            defer { busy = false }
            // Najpierw komputer: mógł się właśnie zaktualizować, a my pamiętamy starą wersję.
            await computer.refresh(store.pairing)
            await updates.check(force: true)
            result = updates.failed ? .failed
                : (updates.phoneUpdate == nil && pcUpdate == nil ? .upToDate : .found)
            UINotificationFeedbackGenerator().notificationOccurred(result == .failed ? .error : .success)
        }
    }
}
