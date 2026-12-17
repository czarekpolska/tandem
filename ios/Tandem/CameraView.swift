import AVFoundation
import SwiftUI
import UIKit

/// Stan ekranu kamery (wątek główny).
@MainActor
final class CameraModel: ObservableObject {
    @Published var state: CameraStreamer.State = .connecting
    @Published var stats = CameraStreamer.Stats()
    @Published var dimmed = false
    @Published var settings = CameraSettings.load()
    @Published var info: CameraStreamer.DeviceInfo?
    /// Obrót elementów interfejsu jak w Aparacie (ekran zostaje w pionie): 0, 90 albo -90 stopni.
    @Published var uiAngle: Double = 0
    /// Otwarty suwak albo panel formatu – wtedy ekran nie gaśnie sam.
    @Published var panel: CameraPanel? { didSet { touched() } }
    /// Widoczny podpis przycisku (id) – też wstrzymuje wygaszanie.
    @Published var hintID: String?
    private var hintTask: Task<Void, Never>?
    let lenses = CameraLens.available

    let streamer: CameraStreamer
    private var lastTouch = Date()
    private var savedBrightness: CGFloat?
    private var dimTask: Task<Void, Never>?
    private var orientationObserver: NSObjectProtocol?

    init(pairing: Pairing) {
        streamer = CameraStreamer(pairing: pairing)
        streamer.onState = { [weak self] state in self?.state = state }
        streamer.onStats = { [weak self] stats in self?.stats = stats }
        streamer.onDeviceInfo = { [weak self] info in self?.info = info }
        streamer.onSettingsChanged = { [weak self] settings in self?.settings = settings }
    }

    /// Zmiana ustawienia z interfejsu: od razu w widoku, a aparat dostaje ją w tle.
    func change(_ change: @escaping (inout CameraSettings) -> Void) {
        touched()
        change(&settings)
        streamer.update(change)
    }

    func selectLens(_ lens: CameraLens) {
        guard lens != settings.lens else { return }
        UIImpactFeedbackGenerator(style: .light).impactOccurred()
        change { $0.lens = lens; $0.zoom = 1 }
    }

    func setZoom(_ zoom: Double) {
        let maxZoom = info?.maxZoom ?? 5
        let clamped = min(max(zoom, 1), maxZoom)
        guard abs(clamped - settings.zoom) > 0.01 else { return }
        change { $0.zoom = clamped }
    }

    func focus(at point: CGPoint) {
        touched()
        UIImpactFeedbackGenerator(style: .soft).impactOccurred()
        settings.locked = false
        streamer.focus(at: point)
    }

