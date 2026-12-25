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
    /// Otwarte opcje albo suwak – wtedy ekran nie gaśnie sam.
    @Published var panel: CameraPanel? { didSet { touched() } }
    /// Obraz wstrzymany czerwonym przyciskiem. Zostaje tak także po wyjściu z zakładki: prośba komputera o kamerę
    /// przełącza na nią sama, a wstrzymany obraz ma ruszyć tylko z ręki.
    @Published private(set) var paused = false
    /// Podgląd tylko na iPhonie (żadna aplikacja na PC nie używa kamery) – można ustawić kadr przed rozmową.
    @Published private(set) var localPreview = false
    /// Tylny obiektyw, do którego wraca przycisk przód/tył.
    private var lastBackLens: CameraLens = .wide
    let lenses = CameraLens.available
    /// Tyle sekund bez dotyku, zanim ekran sam zgaśnie.
    private static let dimAfter: TimeInterval = 7

    let streamer: CameraStreamer
    private var lastTouch = Date()
    private var savedBrightness: CGFloat?
    private var dimTask: Task<Void, Never>?
    private var orientationObserver: NSObjectProtocol?

    init(pairing: Pairing) {
        streamer = CameraStreamer(pairing: pairing)
        streamer.onState = { [weak self] state in
            self?.state = state
            if state != .waiting { self?.localPreview = false }
        }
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
        guard lens != settings.lens || settings.zoom > 1.05 else { return } // ten sam obiektyw: powrót do 1×
        UIImpactFeedbackGenerator(style: .light).impactOccurred()
        change { $0.lens = lens; $0.zoom = 1 }
    }

    /// Przód ↔ ostatnio używany tylny obiektyw.
    func flip() {
        if settings.lens == .front {
            selectLens(lenses.contains(lastBackLens) ? lastBackLens : .wide)
        } else if lenses.contains(.front) {
            lastBackLens = settings.lens
            selectLens(.front)
        }
    }

    /// Latarka jak w Aparacie: stuknięcie włącza albo gasi, a moc ustawia się suwakiem, który się wtedy pokazuje.
    func toggleTorch() {
        UIImpactFeedbackGenerator(style: .light).impactOccurred()
        if settings.torch > 0.01 {
            change { $0.torch = 0 }
            if panel == .torch { panel = nil }
        } else {
            change { $0.torch = 1 }
            panel = .torch
        }
    }

    /// Czerwony przycisk: na żywo – wstrzymuje obraz (PC przestaje go dostawać, aparat się wyłącza),
    /// wstrzymany – wznawia, a gdy PC niczego nie chce – włącza podgląd tylko na iPhonie.
    func shutter() {
        UIImpactFeedbackGenerator(style: .medium).impactOccurred()
        touched()
        if paused {
            paused = false
            state = .connecting
            streamer.start()
            return
        }
        switch state {
        case .live:
            paused = true
            streamer.stop()
        case .waiting:
            localPreview.toggle()
            streamer.setLocalPreview(localPreview)
        case .connecting, .failed:
            break
        }
    }

    var canUseShutter: Bool { paused || state == .live || state == .waiting }
    /// Na ekranie widać obraz z aparatu.
    var showsVideo: Bool { !paused && (state == .live || localPreview) }

    /// Łączy z PC, chyba że obraz jest wstrzymany.
    func startStreaming() {
        if !paused { streamer.start() }
    }

    /// Przybliżenie na ekranie, liczone jak w Aparacie (0,5 · 1 · 3 · 7,5…).
    var magnification: Double { settings.lens.magnification * settings.zoom }

    /// Szczypanie: zoom idzie przez wszystkie tylne obiektywy, a właściwy wybiera się sam.
    func setMagnification(_ value: Double) {
        guard settings.lens != .front, let widest = CameraLens.back.first, let longest = CameraLens.back.last else {
            let zoom = min(max(value, 1), min(info?.maxZoom ?? 5, 5))
            if abs(zoom - settings.zoom) > 0.01 { change { $0.zoom = zoom } }
            return
        }
        // Dalej niż 5× za ostatnim obiektywem obraz to już tylko powiększone piksele.
        let clamped = min(max(value, widest.magnification), longest.magnification * 5)
        let (lens, zoom) = CameraLens.at(magnification: clamped)
        guard lens != settings.lens || abs(zoom - settings.zoom) > 0.01 else { return }
        if lens != settings.lens { UISelectionFeedbackGenerator().selectionChanged() }
        change { $0.lens = lens; $0.zoom = zoom }
    }

    func focus(at point: CGPoint) {
        // Otwarte opcje: stuknięcie w obraz tylko je zamyka.
        if panel != nil {
            panel = nil
            return
        }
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
        startStreaming()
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
        localPreview = false
        panel = nil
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

    /// Stuknięcie: pokaż podgląd na 7 s (`dimAfter`).
    func touched() {
        lastTouch = Date()
        undim()
    }

    /// Po 7 s bez dotyku: czarny ekran i minimalna jasność (OLED – prawie zero prądu na ekran).
    private func dimIfIdle() {
        if panel != nil { lastTouch = Date(); return }
        guard Date().timeIntervalSince(lastTouch) > Self.dimAfter else { return }
        dim()
    }

    /// Przycisk „Wygaś ekran”: od razu, bez czekania. Opóźnienie, bo to samo stuknięcie
    /// trafia też do `touched()` (gest na całym ekranie) – inaczej ekran od razu by się rozjaśnił.
    func dimNow() {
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
                CameraScreen(model: model)
            } else {
                DimmedView(state: model.state, paused: model.paused)
            }
        }
        .contentShape(Rectangle())
        .simultaneousGesture(TapGesture().onEnded { model.touched() })
        // Bez paska nawigacji – własny pas u góry, jak w Aparacie.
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
            if phase == .active { model.startStreaming(); model.touched() }
        }
    }
}

