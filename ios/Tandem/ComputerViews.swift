import Contacts
import Photos
import SwiftUI
import UIKit

// MARK: - Stan komputera (GET /api/pc/info)

/// Informacje o PC dla arkusza „Komputer”, Ustawień i sekcji „Ekran”. Odświeżane przy otwarciu widoków.
@MainActor
final class ComputerStore: ObservableObject {
    static let shared = ComputerStore()

    @Published private(set) var info: PCInfo?
    @Published private(set) var loading = false
    /// Stara wersja Tandem na PC (brak /api/pc/info).
    @Published private(set) var unsupported = false
    @Published var message: String?

    func refresh(_ pairing: Pairing?) async {
        guard let pairing, !loading else { return }
        loading = true
        defer { loading = false }
        do {
            info = try await PCClient.info(pairing)
            unsupported = info == nil
        } catch {
            info = nil
        }
    }

    func lock(_ pairing: Pairing?) async {
        guard let pairing else { return }
        do {
            try await PCClient.lockPC(pairing)
            UINotificationFeedbackGenerator().notificationOccurred(.success)
            message = "Komputer zablokowany"
        } catch PCClientError.badResponse(404) {
            message = "Zaktualizuj Tandem na PC, żeby blokować go z iPhone'a."
        } catch {
            UINotificationFeedbackGenerator().notificationOccurred(.error)
            message = error.localizedDescription
        }
    }
}

// MARK: - Arkusz „Komputer” (stuknięcie w kapsułkę z nazwą PC)

struct ComputerSheet: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var computer = ComputerStore.shared
    @Environment(\.dismiss) private var dismiss
    @State private var confirmLock = false

    var body: some View {
        NavigationStack {
            List {
                Section {
                    HStack(spacing: 14) {
                        IconTile(systemName: "desktopcomputer", size: 52)
                        VStack(alignment: .leading, spacing: 4) {
                            Text(computer.info?.name ?? store.pairing?.pcName ?? "Komputer")
                                .font(.title3.weight(.semibold))
                                .lineLimit(1)
                            StatusLine(status: store.status)
                        }
                    }
                    .padding(.vertical, 6)
                }

                Section {
                    Button {
                        Task {
                            await store.connect()
                            await computer.refresh(store.pairing)
                        }
                    } label: {
                        Label("Połącz ponownie", systemImage: "arrow.clockwise")
                    }
                    Button {
                        confirmLock = true
                    } label: {
                        Label("Zablokuj komputer", systemImage: "lock.fill")
                    }
                }

                Section("Szczegóły") {
                    if let pairing = store.pairing {
                        HStack {
                            Label("Adres", systemImage: "wifi")
                            Spacer()
                            HiddenText(text: "\(pairing.lastGoodIP ?? pairing.ips.first ?? "?"):\(pairing.port)")
                        }
                    }
                    if let info = computer.info {
                        InfoRow(icon: "app.badge", title: "Tandem na PC", value: info.version)
                        if let user = info.user { InfoRow(icon: "person", title: "Użytkownik", value: user) }
                        InfoRow(icon: "clock", title: "Komputer działa", value: DurationText.uptime(info.uptimeSeconds))
                        if let os = info.os { InfoRow(icon: "pc", title: "System", value: os.replacingOccurrences(of: "Microsoft ", with: "")) }
                    } else if computer.loading {
                        HStack { ProgressView(); Text("Pytam komputer…").foregroundStyle(.secondary) }
                    } else if computer.unsupported {
                        Text("Zaktualizuj Tandem na PC, żeby zobaczyć więcej.").foregroundStyle(.secondary)
                    } else {
                        Text("Komputer nie odpowiada.").foregroundStyle(.secondary)
                    }
                }

                Section("Ekran iPhone'a na PC") {
                    ScreenMirrorRow(screen: computer.info?.screen)
                }
            }
            .listStyle(.insetGrouped)
            .navigationTitle("Komputer")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) { Button("Gotowe") { dismiss() } }
            }
            .task { await computer.refresh(store.pairing) }
            .confirmationDialog("Zablokować komputer?", isPresented: $confirmLock, titleVisibility: .visible) {
                Button("Zablokuj", role: .destructive) { Task { await computer.lock(store.pairing) } }
            } message: {
                Text("Jak Win+L – odblokujesz hasłem albo PIN-em na komputerze.")
            }
            .alert(computer.message ?? "", isPresented: Binding(get: { computer.message != nil }, set: { if !$0 { computer.message = nil } })) {
                Button("OK", role: .cancel) {}
            }
        }
        .presentationDetents([.medium, .large])
    }
}