    func appear() {
        UIApplication.shared.isIdleTimerDisabled = true // ekran nie gaśnie (iOS wyłączyłby aparat)
        UIDevice.current.beginGeneratingDeviceOrientationNotifications()
        orientationObserver = NotificationCenter.default.addObserver(
            forName: UIDevice.orientationDidChangeNotification, object: nil, queue: .main
        ) { [weak self] _ in
            Task { @MainActor in self?.orientationChanged() }
        }
        orientationChanged()
        streamer.start()
        touched()
        dimTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 1_000_000_000)
                self?.dimIfIdle()
            }
        }
    }

    func disappear() {
        dimTask?.cancel()
        dimTask = nil
        streamer.stop()
        undim()
        if let orientationObserver { NotificationCenter.default.removeObserver(orientationObserver) }
        orientationObserver = nil
        UIDevice.current.endGeneratingDeviceOrientationNotifications()
        UIApplication.shared.isIdleTimerDisabled = false
    }

    /// Obrót telefonu: aparat dostaje orientację, a ikony i podpisy obracają się w miejscu.
    /// Leżąc płasko / do góry nogami – zostaje poprzedni obrót (jak w Aparacie).
    private func orientationChanged() {
        let orientation = UIDevice.current.orientation
        streamer.updateOrientation(orientation)
        let angle: Double
        switch orientation {
        case .portrait: angle = 0
        case .landscapeLeft: angle = 90   // góra telefonu w lewo → treść obracamy w prawo
        case .landscapeRight: angle = -90
        default: return
        }
        guard angle != uiAngle else { return }
        withAnimation(.spring(response: 0.45, dampingFraction: 0.82)) { uiAngle = angle }
    }

    var sideways: Bool { uiAngle != 0 }

    /// Stuknięcie: pokaż podgląd na 5 s.
    func touched() {
        lastTouch = Date()
        undim()
    }

    /// Podpis przycisku na 2,5 s (przytrzymanie). Stuknięcie w trakcie tylko odświeża stan w podpisie.
    func showHint(_ id: String) {
        touched()
        UIImpactFeedbackGenerator(style: .medium).impactOccurred()
        withAnimation(.spring(response: 0.3, dampingFraction: 0.78)) { hintID = id }
        hintTask?.cancel()
        hintTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 2_500_000_000)
            guard !Task.isCancelled, let self else { return }
            withAnimation(.easeOut(duration: 0.2)) { self.hintID = nil }
            self.touched() // 5 s liczone od zniknięcia podpisu
        }
    }

    /// Coś jest otwarte (suwak, format, podpis) – nie gasimy ekranu.
    private var holdAwake: Bool { panel != nil || hintID != nil }

    /// Po 5 s bez dotyku: czarny ekran i minimalna jasność (OLED – prawie zero prądu na ekran).
    private func dimIfIdle() {
        if holdAwake { lastTouch = Date(); return }
        guard Date().timeIntervalSince(lastTouch) > 5 else { return }
        dim()
    }

    /// Przycisk „Wygaś ekran”: od razu, bez czekania 5 s. Opóźnienie, bo to samo stuknięcie
    /// trafia też do `touched()` (gest na całym ekranie) – inaczej ekran od razu by się rozjaśnił.
    func dimNow() {
        hintTask?.cancel()
        hintID = nil
        panel = nil
        lastTouch = .distantPast
        Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 200_000_000)
            self?.dim()
        }
    }

    private func dim() {
        guard !dimmed else { return }
        if case .failed = state { return }
        dimmed = true
        savedBrightness = UIScreen.main.brightness
        UIScreen.main.brightness = 0
    }

    private func undim() {
        if let savedBrightness { UIScreen.main.brightness = savedBrightness }
        savedBrightness = nil
        dimmed = false
    }
}

struct CameraView: View {
    @StateObject private var model: CameraModel
    @Environment(\.scenePhase) private var scenePhase

    init(pairing: Pairing) {
        _model = StateObject(wrappedValue: CameraModel(pairing: pairing))
    }

    var body: some View {
        ZStack {
            Color.black.ignoresSafeArea()

            if !model.dimmed {
                CameraPreview(session: model.streamer.session,
                              zoom: model.settings.zoom,
                              onFocus: { model.focus(at: $0) },
                              onZoom: { model.setZoom($0) })
                    .ignoresSafeArea()
                    .opacity(model.state == .live ? 1 : 0)

                if model.state != .live {
                    WaitingInfo(state: model.state)
                        .frame(maxWidth: 380)
                        .rotationEffect(.degrees(model.uiAngle))
                }
                CameraOverlay(model: model)
            } else {
                DimmedView(state: model.state)
            }
        }
        .contentShape(Rectangle())
        .simultaneousGesture(TapGesture().onEnded { model.touched() })
        // Wariant B: obraz na cały ekran, bez paska nawigacji – status i format pływają na górze.
        .toolbar(.hidden, for: .navigationBar)
        // Kamera jest zakładką – po wygaszeniu znika też nasz pasek zakładek (czarny ekran OLED).
        .onChange(of: model.dimmed) { dimmed in TabBarVisibility.shared.hidden = dimmed }
        .statusBarHidden(model.dimmed)
        .environment(\.colorScheme, .dark)
        .animation(.easeInOut(duration: 0.4), value: model.dimmed)
        .onAppear { model.appear() }
        .onDisappear {
            model.disappear()
            TabBarVisibility.shared.hidden = false
        }
        .onChange(of: scenePhase) { phase in
            // W tle iOS i tak wyłącza aparat – rozłączamy się i wracamy po powrocie.
            if phase == .background { model.streamer.stop() }
            if phase == .active { model.streamer.start(); model.touched() }
        }
    }
}

/// Wszystko, co pływa nad obrazem: status i format u góry, kolumna przycisków z prawej,
/// wygaszanie, obiektywy i statystyki na dole.
/// Po obróceniu telefonu poziomo (ekran zostaje w pionie) elementy obracają się w miejscu jak w Aparacie,
/// a podpisy, suwaki i panel formatu pokazują się na środku, ułożone wzdłuż dłuższego boku.
private struct CameraOverlay: View {
    @ObservedObject var model: CameraModel
    @ObservedObject private var barVisibility = TabBarVisibility.shared

