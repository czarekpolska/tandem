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
    /// Komputer pyta o zgodę, zanim przyjmie pliki (nil = nie wiadomo albo starszy Tandem na PC).
    @Published private(set) var askBeforeReceive: Bool?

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
        askBeforeReceive = info?.askBeforeReceive
    }

    /// Zmienia ustawienie na komputerze; bez odpowiedzi przełącznik wraca na miejsce.
    func setAskBeforeReceive(_ on: Bool, _ store: PairingStore) async {
        guard let pairing = store.pairing else { return }
        let before = askBeforeReceive
        askBeforeReceive = on
        do {
            try await PCClient.setAskBeforeReceive(pairing, on)
        } catch {
            askBeforeReceive = before
            store.showError(error)
        }
    }

    /// Blokuje komputer; zwraca komunikat do pokazania.
    func lock(_ pairing: Pairing?) async -> String? {
        guard let pairing else { return nil }
        do {
            try await PCClient.lockPC(pairing)
            UINotificationFeedbackGenerator().notificationOccurred(.success)
            return "Komputer zablokowany"
        } catch PCClientError.badResponse(404) {
            return "Zaktualizuj Tandem na PC, żeby blokować go z iPhone'a."
        } catch {
            UINotificationFeedbackGenerator().notificationOccurred(.error)
            return error.localizedDescription
        }
    }
}

// MARK: - Arkusz „Komputer” (stuknięcie w monitor albo nazwę PC)

struct ComputerSheet: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var computer = ComputerStore.shared
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                HStack(spacing: 12) {
                    VStack(alignment: .leading, spacing: 4) {
                        Text(computer.info?.name ?? store.pairing?.pcName ?? "Komputer")
                            .font(.title2.weight(.bold))
                            .foregroundStyle(Theme.ink)
                            .lineLimit(1)
                        ConnectionLine(status: store.status)
                    }
                    .padding(.leading, 4)
                    Spacer(minLength: 8)
                    Button { dismiss() } label: { RoundIcon(systemName: "xmark", size: 44) }
                        .buttonStyle(PressStyle())
                        .accessibilityLabel("Zamknij")
                }

                if case .failed(let message) = store.status {
                    Text(message)
                        .font(.footnote)
                        .foregroundStyle(Theme.danger)
                        .padding(.horizontal, 4)
                        .fixedSize(horizontal: false, vertical: true)
                }

                HStack(spacing: 10) {
                    Button {
                        dismiss()
                        // iOS nie otworzy pełnego ekranu, dopóki zamyka się arkusz.
                        Task { @MainActor in
                            try? await Task.sleep(nanoseconds: 450_000_000)
                            PCScreenPresenter.shared.open = true
                        }
                    } label: {
                        Label("Ekran PC", systemImage: "viewfinder")
                            .font(.callout.weight(.semibold))
                            .foregroundStyle(Theme.onAccent)
                            .frame(maxWidth: .infinity)
                            .frame(height: 50)
                            .background(Theme.accent, in: Capsule())
                    }
                    .buttonStyle(PressStyle())
                    .disabled(!store.isConnected)
                    LockPCButton(hinted: false) {
                        Label("Zablokuj", systemImage: "lock")
                            .font(.callout.weight(.semibold))
                            .foregroundStyle(Theme.ink)
                            .frame(maxWidth: .infinity)
                            .frame(height: 50)
                            .background(Theme.surface, in: Capsule())
                    }
                }

                details

                Button(store.status == .connecting ? "Łączę…" : "Połącz ponownie") {
                    Task {
                        await store.connect()
                        await computer.refresh(store.pairing)
                    }
                }
                .buttonStyle(WideStyle())
                .disabled(store.status == .connecting)
            }
            .padding(16)
            .padding(.top, 8)
        }
        .background(Theme.window.ignoresSafeArea())
        .task { await computer.refresh(store.pairing) }
        .presentationDetents([.medium, .large])
        .presentationDragIndicator(.visible)
    }

    private var details: some View {
        RowCard {
            if let info = computer.info {
                ValueRow(title: "Działa od", value: DurationText.uptime(info.uptimeSeconds))
                RowDivider(inset: 16)
                ValueRow(title: "Tandem na PC", value: info.version)
                if let user = info.user {
                    RowDivider(inset: 16)
                    ValueRow(title: "Użytkownik", value: user)
                }
                if let os = info.os {
                    RowDivider(inset: 16)
                    ValueRow(title: "System", value: os.replacingOccurrences(of: "Microsoft ", with: ""))
                }
            } else {
                HStack(spacing: 10) {
                    if computer.loading { ProgressView() }
                    Text(computer.loading ? "Pytam komputer…"
                         : computer.unsupported ? "Zaktualizuj Tandem na PC, żeby zobaczyć więcej." : "Komputer nie odpowiada.")
                        .font(.callout)
                        .foregroundStyle(Theme.inkMuted)
                }
                .padding(16)
            }
            if let pairing = store.pairing {
                RowDivider(inset: 16)
                AddressRow(address: pairing.displayAddress)
            }
        }
    }
}