struct InfoRow: View {
    let icon: String
    let title: String
    let value: String

    var body: some View {
        HStack {
            Label(title, systemImage: icon)
            Spacer(minLength: 12)
            Text(value)
                .foregroundStyle(.secondary)
                .lineLimit(1)
                .minimumScaleFactor(0.8)
        }
    }
}

// MARK: - Ekran (klonowanie ekranu na PC przez AirPlay)

/// Stan odbiornika na PC + instrukcja. iOS nie pozwala włączyć klonowania z aplikacji – robi się to w Centrum sterowania.
struct ScreenMirrorRow: View {
    let screen: PCInfo.Screen?

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 12) {
                IconTile(systemName: "rectangle.on.rectangle", size: 40)
                VStack(alignment: .leading, spacing: 2) {
                    Text(title).font(.subheadline.weight(.semibold))
                    Text(subtitle).font(.caption).foregroundStyle(.secondary)
                }
            }
            if screen?.enabled ?? true {
                VStack(alignment: .leading, spacing: 6) {
                    GuideLine(number: 1, text: "Otwórz **Centrum sterowania** (przesuń z prawego górnego rogu w dół).")
                    GuideLine(number: 2, text: "Stuknij **Klonowanie ekranu** \(Image(systemName: "rectangle.on.rectangle")).")
                    GuideLine(number: 3, text: "Wybierz **\(screen?.name ?? "nazwa komputera (Tandem)")**.")
                }
                .font(.footnote)
            }
        }
        .padding(.vertical, 4)
    }

    private var title: String {
        guard let screen else { return "Klonowanie ekranu" }
        if !screen.enabled { return "Wyłączone na PC" }
        if screen.streaming { return "Klonowanie trwa" }
        return screen.ready ? "Gotowe na PC" : "Odbiornik nie działa"
    }

    private var subtitle: String {
        guard let screen else { return "Pokaż ekran iPhone'a na komputerze – np. do streamu na Discordzie." }
        if !screen.enabled { return "Włącz w Tandem na PC: menu Ekran." }
        if screen.streaming { return "Na PC: okno „Ekran iPhone'a”" + (screen.audio ? " z dźwiękiem." : ", bez dźwięku.") }
        return "Ekran (i dźwięk) iPhone'a w oknie na PC – udostępnisz je w Discordzie."
    }
}

private struct GuideLine: View {
    let number: Int
    let text: LocalizedStringKey

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text("\(number)")
                .font(.caption2.weight(.bold))
                .foregroundStyle(.white)
                .frame(width: 18, height: 18)
                .background(Theme.accent, in: Circle())
            Text(text).fixedSize(horizontal: false, vertical: true)
        }
    }
}

// MARK: - Własny szklany pasek zakładek

/// Pasek widoczny/ukryty (Kamera chowa go przy wygaszeniu ekranu).
@MainActor
final class TabBarVisibility: ObservableObject {
    static let shared = TabBarVisibility()
    @Published var hidden = false
}

/// Szklana kapsułka z zakładkami: nazwa tylko przy aktywnej (płynnie się rozsuwa), zębatka osobno po prawej.
/// Jak systemowy pasek w iOS 26: przytrzymaj i przesuwaj palcem – szklana „soczewka” jedzie za palcem,
/// lekko powiększona, zakładka pod nią się podświetla (z wibracją), a po puszczeniu soczewka wskakuje na nią.
struct GlassTabBar: View {
    /// Ile miejsca pasek zajmuje nad dolną krawędzią (kapsuła 54 + odstęp 6) – Kamera odsuwa o tyle swoje przyciski.
    static let height: CGFloat = 60