    var body: some View {
        ZStack {
            VStack(spacing: 0) {
                HStack(alignment: .top) {
                    StatusPill(state: model.state, compact: model.sideways)
                        .deviceRotated(model.uiAngle)
                    Spacer(minLength: 8)
                    FormatButton(model: model)
                        .deviceRotated(model.uiAngle)
                }
                .padding(.horizontal, 16)
                .padding(.top, 8)

                if !model.sideways, model.panel == .format {
                    FormatPanel(model: model)
                        .padding(.horizontal, 16)
                        .padding(.top, 10)
                        .transition(.move(edge: .top).combined(with: .opacity))
                }

                Spacer(minLength: 12)
                HStack {
                    Spacer()
                    VStack(spacing: 4) {
                        ForEach(items) { item in
                            HintButton(item: item, hintEdge: .leading, model: model)
                        }
                    }
                    .padding(5)
                    .glass(in: Capsule())
                }
                .padding(.trailing, 14)
                Spacer(minLength: 12)

                VStack(spacing: 10) {
                    if !model.sideways, let panel = model.panel, panel != .format {
                        SliderPanel(panel: panel, model: model)
                            .padding(.horizontal, 16)
                            .transition(.move(edge: .bottom).combined(with: .opacity))
                    }
                    HStack(spacing: 12) {
                        HintButton(item: dimItem, hintEdge: .top, model: model)
                            .glass(in: Circle())
                        LensPicker(model: model)
                    }
                    // Poziomo statystyki idą na górę (niżej) – obrócone w tym miejscu wjeżdżały na obiektywy i pasek zakładek.
                    if !model.sideways {
                        StatsLine(state: model.state, stats: model.stats)
                    }
                }
                // Nasz szklany pasek zakładek leży NAD obrazem (safeAreaInset na TabView nie dociera do zakładki),
                // więc obiektywy i statystyki odsuwamy o jego wysokość – inaczej 0,5× / 1× / przód wchodzą pod pasek.
                .padding(.bottom, 12 + (barVisibility.hidden ? 0 : GlassTabBar.height))
            }

            // Poziomo: statystyki pionowym paskiem u góry, między kapsułką statusu a formatem. Stała ramka,
            // więc niczego nie przesuwają i nie zależą od pomiaru szerokości tekstu.
            if model.sideways {
                StatsLine(state: model.state, stats: model.stats)
                    .lineLimit(1)
                    .fixedSize()
                    .rotationEffect(.degrees(model.uiAngle))
                    .frame(width: 24, height: 250)
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
                    .padding(.top, 8)
                    .allowsHitTesting(false)
                    .transition(.opacity)
            }

            // Poziomo: suwak albo format na środku ekranu, obrócone razem z telefonem.
            if model.sideways, let panel = model.panel {
                Group {
                    if panel == .format {
                        FormatPanel(model: model)
                    } else {
                        SliderPanel(panel: panel, model: model)
                    }
                }
                .frame(width: 330)
                .rotationEffect(.degrees(model.uiAngle))
                .transition(.opacity)
            }

            // Poziomo: podpis przycisku na środku (pionowo rozwija się obok przycisku).
            if model.sideways, let id = model.hintID,
               let item = (items + [dimItem]).first(where: { $0.id == id }) {
                HintLabel(item: item, alignment: .center)
                    .frame(width: 300)
                    .rotationEffect(.degrees(model.uiAngle))
                    .transition(.scale(scale: 0.8).combined(with: .opacity))
                    .allowsHitTesting(false)
            }
        }
        .animation(.spring(response: 0.35, dampingFraction: 0.85), value: model.panel)
        .animation(.spring(response: 0.3, dampingFraction: 0.8), value: model.hintID)
    }

    private var dimItem: HintItem {
        HintItem(id: "dim", icon: "moon.fill", title: "Wygaś ekran",
                 detail: "Kamera nadaje dalej, ekran gaśnie też sam po chwili",
                 active: false) { model.dimNow() }
    }