/// Układ jak w Aparacie: u góry latarka, stan i opcje, pod nimi podgląd 3:4 na całą szerokość z obiektywami,
/// niżej czerwony przycisk między wygaszaniem ekranu a zmianą przód/tył, na samym dole nasz pasek zakładek.
/// Podgląd przycina dłuższy bok obrazu 16:9 – na PC leci cały kadr.
///
/// Ekran zostaje w pionie. Po obróceniu telefonu NIC nie zmienia miejsca: ikony i napisy obracają się w miejscu.
private struct CameraScreen: View {
    @ObservedObject var model: CameraModel

    private static let topBar: CGFloat = 52
    private static let statsBar: CGFloat = 24
    private static let buttons: CGFloat = 76
    private static let gap: CGFloat = 6
    private static var barsHeight: CGFloat { topBar + statsBar + buttons + gap * 2 + GlassTabBar.height }

    var body: some View {
        GeometryReader { proxy in
            let height = previewHeight(in: proxy.size)
            ZStack(alignment: .top) {
                VStack(spacing: 0) {
                    topBar
                        .frame(height: Self.topBar)
                    preview
                        .frame(width: proxy.size.width, height: height)
                        .clipped()
                        .overlay { previewOverlay }
                    // Poziomo statystyki się nie mieszczą; miejsce zostaje puste, żeby nic nie skakało.
                    ZStack {
                        if !model.sideways, !model.paused { StatsLine(state: model.state, stats: model.stats) }
                    }
                    .frame(height: Self.statsBar)
                    controls
                        .frame(height: Self.buttons)
                        .padding(.top, Self.gap)
                    Spacer(minLength: 0)
                }
                if model.panel == .options { options(in: proxy.size) }
            }
            .frame(width: proxy.size.width, height: proxy.size.height, alignment: .top)
        }
        .animation(.spring(response: 0.35, dampingFraction: 0.85), value: model.panel)
        .animation(.easeInOut(duration: 0.2), value: model.paused)
        .animation(.easeInOut(duration: 0.2), value: model.localPreview)
    }

    /// 3:4 na całą szerokość, a na niskich ekranach tyle, ile zostaje między pasami.
    /// Pasek zakładek leży nad treścią (safeAreaInset na TabView tu nie dociera), więc jego wysokość odejmujemy sami.
    private func previewHeight(in size: CGSize) -> CGFloat {
        max(160, min(size.width * 4 / 3, size.height - Self.barsHeight))
    }

    // MARK: Pasy

    private var hasTorch: Bool { model.info?.hasTorch ?? (model.settings.lens != .front) }