    @Binding var tab: AppTab
    @Namespace private var selection
    /// Ramki zakładek w układzie paska (do sprawdzania, co jest pod palcem).
    @State private var frames: [AppTab: CGRect] = [:]
    /// Palec na pasku (x w układzie paska), gdy soczewka jest wyciągnięta.
    @State private var lensX: CGFloat?
    @State private var hovered: AppTab?
    @State private var pressStart: Date?
    @State private var pressX: CGFloat = 0

    private let items: [(AppTab, String, String)] = [
        (.activity, "Aktywność", "bolt.horizontal.circle"),
        (.clipboard, "Schowek", "doc.on.clipboard"),
        (.files, "Pliki", "folder"),
        (.camera, "Kamera", "video"),
    ]

    private let space = "glassTabBar"

    var body: some View {
        HStack(spacing: 10) {
            HStack(spacing: 2) {
                ForEach(items, id: \.0) { item in
                    label(item.0, title: item.1, icon: item.2)
                }
            }
            .padding(5)
            // Soczewka POD ikonami i napisami (jak w systemie) – napis zostaje ostry, szkło nie rozmywa go.
            .background(alignment: .topLeading) { lens }
            .coordinateSpace(name: space)
            .onPreferenceChange(TabFramesKey.self) { frames = $0 }
            .contentShape(Capsule())
            .gesture(drag)
            .glass(in: Capsule())
            // Przytrzymany pasek lekko rośnie (jak systemowy w iOS 26).
            .scaleEffect(lensX != nil ? 1.06 : 1)

            Button {
                select(.settings)
            } label: {
                Image(systemName: tab == .settings ? "gearshape.fill" : "gearshape")
                    .font(.system(size: 19, weight: .semibold))
                    .foregroundStyle(tab == .settings ? Theme.accentText : Color.primary)
                    .frame(width: 54, height: 54)
                    .contentShape(Circle())
            }
            .buttonStyle(.plain)
            .glass(in: Circle())
            .accessibilityLabel("Ustawienia")
        }
        .padding(.horizontal, 16)
        .padding(.bottom, 6)
        .animation(.spring(response: 0.38, dampingFraction: 0.82), value: tab)
    }

    /// Zakładka (bez Button – stuknięcia i przesuwanie obsługuje jeden gest na całej kapsule).
    private func label(_ value: AppTab, title: String, icon: String) -> some View {
        let active = tab == value
        let lit = lensX != nil ? hovered == value : active
        return HStack(spacing: 6) {
            Image(systemName: active || lit ? icon + ".fill" : icon)
                .font(.system(size: 17, weight: .semibold))
            if active {
                Text(title)
                    .font(.subheadline.weight(.semibold))
                    .lineLimit(1)
                    .fixedSize()
                    .transition(.opacity.combined(with: .scale(scale: 0.8, anchor: .leading)))
            }
        }
        .foregroundStyle(lit ? Theme.accentText : Color.primary.opacity(0.75))
        .scaleEffect(lensX != nil && hovered == value ? 1.08 : 1)
        .padding(.horizontal, active ? 14 : 12)
        .frame(height: 44)
        .background {
            // Zaznaczenie stoi przy aktywnej zakładce; w trakcie przesuwania „jest” soczewką pod palcem.
            if active && lensX == nil {
                Capsule()
                    .fill(Theme.accentSoft)
                    .matchedGeometryEffect(id: "selection", in: selection)
            }
        }
        .background(GeometryReader { proxy in
            Color.clear.preference(key: TabFramesKey.self, value: [value: proxy.frame(in: .named(space))])
        })
        .contentShape(Capsule())
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(title)
        .accessibilityAddTraits(active ? [.isButton, .isSelected] : .isButton)
        .accessibilityAction { select(value) }
    }