    /// Przyciski w kolumnie. Przytrzymanie rozwija podpis z nazwą i stanem.
    private var items: [HintItem] {
        let s = model.settings
        var list = [
            HintItem(id: "lock", icon: s.locked ? "lock.fill" : "lock.open.fill", title: "Blokada ostrości",
                     detail: s.locked ? "Włączona – obraz nie „pływa”" : "Wyłączona – stuknij w obraz, by ustawić ostrość",
                     active: s.locked) { model.change { $0.locked.toggle() } },
            HintItem(id: "exposure", icon: "sun.max.fill", title: "Jasność",
                     detail: String(format: "%+.1f EV", s.exposureBias).replacingOccurrences(of: ".", with: ",") + " – stuknij, by zmienić",
                     active: model.panel == .exposure || abs(s.exposureBias) > 0.05) { toggle(.exposure) },
        ]
        if model.info?.hasTorch ?? (s.lens != .front) {
            list.append(HintItem(id: "torch", icon: s.torch > 0.01 ? "flashlight.on.fill" : "flashlight.off.fill", title: "Latarka",
                                 detail: s.torch < 0.01 ? "Wyłączona – doświetli twarz w ciemnym pokoju" : "Włączona · \(Int(s.torch * 100))%",
                                 active: model.panel == .torch || s.torch > 0.01) { toggle(.torch) })
        }
        list += [
            HintItem(id: "mirror", icon: "arrow.left.and.right.righttriangle.left.righttriangle.right", title: "Odbicie lustrzane",
                     detail: s.mirrored ? "Włączone – rozmówcy widzą odbicie" : "Wyłączone",
                     active: s.mirrored) { model.change { $0.mirrored.toggle() } },
            HintItem(id: "stabilization", icon: "hand.raised.fill", title: "Stabilizacja",
                     detail: s.stabilization ? "Włączona – lekko przycina kadr" : "Wyłączona – włącz, gdy trzymasz telefon w ręce",
                     active: s.stabilization) { model.change { $0.stabilization.toggle() } },
            HintItem(id: "effects", icon: "wand.and.stars", title: "Efekty iOS",
                     detail: "Portret i Studio z Centrum sterowania", active: false) { model.streamer.showSystemEffects() },
        ]
        return list
    }

    private func toggle(_ value: CameraPanel) {
        model.panel = model.panel == value ? nil : value
    }
}

enum CameraPanel { case exposure, torch, format }

/// Przycisk z rozwijanym podpisem.
struct HintItem: Identifiable {
    let id: String
    let icon: String
    let title: String
    let detail: String
    let active: Bool
    let action: () -> Void
}

/// Okrągły przycisk: stuknięcie = działanie, przytrzymanie = podpis (nazwa i stan) rozwija się obok na 2,5 s.
/// Podczas gdy podpis jest widoczny, stuknięcie dalej działa i podpis od razu pokazuje nowy stan.
/// Ikona obraca się razem z telefonem; poziomo podpis rysuje `CameraOverlay` na środku ekranu.
private struct HintButton: View {
    let item: HintItem
    let hintEdge: Edge
    @ObservedObject var model: CameraModel

    var body: some View {
        Image(systemName: item.icon)
            .font(.system(size: 17, weight: .semibold))
            .foregroundStyle(.white)
            .rotationEffect(.degrees(model.uiAngle))
            .frame(width: 46, height: 46)
            .background(Circle().fill(item.active ? Color(hex: 0x5B54EA) : Color.clear))
            .contentShape(Circle())
            .onTapGesture {
                model.touched()
                item.action()
            }
            .onLongPressGesture(minimumDuration: 0.35, maximumDistance: 20) { model.showHint(item.id) }
            .overlay(alignment: hintEdge == .leading ? .trailing : .bottomLeading) {
                if !model.sideways, model.hintID == item.id {
                    HintLabel(item: item, alignment: hintEdge == .leading ? .trailing : .leading)
                        .fixedSize()
                        .offset(x: hintEdge == .leading ? -56 : 0, y: hintEdge == .top ? -56 : 0)
                        .transition(.asymmetric(
                            insertion: .scale(scale: 0.6, anchor: hintEdge == .leading ? .trailing : .bottomLeading).combined(with: .opacity),
                            removal: .opacity))
                        .allowsHitTesting(false)
                }
            }
            .accessibilityElement()
            .accessibilityLabel(item.title)
            .accessibilityValue(item.detail)
            .accessibilityAddTraits(.isButton)
            .accessibilityAction { item.action() }
    }
}