    private var topBar: some View {
        ZStack {
            HStack {
                CameraButton(icon: model.settings.torch > 0.01 ? "flashlight.on.fill" : "flashlight.off.fill",
                             title: "Latarka", detail: "Włącza i gasi lampę. Moc ustawisz suwakiem, który się pokaże.",
                             active: model.settings.torch > 0.01, angle: model.uiAngle) { model.toggleTorch() }
                    .opacity(hasTorch ? 1 : 0)
                    .disabled(!hasTorch)
                    .accessibilityHidden(!hasTorch)
                Spacer(minLength: 8)
                CameraButton(icon: "circle.grid.3x3.fill", title: "Opcje aparatu", detail: "Jasność, ostrość, odbicie, stabilizacja, rozdzielczość i jakość.",
                             active: model.panel != nil, angle: model.uiAngle) {
                    model.panel = model.panel == nil ? .options : nil
                }
            }
            StateBadge(state: model.state, paused: model.paused, localPreview: model.localPreview)
                .frame(maxWidth: model.sideways ? 60 : nil)
                .rotationEffect(.degrees(model.uiAngle))
                .allowsHitTesting(false)
        }
        .padding(.horizontal, 14)
    }

    private var controls: some View {
        HStack {
            CameraButton(icon: "moon.fill", title: "Wygaś ekran", detail: "Ekran gaśnie, a obraz dalej leci na komputer. Stuknij, aby wrócić.",
                         active: false, angle: model.uiAngle) { model.dimNow() }
            Spacer()
            ShutterButton(on: model.showsVideo, hint: shutterHint, angle: model.uiAngle) { model.shutter() }
                .disabled(!model.canUseShutter)
            Spacer()
            CameraButton(icon: "arrow.triangle.2.circlepath", title: "Przód albo tył", detail: "Przełącza między przednim aparatem a ostatnio używanym tylnym.",
                         active: false, angle: model.uiAngle) { model.flip() }
        }
        .padding(.horizontal, 28)
    }

    private var shutterHint: ButtonHint {
        if model.paused { return ButtonHint(title: "Włącz obraz", detail: "Komputer znowu zacznie dostawać obraz z kamery.") }
        if model.state == .live { return ButtonHint(title: "Wstrzymaj obraz", detail: "Komputer przestaje dostawać obraz, dopóki nie włączysz go znowu.") }
        return model.localPreview
            ? ButtonHint(title: "Wyłącz podgląd", detail: "Aparat zaśnie i poczeka na aplikację na komputerze.")
            : ButtonHint(title: "Podgląd na iPhonie", detail: "Sprawdź kadr przed rozmową. Na komputer nic jeszcze nie leci.")
    }

    // MARK: Podgląd

    private var preview: some View {
        ZStack {
            Color(hex: 0x161617)
            CameraPreview(session: model.streamer.session,
                          zoom: model.magnification,
                          onFocus: { model.focus(at: $0) },
                          onZoom: { model.setMagnification($0) })
                .opacity(model.showsVideo ? 1 : 0)
            if !model.showsVideo {
                WaitingInfo(state: model.state, paused: model.paused)
                    .frame(maxWidth: 330)
                    .rotationEffect(.degrees(model.uiAngle))
            }
        }
    }

    private var previewOverlay: some View {
        ZStack {
            if model.showsVideo {
                FormatChip(model: model)
                    .fixedSize()
                    .rotationEffect(.degrees(model.uiAngle))
                    .frame(width: model.sideways ? 34 : nil, height: model.sideways ? 104 : nil)
                    .padding(10)
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topTrailing)
            }
            VStack(spacing: 10) {
                Spacer(minLength: 0)
                if !model.sideways { slider.padding(.horizontal, 16) }
                if model.showsVideo, model.settings.lens != .front {
                    LensPicker(model: model).padding(.bottom, 12)
                }
            }
            // Poziomo: suwak na środku podglądu, obrócony razem z telefonem.
            if model.sideways {
                slider
                    .frame(width: 330)
                    .rotationEffect(.degrees(model.uiAngle))
            }
        }
    }

    @ViewBuilder
    private var slider: some View {
        if let panel = model.panel, panel != .options {
            SliderPanel(panel: panel, model: model)
                .transition(.opacity)
        }
    }

    /// Opcje nad paskiem zakładek; poziomo na środku ekranu, obrócone razem z telefonem.
    private func options(in size: CGSize) -> some View {
        OptionsPanel(model: model)
            .frame(width: min(size.width - 20, 380))
            .rotationEffect(.degrees(model.uiAngle))
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: model.sideways ? .center : .bottom)
            .padding(.bottom, GlassTabBar.height + 10)
            .transition(model.sideways ? .opacity : .move(edge: .bottom).combined(with: .opacity))
    }
}

enum CameraPanel { case options, exposure, torch }

/// Okrągły przycisk Kamery; włączony jest żółty, jak w Aparacie. Przytrzymanie pokazuje podpis.
private struct CameraButton: View {
    let icon: String
    let title: String
    let detail: String
    let active: Bool
    let angle: Double
    let action: () -> Void