    /// Szklana soczewka pod palcem: płynnie za palcem, trochę większa niż zakładka.
    @ViewBuilder
    private var lens: some View {
        if let x = lensX, !frames.isEmpty {
            // Kropla większa od zakładki i wyższa od samego paska – wystaje nad i pod kapsułę.
            let width = max(84, (hovered.flatMap { frames[$0]?.width } ?? 60) + 26)
            let height: CGFloat = 64
            let bounds = itemsBounds
            let center = min(max(x, bounds.minX + width / 2 - 10), bounds.maxX - width / 2 + 10)
            // Ten sam kolor co zaznaczenie zakładki (accentSoft) – przejście kropla ↔ zaznaczenie bez zmiany odcienia;
            // szkło tylko lekko prześwituje na brzegach.
            Capsule()
                .fill(Theme.accentSoft.opacity(0.88))
                .liveGlass(in: Capsule(), tint: Theme.accentSoft)
                .overlay(Capsule().strokeBorder(
                    LinearGradient(colors: [.white.opacity(0.55), .white.opacity(0.08)], startPoint: .top, endPoint: .bottom),
                    lineWidth: 1))
                .shadow(color: .black.opacity(0.25), radius: 12, y: 4)
                .matchedGeometryEffect(id: "selection", in: selection)
                .frame(width: width, height: height)
                .offset(x: center - width / 2, y: bounds.midY - height / 2)
                .allowsHitTesting(false)
                .transition(.scale(scale: 0.7).combined(with: .opacity))
        }
    }

    private var itemsBounds: CGRect {
        frames.values.reduce(CGRect.null) { $0.union($1) }
    }

    private var drag: some Gesture {
        DragGesture(minimumDistance: 0, coordinateSpace: .named(space))
            .onChanged { value in
                pressX = value.location.x
                if pressStart == nil {
                    pressStart = Date()
                    // Samo przytrzymanie (bez ruchu) też wyciąga kroplę.
                    Task { @MainActor in
                        try? await Task.sleep(nanoseconds: 250_000_000)
                        if pressStart != nil, lensX == nil { showLens(at: pressX) }
                    }
                }
                let moved = abs(value.translation.width) > 6 || abs(value.translation.height) > 6
                guard lensX != nil || moved else { return }
                let under = tabUnder(value.location.x)
                if lensX == nil {
                    showLens(at: value.location.x)
                    return
                }
                withAnimation(.interactiveSpring(response: 0.22, dampingFraction: 0.86)) {
                    lensX = value.location.x
                }
                if under != hovered {
                    withAnimation(.spring(response: 0.25, dampingFraction: 0.8)) { hovered = under }
                    UISelectionFeedbackGenerator().selectionChanged()
                }
            }
            .onEnded { value in
                let wasLens = lensX != nil
                let target = wasLens ? hovered : tabUnder(value.location.x)
                let changed = target != nil && target != tab
                pressStart = nil
                withAnimation(.spring(response: 0.38, dampingFraction: 0.8)) {
                    lensX = nil
                    hovered = nil
                    if changed, let target { tab = target }
                }
                if changed && !wasLens { UISelectionFeedbackGenerator().selectionChanged() } // przy soczewce wibrowało już po drodze
            }
    }

    /// Kropla wyskakuje z aktualnego zaznaczenia, pasek rośnie.
    private func showLens(at x: CGFloat) {
        withAnimation(.spring(response: 0.32, dampingFraction: 0.68)) {
            lensX = x
            hovered = tabUnder(x)
        }
        UIImpactFeedbackGenerator(style: .light).impactOccurred()
    }

    /// Zakładka najbliższa palcowi (poziomo).
    private func tabUnder(_ x: CGFloat) -> AppTab? {
        frames.min { abs($0.value.midX - x) < abs($1.value.midX - x) }?.key
    }