/// Podpis przycisku: nazwa i stan na szkle.
private struct HintLabel: View {
    let item: HintItem
    let alignment: HorizontalAlignment

    var body: some View {
        VStack(alignment: alignment, spacing: 2) {
            Text(item.title)
                .font(.subheadline.weight(.semibold))
            Text(item.detail)
                .font(.caption)
                .foregroundStyle(.white.opacity(0.78))
        }
        .multilineTextAlignment(textAlignment)
        .foregroundStyle(.white)
        .padding(.horizontal, 14)
        .padding(.vertical, 8)
        .frame(maxWidth: 250, alignment: frameAlignment)
        .glass(in: RoundedRectangle(cornerRadius: 18, style: .continuous))
    }

    private var textAlignment: TextAlignment {
        alignment == .trailing ? .trailing : alignment == .leading ? .leading : .center
    }

    private var frameAlignment: Alignment {
        alignment == .trailing ? .trailing : alignment == .leading ? .leading : .center
    }
}

/// Obrót „jak w Aparacie”: element obraca się w miejscu, a jego ramka zamienia szerokość z wysokością,
/// żeby obrócony nie nachodził na sąsiadów ani nie wychodził poza ekran.
private struct SizeKey: PreferenceKey {
    static let defaultValue = CGSize.zero
    static func reduce(value: inout CGSize, nextValue: () -> CGSize) { value = nextValue() }
}

private struct DeviceRotated: ViewModifier {
    let angle: Double
    @State private var size = CGSize.zero

    func body(content: Content) -> some View {
        let sideways = angle != 0 && size != .zero
        content
            .fixedSize()
            .background(GeometryReader { proxy in
                Color.clear.preference(key: SizeKey.self, value: proxy.size)
            })
            .onPreferenceChange(SizeKey.self) { size = $0 }
            .rotationEffect(.degrees(angle))
            .frame(width: sideways ? size.height : nil, height: sideways ? size.width : nil)
    }
}

private extension View {
    func deviceRotated(_ angle: Double) -> some View { modifier(DeviceRotated(angle: angle)) }
}

extension View {
    /// Szkło jak w pasku zakładek: Liquid Glass na iOS 26, materiał na starszych.
    @ViewBuilder
    func glass<S: Shape>(in shape: S) -> some View {
        #if compiler(>=6.2)
        if #available(iOS 26.0, *) {
            self.glassEffect(.regular, in: shape)
        } else {
            self.background(.ultraThinMaterial, in: shape)
        }
        #else
        self.background(.ultraThinMaterial, in: shape)
        #endif
    }
}

extension View {
    /// Szkło „żywe” (iOS 26: reaguje na dotyk, lekko się wygina i świeci) – soczewka w pasku zakładek.
    @ViewBuilder
    func liveGlass<S: Shape>(in shape: S, tint: Color = Theme.accent.opacity(0.18)) -> some View {
        #if compiler(>=6.2)
        if #available(iOS 26.0, *) {
            self.glassEffect(.regular.tint(tint).interactive(), in: shape)
        } else {
            self.background(.ultraThinMaterial, in: shape)
        }
        #else
        self.background(.ultraThinMaterial, in: shape)
        #endif
    }
}

private struct WaitingInfo: View {
    let state: CameraStreamer.State

    var body: some View {
        VStack(spacing: 14) {
            Image(systemName: icon)
                .font(.system(size: 44, weight: .semibold))
                .foregroundStyle(
                    Theme.markGradient
                )
            Text(title)
                .font(.title3.weight(.semibold))
                .foregroundStyle(.white)
            Text(subtitle)
                .font(.subheadline)
                .foregroundStyle(.white.opacity(0.7))
                .multilineTextAlignment(.center)
        }
        .padding(.horizontal, 32)
    }

    private var icon: String {
        switch state {
        case .connecting: return "antenna.radiowaves.left.and.right"
        case .waiting: return "moon.zzz.fill"
        case .live: return "video.fill"
        case .failed: return "exclamationmark.triangle.fill"
        }
    }

    private var title: String {
        switch state {
        case .connecting: return "Łączę z komputerem…"
        case .waiting: return "Gotowe – aparat śpi"
        case .live: return "Na żywo"
        case .failed: return "Brak połączenia"
        }
    }