    var body: some View {
        HintButton(hint: ButtonHint(title: title, detail: detail), angle: angle, action: action) {
            Image(systemName: icon)
                .font(.system(size: 18, weight: .medium))
                .foregroundStyle(active ? Color.black : Color.white)
                .rotationEffect(.degrees(angle))
                .frame(width: 46, height: 46)
                .background(active ? Theme.accentOnDark : Color(hex: 0x262628), in: Circle())
                .contentShape(Circle())
        }
        .accessibilityAddTraits(active ? [.isSelected] : [])
    }
}

/// Biały pierścień z czerwonym środkiem: koło = włącz, kwadrat = wstrzymaj.
private struct ShutterButton: View {
    let on: Bool
    let hint: ButtonHint
    let angle: Double
    let action: () -> Void

    var body: some View {
        HintButton(hint: hint, angle: angle, action: action) {
            ZStack {
                Circle().strokeBorder(.white, lineWidth: 4)
                RoundedRectangle(cornerRadius: on ? 7 : 29, style: .continuous)
                    .fill(Color(hex: 0xFF3B30))
                    .frame(width: on ? 28 : 58, height: on ? 28 : 58)
            }
            .frame(width: 72, height: 72)
            .contentShape(Circle())
            .animation(.spring(response: 0.3, dampingFraction: 0.75), value: on)
        }
    }
}

/// Stan w środku górnego pasa, jak czas nagrania w Aparacie.
private struct StateBadge: View {
    let state: CameraStreamer.State
    let paused: Bool
    let localPreview: Bool

    var body: some View {
        Text(title)
            .font(.subheadline.weight(.semibold))
            .lineLimit(1)
            .minimumScaleFactor(0.6)
            .foregroundStyle(.white)
            .padding(.horizontal, 10)
            .frame(height: 28)
            .background(color, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
    }

    private var title: String {
        if paused { return "Wstrzymano" }
        switch state {
        case .live: return "Na żywo"
        case .waiting: return localPreview ? "Podgląd" : "Gotowe"
        case .connecting: return "Łączę…"
        case .failed: return "Brak PC"
        }
    }

    private var color: Color {
        if paused { return Color(hex: 0x262628) }
        switch state {
        case .live: return Color(hex: 0xD92D20)
        case .failed: return Color(hex: 0xA15C07)
        case .waiting, .connecting: return Color(hex: 0x262628)
        }
    }
}

/// Rozdzielczość i klatki w rogu podglądu; stuknięcie otwiera opcje. Pomarańczowy = telefon się grzeje.
private struct FormatChip: View {
    @ObservedObject var model: CameraModel

    var body: some View {
        Button { model.panel = .options } label: {
            HStack(spacing: 5) {
                if model.stats.hot { Image(systemName: "thermometer.sun.fill") }
                Text(label)
            }
            .font(.footnote.weight(.semibold).monospacedDigit())
            .foregroundStyle(model.stats.hot ? Color.orange : Color.white)
            .padding(.horizontal, 12)
            .frame(height: 32)
            .background(.black.opacity(0.55), in: Capsule())
            .contentShape(Capsule())
        }
        .buttonStyle(PressStyle())
        .accessibilityLabel("Format obrazu, \(label)")
    }

    private var label: String {
        let settings = model.settings
        let size = settings.resolution == .auto
            ? (model.state == .live && model.stats.height > 0 ? model.stats.sizeText : "Auto")
            : settings.resolution.label
        return settings.fps == 0 ? size : "\(size), \(settings.fps)"
    }
}

/// Opcje pod sześcioma kropkami: przyciski z podpisami i format obrazu.
private struct OptionsPanel: View {
    @ObservedObject var model: CameraModel