    private func select(_ value: AppTab) {
        guard value != tab else { return }
        UISelectionFeedbackGenerator().selectionChanged()
        tab = value
    }
}

private struct TabFramesKey: PreferenceKey {
    static let defaultValue: [AppTab: CGRect] = [:]
    static func reduce(value: inout [AppTab: CGRect], nextValue: () -> [AppTab: CGRect]) {
        value.merge(nextValue()) { $1 }
    }
}

// MARK: - „Zablokuj PC” w Aktywności

struct LockPCButton: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var computer = ComputerStore.shared
    @State private var confirm = false

    var body: some View {
        Button {
            confirm = true
        } label: {
            Label("Zablokuj PC", systemImage: "lock.fill")
                .font(.subheadline.weight(.semibold))
                .frame(maxWidth: .infinity)
                .padding(.vertical, 12)
                .foregroundStyle(Theme.accentText)
                .background(Theme.accentSoft, in: RoundedRectangle(cornerRadius: Theme.radius, style: .continuous))
        }
        .buttonStyle(.plain)
        .confirmationDialog("Zablokować komputer?", isPresented: $confirm, titleVisibility: .visible) {
            Button("Zablokuj", role: .destructive) { Task { await computer.lock(store.pairing) } }
        } message: {
            Text("Jak Win+L – odblokujesz hasłem albo PIN-em na komputerze.")
        }
        .alert(computer.message ?? "", isPresented: Binding(get: { computer.message != nil }, set: { if !$0 { computer.message = nil } })) {
            Button("OK", role: .cancel) {}
        }
    }
}

// MARK: - Co widzi PC (Ustawienia → Galeria i kontakty na PC)

struct PCAccessInfo: View {
    @State private var photos: Int?
    @State private var videos: Int?
    @State private var contacts: Int?

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 10) {
                stat(photos, "zdjęć", "photo")
                stat(videos, "filmów", "video")
                stat(contacts, "kontaktów", "person.2")
            }
            VStack(alignment: .leading, spacing: 6) {
                capability("eye", "Podgląd całej galerii i albumów, zdjęcia w pełnej rozdzielczości")
                capability("arrow.down.circle", "Pobieranie oryginałów (Live Photo jako Motion Photo) i przeciąganie na pulpit")
                capability("plus.square.on.square", "Dodawanie zdjęć z komputera do aplikacji Zdjęcia")
                capability("phone", "Dzwonienie i SMS z kontaktów – iPhone pyta o potwierdzenie")
            }
            .font(.footnote)
            .foregroundStyle(.secondary)
            Text("Działa tylko, gdy Tandem jest otwarty na iPhonie. Dane nie wychodzą poza Twoją sieć Wi-Fi.")
                .font(.caption)
                .foregroundStyle(Theme.inkMuted)
        }
        .padding(.vertical, 6)
        .task { await count() }
    }

    private func stat(_ value: Int?, _ label: String, _ icon: String) -> some View {
        VStack(spacing: 4) {
            Image(systemName: icon).foregroundStyle(Theme.accentText)
            Text(value.map { $0.formatted() } ?? "–").font(.headline.monospacedDigit())
            Text(label).font(.caption2).foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 10)
        .background(Theme.control, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
    }

    private func capability(_ icon: String, _ text: String) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Image(systemName: icon).frame(width: 18).foregroundStyle(Theme.accentText)
            Text(text)
        }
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

// MARK: - Animowane makiety kroków w Skrótach

/// Mała animowana makieta iPhone'a pokazująca, co się dzieje: stuknięcie w tył → schowek leci na PC,
/// albo Udostępnij → „Wyślij plik na PC”. Rysowana w SwiftUI, bez filmów.
struct ShortcutAnimation: View {
    enum Kind { case backTap, share }
    let kind: Kind
    @State private var phase = 0