    private var subtitle: String {
        switch state {
        case .connecting: return "Tandem musi działać na PC, a oba urządzenia być w tej samej sieci Wi-Fi."
        case .waiting:
            return "Wybierz „Tandem Camera” w Zoomie, Teams, Discordzie albo aplikacji Aparat. Aparat włączy się sam, a do tego czasu nie zużywa baterii."
        case .live: return ""
        case .failed(let message): return message + "\nPróbuję ponownie…"
        }
    }
}

private struct StatusPill: View {
    let state: CameraStreamer.State
    /// Poziomo tylko kropka i nazwa stanu – obrócona kapsułka nie zajmuje pół ekranu.
    var compact = false

    var body: some View {
        HStack(spacing: 9) {
            Circle()
                .fill(color)
                .frame(width: 10, height: 10)
            VStack(alignment: .leading, spacing: 1) {
                Text(title)
                    .font(.caption.weight(.bold))
                    .tracking(0.5)
                if !compact {
                    Text(subtitle)
                        .font(.caption2)
                        .foregroundStyle(.white.opacity(0.78))
                }
            }
        }
        .foregroundStyle(.white)
        .padding(.leading, 11)
        .padding(.trailing, 14)
        .padding(.vertical, 7)
        .glass(in: Capsule())
    }

    private var color: Color {
        switch state {
        case .live: return Color(hex: 0xFF453A)
        case .waiting: return Color(hex: 0x4ADE80)
        case .connecting: return Color(hex: 0xFBBF24)
        case .failed: return .orange
        }
    }

    private var title: String {
        switch state {
        case .live: return "NA ŻYWO"
        case .waiting: return "GOTOWE"
        case .connecting: return "ŁĄCZENIE"
        case .failed: return "BRAK POŁĄCZENIA"
        }
    }

    private var subtitle: String {
        switch state {
        case .live: return "PC odbiera obraz"
        case .waiting: return "Aparat śpi, czeka na aplikację na PC"
        case .connecting: return "Szukam komputera…"
        case .failed: return "Ponawiam…"
        }
    }
}

/// Drobne statystyki pod obiektywami (tylko na żywo).
private struct StatsLine: View {
    let state: CameraStreamer.State
    let stats: CameraStreamer.Stats

    var body: some View {
        if state == .live {
            HStack(spacing: 6) {
                Text(text)
                if stats.hot {
                    Label("gorąco", systemImage: "thermometer.sun.fill")
                        .foregroundStyle(.orange)
                }
            }
            .font(.caption.monospacedDigit())
            .foregroundStyle(.white.opacity(0.85))
            .shadow(color: .black.opacity(0.6), radius: 2, y: 1)
        }
    }

    private var text: String {
        let size = stats.height > 0 ? "\(stats.height)p" : "HD"
        return "\(size) · " + String(format: "%.0f kl./s · %.1f Mb/s", stats.fps, stats.megabits)
            .replacingOccurrences(of: ".", with: ",")
            .replacingOccurrences(of: "kl,/s", with: "kl./s")
    }
}

/// Czarny ekran podczas nadawania – oszczędza baterię i nie razi w oczy.
private struct DimmedView: View {
    let state: CameraStreamer.State

    var body: some View {
        VStack(spacing: 10) {
            Spacer()
            HStack(spacing: 8) {
                Circle()
                    .fill(state == .live ? Color.red : Color.green)
                    .frame(width: 6, height: 6)
                Text(state == .live ? "Tandem Camera nadaje" : "Tandem Camera czeka")
                    .font(.caption.weight(.medium))
            }
            .foregroundStyle(.white.opacity(0.35))
            Text("Stuknij, aby zobaczyć podgląd")
                .font(.caption2)
                .foregroundStyle(.white.opacity(0.25))
                .padding(.bottom, 40)
        }
    }
}

/// Podgląd z aparatu (warstwa AVFoundation – rysuje GPU, bez kopiowania klatek).
/// Stuknięcie = ostrość i ekspozycja w tym miejscu, szczypanie = zoom.
private struct CameraPreview: UIViewRepresentable {
    let session: AVCaptureSession
    let zoom: Double
    let onFocus: (CGPoint) -> Void
    let onZoom: (Double) -> Void