    var body: some View {
        let s = model.settings
        VStack(spacing: 14) {
            HStack(alignment: .top, spacing: 0) {
                option("sun.max.fill", "Jasność", exposure, active: abs(s.exposureBias) > 0.05) { model.panel = .exposure }
                option(s.locked ? "lock.fill" : "lock.open.fill", "Ostrość", s.locked ? "Zablokowana" : "Auto", active: s.locked) {
                    model.change { $0.locked.toggle() }
                }
                option("arrow.left.and.right.righttriangle.left.righttriangle.right", "Odbicie", s.mirrored ? "Włączone" : "Wyłączone",
                       active: s.mirrored) { model.change { $0.mirrored.toggle() } }
            }
            HStack(alignment: .top, spacing: 0) {
                option("hand.raised.fill", "Stabilizacja", s.stabilization ? "Włączona" : "Wyłączona", active: s.stabilization) {
                    model.change { $0.stabilization.toggle() }
                }
                option("wand.and.stars", "Efekty iOS", "Tło, światło", active: false) { model.streamer.showSystemEffects() }
                option("moon.fill", "Wygaś ekran", "Obraz leci dalej", active: false) { model.dimNow() }
            }
            VStack(spacing: 7) {
                choice("Obraz", CameraResolution.allCases, selected: s.resolution, label: { $0.label }) { value in
                    model.change { $0.resolution = value }
                }
                choice("Klatki", CameraSettings.fpsChoices, selected: s.fps, label: { $0 == 0 ? "Auto" : "\($0)" }) { value in
                    model.change { $0.fps = value }
                }
                choice("Jakość", CameraQuality.allCases, selected: s.quality, label: { $0 == .max ? "Maks." : $0.label }) { value in
                    model.change { $0.quality = value }
                }
            }
        }
        .foregroundStyle(.white)
        .padding(.horizontal, 14)
        .padding(.top, 18)
        .padding(.bottom, 14)
        .background(Color(hex: 0x1C1C1E).opacity(0.97), in: RoundedRectangle(cornerRadius: 30, style: .continuous))
    }

    private var exposure: String {
        let bias = model.settings.exposureBias
        return abs(bias) < 0.05 ? "0" : String(format: "%+.1f", bias).replacingOccurrences(of: ".", with: ",")
    }

    private func option(_ icon: String, _ title: String, _ status: String, active: Bool, action: @escaping () -> Void) -> some View {
        Button {
            UISelectionFeedbackGenerator().selectionChanged()
            action()
        } label: {
            VStack(spacing: 4) {
                Image(systemName: icon)
                    .font(.system(size: 19, weight: .medium))
                    .foregroundStyle(active ? Color.black : Color.white)
                    .frame(width: 50, height: 50)
                    .background(active ? Theme.accentOnDark : Color(hex: 0x3A3A3C), in: Circle())
                Text(title).font(.footnote)
                Text(status).font(.caption).foregroundStyle(Color(hex: 0xB4B4B0))
            }
            .lineLimit(1)
            .minimumScaleFactor(0.8)
            .frame(maxWidth: .infinity)
            .contentShape(Rectangle())
        }
        .buttonStyle(PressStyle())
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(active ? [.isButton, .isSelected] : .isButton)
    }