    var body: some View {
        HStack(spacing: 18) {
            phone
            Image(systemName: "arrow.right")
                .font(.title3.weight(.bold))
                .foregroundStyle(Theme.accentText)
                .opacity(phase >= 2 ? 1 : 0.25)
                .offset(x: phase >= 2 ? 4 : -4)
            ZStack {
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .fill(Theme.control)
                    .frame(width: 92, height: 64)
                Image(systemName: "desktopcomputer")
                    .font(.system(size: 34))
                    .foregroundStyle(phase >= 3 ? Theme.accentText : Theme.inkMuted)
                if phase >= 3 {
                    Image(systemName: "checkmark.circle.fill")
                        .font(.title3)
                        .foregroundStyle(Theme.success)
                        .offset(x: 34, y: -24)
                        .transition(.scale.combined(with: .opacity))
                }
            }
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 14)
        .animation(.spring(response: 0.45, dampingFraction: 0.75), value: phase)
        .task {
            while !Task.isCancelled {
                for step in 0...4 {
                    phase = step
                    try? await Task.sleep(nanoseconds: step == 4 ? 1_200_000_000 : 900_000_000)
                }
            }
        }
        .accessibilityLabel(kind == .backTap ? "Animacja: dwa stuknięcia w tył iPhone'a wysyłają schowek na komputer"
                                             : "Animacja: Udostępnij, potem Wyślij plik na PC")
    }

    private var phone: some View {
        ZStack {
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .strokeBorder(Theme.inkMuted.opacity(0.6), lineWidth: 2)
                .frame(width: 66, height: 118)
            switch kind {
            case .backTap:
                // Dwa „stuknięcia” rozchodzące się od tyłu telefonu.
                ForEach(0..<2) { i in
                    Circle()
                        .strokeBorder(Theme.accent, lineWidth: 2)
                        .frame(width: phase == 1 ? 70 : 18, height: phase == 1 ? 70 : 18)
                        .opacity(phase == 1 ? 0 : (phase == 0 ? 0.9 : 0))
                        .animation(.easeOut(duration: 0.6).delay(Double(i) * 0.25), value: phase)
                }
                Image(systemName: "hand.tap.fill")
                    .font(.title2)
                    .foregroundStyle(Theme.accentText)
                    .scaleEffect(phase == 0 || phase == 1 ? 1.1 : 0.9)
                    .offset(y: 30)
                Image(systemName: "doc.on.clipboard.fill")
                    .font(.title3)
                    .foregroundStyle(Theme.accent)
                    .offset(x: phase >= 2 ? 60 : 0, y: phase >= 2 ? -10 : -24)
                    .opacity(phase >= 3 ? 0 : 1)
            case .share:
                VStack(spacing: 4) {
                    Image(systemName: "square.and.arrow.up")
                        .font(.title3)
                        .foregroundStyle(phase == 0 ? Theme.accent : Theme.inkMuted)
                        .scaleEffect(phase == 0 ? 1.2 : 1)
                    RoundedRectangle(cornerRadius: 5, style: .continuous)
                        .fill(phase >= 1 ? Theme.accentSoft : Theme.control)
                        .overlay(
                            Text("Wyślij plik na PC")
                                .font(.system(size: 7, weight: .semibold))
                                .foregroundStyle(Theme.accentText)
                                .opacity(phase >= 1 ? 1 : 0)
                        )
                        .frame(width: 54, height: 18)
                        .scaleEffect(phase == 1 ? 1.08 : 1)
                }
                Image(systemName: "photo.fill")
                    .font(.title3)
                    .foregroundStyle(Theme.accent)
                    .offset(x: phase >= 2 ? 60 : 0, y: phase >= 2 ? -10 : 36)
                    .opacity(phase >= 3 ? 0 : 1)
            }
        }
        .frame(width: 70, height: 120)
    }
}

// MARK: - Stopka Ustawień

struct SettingsFooter: View {
    let version: String

    var body: some View {
        HStack {
            Text("Tandem \(version)")
            Spacer()
            Text("Written by Claude for Czarek")
                .italic()
        }
        .font(.caption)
        .foregroundStyle(Theme.inkMuted)
    }
}