    final class PreviewView: UIView {
        override class var layerClass: AnyClass { AVCaptureVideoPreviewLayer.self }
        var previewLayer: AVCaptureVideoPreviewLayer { layer as! AVCaptureVideoPreviewLayer }
    }

    final class Coordinator: NSObject {
        var parent: CameraPreview
        private var pinchStartZoom = 1.0
        private let focusRing = UIView()

        init(parent: CameraPreview) {
            self.parent = parent
            super.init()
            focusRing.frame = CGRect(x: 0, y: 0, width: 72, height: 72)
            focusRing.layer.borderColor = UIColor.systemYellow.cgColor
            focusRing.layer.borderWidth = 1.5
            focusRing.layer.cornerRadius = 8
            focusRing.alpha = 0
            focusRing.isUserInteractionEnabled = false
        }

        @objc func tapped(_ gesture: UITapGestureRecognizer) {
            guard let view = gesture.view as? PreviewView else { return }
            let point = gesture.location(in: view)
            parent.onFocus(view.previewLayer.captureDevicePointConverted(fromLayerPoint: point))

            if focusRing.superview == nil { view.addSubview(focusRing) }
            focusRing.center = point
            focusRing.transform = CGAffineTransform(scaleX: 1.4, y: 1.4)
            focusRing.alpha = 1
            UIView.animate(withDuration: 0.25) { self.focusRing.transform = .identity }
            UIView.animate(withDuration: 0.4, delay: 1.2, options: []) { self.focusRing.alpha = 0 }
        }

        @objc func pinched(_ gesture: UIPinchGestureRecognizer) {
            switch gesture.state {
            case .began: pinchStartZoom = parent.zoom
            case .changed: parent.onZoom(pinchStartZoom * Double(gesture.scale))
            default: break
            }
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator(parent: self) }

    func makeUIView(context: Context) -> PreviewView {
        let view = PreviewView()
        view.previewLayer.session = session
        view.previewLayer.videoGravity = .resizeAspect
        view.backgroundColor = .black
        view.addGestureRecognizer(UITapGestureRecognizer(target: context.coordinator,
                                                         action: #selector(Coordinator.tapped(_:))))
        view.addGestureRecognizer(UIPinchGestureRecognizer(target: context.coordinator,
                                                           action: #selector(Coordinator.pinched(_:))))
        return view
    }

    func updateUIView(_ uiView: PreviewView, context: Context) {
        context.coordinator.parent = self
    }
}

// MARK: - Format: rozdzielczość, klatki, jakość

/// Kapsułka w prawym górnym rogu: stuknięcie otwiera własny panel formatu (systemowe menu nie mówi,
/// kiedy jest otwarte – a przy otwartym panelu ekran nie może zgasnąć).
private struct FormatButton: View {
    @ObservedObject var model: CameraModel

    var body: some View {
        Button {
            model.panel = model.panel == .format ? nil : .format
        } label: {
            HStack(spacing: 4) {
                Text(label)
                Image(systemName: model.panel == .format ? "chevron.up" : "chevron.down")
                    .font(.caption2.weight(.bold))
            }
            .font(.footnote.weight(.semibold).monospacedDigit())
            .foregroundStyle(.white)
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .glass(in: Capsule())
        }
        .buttonStyle(.plain)
    }

    private var label: String {
        let res = model.settings.resolution == .auto ? "Auto" : model.settings.resolution.label
        let fps = model.settings.fps == 0 ? "" : " · \(model.settings.fps)"
        return res + fps
    }
}

/// To samo, co na stronie Kamera w oknie Tandem na PC: rozdzielczość, klatki, jakość.
private struct FormatPanel: View {
    @ObservedObject var model: CameraModel

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("Format obrazu")
                    .font(.subheadline.weight(.semibold))
                Spacer()
                Button {
                    model.panel = nil
                } label: {
                    Image(systemName: "xmark")
                        .font(.caption.weight(.bold))
                        .frame(width: 28, height: 28)
                        .background(Circle().fill(.white.opacity(0.12)))
                }
                .buttonStyle(.plain)
            }
            row("Rozdzielczość", CameraResolution.allCases, selected: model.settings.resolution,
                label: { $0.label }) { value in model.change { $0.resolution = value } }
            row("Klatki na sekundę", CameraSettings.fpsChoices, selected: model.settings.fps,
                label: { $0 == 0 ? "Auto" : "\($0)" }) { value in model.change { $0.fps = value } }
            row("Jakość", CameraQuality.allCases, selected: model.settings.quality,
                label: { $0.label }) { value in model.change { $0.quality = value } }
        }
        .foregroundStyle(.white)
        .padding(14)
        .glass(in: RoundedRectangle(cornerRadius: 22, style: .continuous))
    }

    private func row<T: Hashable>(_ title: String, _ options: [T], selected: T,
                                  label: @escaping (T) -> String,
                                  set: @escaping (T) -> Void) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(title)
                .font(.caption.weight(.semibold))
                .foregroundStyle(.white.opacity(0.7))
            HStack(spacing: 6) {
                ForEach(options, id: \.self) { option in
                    Button {
                        UISelectionFeedbackGenerator().selectionChanged()
                        set(option)
                    } label: {
                        Text(label(option))
                            .font(.footnote.weight(.semibold).monospacedDigit())
                            .lineLimit(1)
                            .minimumScaleFactor(0.75)
                            .frame(maxWidth: .infinity, minHeight: 32)
                            .background(Capsule().fill(option == selected ? Color(hex: 0x5B54EA) : Color.white.opacity(0.12)))
                    }
                    .buttonStyle(.plain)
                }
            }
        }
    }
}