    private func choice<T: Hashable>(_ title: String, _ options: [T], selected: T, label: @escaping (T) -> String,
                                     set: @escaping (T) -> Void) -> some View {
        HStack(spacing: 10) {
            Text(title)
                .font(.footnote)
                .frame(width: 52, alignment: .leading)
            HStack(spacing: 0) {
                ForEach(options, id: \.self) { option in
                    Button {
                        UISelectionFeedbackGenerator().selectionChanged()
                        set(option)
                    } label: {
                        Text(label(option))
                            .font(.footnote.weight(.semibold).monospacedDigit())
                            .lineLimit(1)
                            .minimumScaleFactor(0.75)
                            .frame(maxWidth: .infinity)
                            .frame(height: 34)
                            .background(option == selected ? Color(hex: 0x636366) : Color.clear, in: Capsule())
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityAddTraits(option == selected ? [.isSelected] : [])
                }
            }
            .padding(3)
            .background(Color(hex: 0x2C2C2E), in: Capsule())
        }
    }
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

/// Zamiast obrazu: dlaczego go nie ma i co zrobić.
private struct WaitingInfo: View {
    let state: CameraStreamer.State
    let paused: Bool

    var body: some View {
        VStack(spacing: 10) {
            Image(systemName: icon)
                .font(.system(size: 32, weight: .medium))
                .foregroundStyle(Color(hex: 0xA6A6A3))
            Text(title)
                .font(.title3.weight(.bold))
                .foregroundStyle(.white)
            Text(subtitle)
                .font(.subheadline)
                .foregroundStyle(Color(hex: 0xA6A6A3))
                .multilineTextAlignment(.center)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(.horizontal, 20)
    }

    private var icon: String {
        if paused { return "pause.circle" }
        switch state {
        case .connecting: return "antenna.radiowaves.left.and.right"
        case .waiting: return "moon"
        case .live: return "video"
        case .failed: return "exclamationmark.triangle"
        }
    }

    private var title: String {
        if paused { return "Obraz wstrzymany" }
        switch state {
        case .connecting: return "Łączę z komputerem…"
        case .waiting: return "Aparat śpi"
        case .live: return "Na żywo"
        case .failed: return "Brak połączenia"
        }
    }

    private var subtitle: String {
        if paused { return "Komputer nie dostaje obrazu. Czerwony przycisk włączy go znowu." }
        switch state {
        case .connecting:
            return "Tandem musi działać na PC, a oba urządzenia być w tej samej sieci Wi-Fi albo połączone kablem (z Hotspotem osobistym)."
        case .waiting:
            return "Wybierz „Tandem Camera” w Zoomie, Teams albo Discordzie. Obraz włączy się sam. Czerwony przycisk pokaże podgląd tylko tutaj."
        case .live: return ""
        case .failed(let message): return message + "\nPróbuję ponownie…"
        }
    }
}

private extension CameraStreamer.Stats {
    var sizeText: String { height > 0 ? "\(height)p" : "HD" }
    var fpsText: String { String(format: "%.0f kl./s", fps) }
    var rateText: String { String(format: "%.1f Mb/s", megabits).replacingOccurrences(of: ".", with: ",") }
}

/// Drobne statystyki pod przyciskami (tylko na żywo, telefon pionowo).
private struct StatsLine: View {
    let state: CameraStreamer.State
    let stats: CameraStreamer.Stats

    var body: some View {
        if state == .live {
            HStack(spacing: 6) {
                Text("\(stats.sizeText) · \(stats.fpsText) · \(stats.rateText)")
                if stats.hot {
                    Label("gorąco", systemImage: "thermometer.sun.fill")
                        .foregroundStyle(.orange)
                }
            }
            .font(.caption.monospacedDigit())
            .foregroundStyle(.white.opacity(0.85))
        }
    }
}

/// Ekran wygaszony: prawie wszystko czarne (OLED).
private struct DimmedView: View {
    let state: CameraStreamer.State
    let paused: Bool

    var body: some View {
        VStack(spacing: 10) {
            Spacer()
            HStack(spacing: 8) {
                Circle()
                    .fill(paused ? Color.gray : state == .live ? Color.red : Color.green)
                    .frame(width: 6, height: 6)
                Text(paused ? "Obraz wstrzymany" : state == .live ? "Tandem Camera nadaje" : "Tandem Camera czeka")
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
/// Stuknięcie = ostrość i ekspozycja w tym miejscu, szczypanie = zoom przez wszystkie obiektywy.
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
        view.previewLayer.videoGravity = .resizeAspectFill // podgląd 3:4, obraz 16:9 – końce dłuższego boku są poza podglądem
        view.clipsToBounds = true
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

// MARK: - Sterowanie kamerą

/// Tylne obiektywy jak w Aparacie: małe kółka na dole podglądu, wybrany większy i żółty. Przód włącza osobny przycisk.
private struct LensPicker: View {
    @ObservedObject var model: CameraModel

    var body: some View {
        HStack(spacing: 2) {
            ForEach(model.lenses.filter { $0 != .front }) { lens in
                let selected = model.settings.lens == lens
                Button {
                    model.selectLens(lens)
                } label: {
                    Text(selected ? (model.settings.zoom > 1.05 ? zoomLabel(lens) : lens.label)
                                  : lens.label.replacingOccurrences(of: "×", with: ""))
                        .font(.system(size: selected ? 14 : 12, weight: .semibold).monospacedDigit())
                        .fixedSize()
                        .foregroundStyle(selected ? Theme.accentOnDark : .white)
                        .rotationEffect(.degrees(model.uiAngle))
                        .frame(width: selected ? 42 : 32, height: selected ? 42 : 32)
                        .background(.black.opacity(0.55), in: Circle())
                        .frame(width: 46, height: 46)
                        .contentShape(Rectangle())
                }
                .buttonStyle(PressStyle())
                .accessibilityLabel("Zoom \(lens.label)")
                .accessibilityAddTraits(selected ? [.isSelected] : [])
            }
        }
        .animation(.spring(response: 0.3, dampingFraction: 0.8), value: model.settings.lens)
    }

    private func zoomLabel(_ lens: CameraLens) -> String {
        let value = model.magnification
        return String(format: value < 9.95 ? "%.1f×" : "%.0f×", value).replacingOccurrences(of: ".", with: ",")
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
            case .options:
                EmptyView() // opcje mają własny panel (OptionsPanel)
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