struct AddressRow: View {
    let address: String

    var body: some View {
        HStack {
            Text("Adres").font(.callout)
            Spacer(minLength: 12)
            HiddenText(text: address)
        }
        .padding(.horizontal, 16)
        .frame(minHeight: 48)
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

    /// Zakładka, nazwa, ikona i ikona zaznaczonej.
    private let items: [(AppTab, String, String, String)] = [
        (.activity, "Aktywność", "waveform.path.ecg", "waveform.path.ecg"),
        (.clipboard, "Schowek", "doc.on.clipboard", "doc.on.clipboard.fill"),
        (.files, "Pliki", "folder", "folder.fill"),
        (.camera, "Kamera", "camera", "camera.fill"),
    ]

    private let space = "glassTabBar"

    var body: some View {
        HStack(spacing: 10) {
            HStack(spacing: 2) {
                ForEach(items, id: \.0) { item in
                    label(item.0, title: item.1, icon: item.2, litIcon: item.3)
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
    private func label(_ value: AppTab, title: String, icon: String, litIcon: String) -> some View {
        let active = tab == value
        let lit = lensX != nil ? hovered == value : active
        return HStack(spacing: 6) {
            Image(systemName: active || lit ? litIcon : icon)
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

// MARK: - Blokada komputera

/// Przycisk z własnym wyglądem: pyta o potwierdzenie i blokuje PC.
struct LockPCButton<Content: View>: View {
    @ViewBuilder
    private var button: some View {
        if hinted {
            HintButton(hint: ButtonHint(title: "Zablokuj komputer", detail: "Jak Win+L. Tandem najpierw zapyta, a odblokujesz na komputerze."),
                       action: { confirm = true }) { content }
        } else {
            Button { confirm = true } label: { content }.buttonStyle(PressStyle())
        }
    }

    /// Podpis po przytrzymaniu – dla przycisku z samą ikoną. W arkuszu jest napis, a podpis i tak byłby pod arkuszem.
    var hinted = true
    @ViewBuilder var content: Content
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var computer = ComputerStore.shared
    @State private var confirm = false
    /// Wynik pokazuje tylko ten przycisk, który go wywołał (na ekranie bywają dwa).
    @State private var message: String?

    var body: some View {
        button
            .confirmationDialog("Zablokować komputer?", isPresented: $confirm, titleVisibility: .visible) {
                Button("Zablokuj", role: .destructive) {
                    Task { message = await computer.lock(store.pairing) }
                }
            } message: {
                Text("Jak Win+L – odblokujesz hasłem albo PIN-em na komputerze.")
            }
            .alert(message ?? "", isPresented: Binding(get: { message != nil }, set: { if !$0 { message = nil } })) {
                Button("OK", role: .cancel) {}
            }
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