// MARK: - Sterowanie kamerą

/// Wybór obiektywu jak w aplikacji Aparat: 0,5× · 1× · 3× · Przód.
private struct LensPicker: View {
    @ObservedObject var model: CameraModel

    var body: some View {
        HStack(spacing: 6) {
            ForEach(model.lenses) { lens in
                let selected = model.settings.lens == lens
                Button {
                    model.selectLens(lens)
                } label: {
                    Text(selected && model.settings.zoom > 1.05 ? zoomLabel(lens) : lens.label)
                        .font(.footnote.weight(.semibold).monospacedDigit())
                        .foregroundStyle(selected ? Theme.accentOnDark : .white)
                        .rotationEffect(.degrees(model.uiAngle))
                        .frame(minWidth: 44, minHeight: 36)
                        .padding(.horizontal, 4)
                        .background(Circle().fill(.black.opacity(selected ? 0.55 : 0.3))
                            .frame(width: selected ? 42 : 34, height: selected ? 42 : 34))
                }
                .buttonStyle(.plain)
            }
        }
        .padding(6)
        .glass(in: Capsule())
    }

    private func zoomLabel(_ lens: CameraLens) -> String {
        let base: Double
        switch lens {
        case .ultraWide: base = 0.5
        case .tele: base = Double(lens.label.replacingOccurrences(of: "×", with: "")
            .replacingOccurrences(of: ",", with: ".")) ?? 2
        default: base = 1
        }
        return String(format: "%.1f×", base * model.settings.zoom).replacingOccurrences(of: ".", with: ",")
    }
}

/// Suwak jasności (EV) albo mocy latarki.
private struct SliderPanel: View {
    let panel: CameraPanel
    @ObservedObject var model: CameraModel

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: panel == .exposure ? "sun.min" : "flashlight.off.fill")
            switch panel {
            case .exposure:
                Slider(value: Binding(
                    get: { model.settings.exposureBias },
                    set: { value in model.change { $0.exposureBias = (value * 10).rounded() / 10 } }
                ), in: max(model.info?.minBias ?? -2, -2)...min(model.info?.maxBias ?? 2, 2))
                Text(String(format: "%+.1f", model.settings.exposureBias))
                    .font(.footnote.monospacedDigit())
                    .frame(width: 36)
            case .torch:
                Slider(value: Binding(
                    get: { model.settings.torch },
                    set: { value in model.change { $0.torch = value < 0.03 ? 0 : value } }
                ), in: 0...1)
                Text(model.settings.torch < 0.01 ? "wył." : "\(Int(model.settings.torch * 100))%")
                    .font(.footnote.monospacedDigit())
                    .frame(width: 36)
            case .format:
                EmptyView() // format ma własny panel (FormatPanel)
            }
            Image(systemName: panel == .exposure ? "sun.max.fill" : "flashlight.on.fill")
        }
        .foregroundStyle(.white)
        .tint(Theme.accentOnDark)
        .padding(.horizontal, 16)
        .padding(.vertical, 10)
        .glass(in: Capsule())
    }
}
