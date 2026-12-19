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
    /// Przytrzymanie było już użyte – podpowiedź „Przytrzymaj ikonę…” znika na stałe.
    static let hintUsedKey = "cameraHintUsed"
    static let hintSpring = Animation.spring(response: 0.34, dampingFraction: 0.72)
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

    /// Stuknięcie: pokaż podgląd na 7 s (`dimAfter`).
    func touched() {
        lastTouch = Date()
        undim()
    }

    /// Palec trzyma kroplę na tym przycisku: podpis zostaje, dopóki nie puści.
    func holdHint(_ id: String) {
        touched()
        hintTask?.cancel()
        guard hintID != id else { return }
        withAnimation(Self.hintSpring) { hintID = id }
        UserDefaults.standard.set(true, forKey: Self.hintUsedKey)
    }

    /// Palec puszczony: podpis znika po chwili (zdąży się go doczytać).
    func releaseHint() {
        guard hintID != nil else { return }
        hintTask?.cancel()
        hintTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 900_000_000)
            guard !Task.isCancelled, let self else { return }
            withAnimation(.easeOut(duration: 0.2)) { self.hintID = nil }
            self.touched() // czas do wygaszenia liczony od zniknięcia podpisu
        }
    }

    /// Coś jest otwarte (suwak, format, podpis) – nie gasimy ekranu.
    private var holdAwake: Bool { panel != nil || hintID != nil }

    /// Po 7 s bez dotyku: czarny ekran i minimalna jasność (OLED – prawie zero prądu na ekran).
    private func dimIfIdle() {
        if holdAwake { lastTouch = Date(); return }
        guard Date().timeIntervalSince(lastTouch) > Self.dimAfter else { return }
        dim()
    }

    /// Przycisk „Wygaś ekran”: od razu, bez czekania. Opóźnienie, bo to samo stuknięcie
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
                CameraScreen(model: model)
            } else {
                DimmedView(state: model.state)
            }
        }
        .contentShape(Rectangle())
        .simultaneousGesture(TapGesture().onEnded { model.touched() })
        // Bez paska nawigacji – status i format mają własny pas u góry (układ jak w Aparacie).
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

/// Układ jak w Aparacie: u góry czarny pas (status, format), podgląd 3:4 na całą szerokość z obiektywami,
/// pod nim czarny pas z przyciskami i statystykami, na samym dole nasz pasek zakładek.
/// Podgląd przycina dłuższy bok obrazu 16:9 – na PC leci cały kadr.
///
/// Ekran zostaje w pionie. Po obróceniu telefonu NIC nie zmienia miejsca: ikony obracają się w swoich kółkach, a napisy
/// w stałych kwadratach (`slot`). Dzięki temu układ nie zależy od mierzenia obróconego tekstu (do 0.9.11 uciekał poza ekran).
private struct CameraScreen: View {
    @ObservedObject var model: CameraModel
    @AppStorage(CameraModel.hintUsedKey) private var hintUsed = false

    fileprivate static let slot: CGFloat = 52
    private static let topBar: CGFloat = 58
    private static let buttons: CGFloat = 54
    private static let statsBar: CGFloat = 20
    private static let gap: CGFloat = 8

    var body: some View {
        GeometryReader { proxy in
            VStack(spacing: 0) {
                topBar
                    .frame(height: Self.topBar)
                preview
                    .frame(width: proxy.size.width, height: previewHeight(in: proxy.size))
                    .clipped()
                    .overlay { previewOverlay(size: CGSize(width: proxy.size.width, height: previewHeight(in: proxy.size))) }
                controls
                    .frame(height: Self.buttons)
                    .padding(.top, Self.gap)
                // Poziomo statystyki są w górnym pasie; miejsce zostaje puste, żeby nic nie skakało.
                ZStack {
                    if !model.sideways { StatsLine(state: model.state, stats: model.stats) }
                }
                .frame(height: Self.statsBar)
                .padding(.top, Self.gap / 2)
                // Tylko do pierwszego przytrzymania i tylko tam, gdzie jest miejsce nad paskiem zakładek.
                if !hintUsed, !model.sideways, spareHeight(in: proxy.size) >= 20 {
                    Text("Przytrzymaj i przesuń palcem po ikonach")
                        .font(.caption)
                        .foregroundStyle(Theme.accentOnDark)
                        .frame(height: 18)
                        .transition(.opacity)
                }
                Spacer(minLength: 0)
            }
            .frame(width: proxy.size.width, height: proxy.size.height, alignment: .top)
        }
        .animation(.spring(response: 0.35, dampingFraction: 0.85), value: model.panel)
        .animation(CameraModel.hintSpring, value: model.hintID)
    }

    /// 3:4 na całą szerokość, a na niskich ekranach tyle, ile zostaje między pasami.
    /// Pasek zakładek leży nad treścią (safeAreaInset na TabView tu nie dociera), więc jego wysokość odejmujemy sami.
    private func previewHeight(in size: CGSize) -> CGFloat {
        max(160, min(size.width * 4 / 3, size.height - Self.barsHeight))
    }

    private static var barsHeight: CGFloat { topBar + buttons + statsBar + gap * 2.5 + GlassTabBar.height }

    /// Wolne miejsce między statystykami a paskiem zakładek.
    private func spareHeight(in size: CGSize) -> CGFloat {
        size.height - Self.barsHeight - previewHeight(in: size)
    }

    // MARK: Pasy

    private var topBar: some View {
        ZStack {
            HStack {
                StatusPill(state: model.state, angle: model.uiAngle)
                Spacer(minLength: 8)
                FormatButton(model: model)
            }
            if model.sideways {
                StatsBlock(state: model.state, stats: model.stats)
                    .slot(angle: model.uiAngle)
                    .allowsHitTesting(false)
            }
        }
        .padding(.horizontal, 16)
    }

    private var controls: some View {
        CameraControls(items: buttonItems, model: model)
    }

    private var buttonItems: [HintItem] { [dimItem] + items }

    // MARK: Podgląd

    private var preview: some View {
        ZStack {
            Color.black
            CameraPreview(session: model.streamer.session,
                          zoom: model.settings.zoom,
                          onFocus: { model.focus(at: $0) },
                          onZoom: { model.setZoom($0) })
                .opacity(model.state == .live ? 1 : 0)
            if model.state != .live {
                WaitingInfo(state: model.state)
                    .frame(maxWidth: 380)
                    .rotationEffect(.degrees(model.uiAngle))
            }
        }
    }

    /// Na podglądzie na stałe są tylko obiektywy; suwak, format i podpis przycisku pojawiają się na chwilę.
    private func previewOverlay(size: CGSize) -> some View {
        ZStack {
            VStack(spacing: 10) {
                if !model.sideways, model.panel == .format {
                    FormatPanel(model: model)
                        .padding(.horizontal, 16)
                        .padding(.top, 10)
                        .transition(.move(edge: .top).combined(with: .opacity))
                }
                Spacer(minLength: 0)
                if !model.sideways {
                    if let panel = model.panel, panel != .format {
                        SliderPanel(panel: panel, model: model)
                            .padding(.horizontal, 16)
                            .transition(.move(edge: .bottom).combined(with: .opacity))
                    }
                }
                // Na czas przytrzymania obiektywy znikają – w ich miejscu, tuż nad ikoną, stoi podpis.
                LensPicker(model: model)
                    .padding(.bottom, 10)
                    .opacity(model.hintID == nil ? 1 : 0)
                    .animation(.easeOut(duration: 0.15), value: model.hintID == nil)
            }

            hint(width: size.width)
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .bottom)

            // Poziomo: to samo na środku podglądu, obrócone razem z telefonem.
            if model.sideways {
                VStack(spacing: 10) {
                    if let panel = model.panel {
                        if panel == .format {
                            FormatPanel(model: model)
                        } else {
                            SliderPanel(panel: panel, model: model)
                        }
                    }
                }
                .frame(width: 330)
                .rotationEffect(.degrees(model.uiAngle))
                .transition(.opacity)
            }
        }
    }

    /// Podpis przycisku pod palcem, tuż nad jego ikoną. Poziomo jest obrócony razem z telefonem i też stoi przy ikonie.
    /// ZStack, bo przy przesuwaniu stary jeszcze znika, gdy nowy już wypływa.
    private func hint(width: CGFloat) -> some View {
        ZStack(alignment: .bottom) {
            if let id = model.hintID, let index = buttonItems.firstIndex(where: { $0.id == id }) {
                let item = buttonItems[index]
                let rest = hintRest(item, index, width: width)
                HintLabel(item: item)
                    .rotationEffect(.degrees(model.uiAngle))
                    .offset(rest)
                    .id(id)
                    .transition(dropTransition(index, rest: rest))
            }
        }
        .padding(.bottom, Self.hintGap)
        .allowsHitTesting(false)
    }

    private static let hintGap: CGFloat = 4

    /// Środek ikony względem środka ekranu.
    private func iconX(_ index: Int) -> CGFloat {
        (CGFloat(index) - CGFloat(buttonItems.count - 1) / 2) * CameraControls.step
    }

    /// Miejsce podpisu: nad środkiem ikony, odsunięty tylko tyle, żeby nie wyszedł za krawędź ekranu.
    private func hintRest(_ item: HintItem, _ index: Int, width: CGFloat) -> CGSize {
        let length = HintLabel.length(of: item)
        if model.sideways {
            // Obrócony podpis jest wysoki na całą długość tekstu – podnosimy go, żeby stał na dolnej krawędzi podglądu.
            return CGSize(width: iconX(index), height: -(length - HintLabel.height) / 2)
        }
        let limit = max(0, (width - length) / 2 - 8)
        return CGSize(width: min(max(iconX(index), -limit), limit), height: 0)
    }

    /// Podpis wypływa z ikony, której dotyczy: startuje mały w jej miejscu, rośnie i staje tuż nad nią.
    private func dropTransition(_ index: Int, rest: CGSize) -> AnyTransition {
        let scale: CGFloat = 0.15
        let down = Self.hintGap + HintLabel.height / 2 + Self.gap + Self.buttons / 2
        let start = CGSize(width: iconX(index) - rest.width * scale, height: down - rest.height * scale)
        return .asymmetric(
            insertion: .modifier(active: DropEffect(offset: start, scale: scale, opacity: 0.2),
                                 identity: DropEffect(offset: .zero, scale: 1, opacity: 1)),
            removal: .opacity.animation(.easeOut(duration: 0.1)))
    }

    private var dimItem: HintItem {
        HintItem(id: "dim", icon: "moon.fill", title: "Wygaś ekran", active: false) { model.dimNow() }
    }

    /// Przyciski pod podglądem. Przytrzymanie i przesuwanie pokazuje nazwę i stan.
    private var items: [HintItem] {
        let s = model.settings
        var list = [
            HintItem(id: "lock", icon: s.locked ? "lock.fill" : "lock.open.fill", title: "Blokada ostrości",
                     status: s.locked ? "włączona" : "wyłączona",
                     active: s.locked) { model.change { $0.locked.toggle() } },
            HintItem(id: "exposure", icon: "sun.max.fill", title: "Jasność",
                     status: String(format: "%+.1f EV", s.exposureBias).replacingOccurrences(of: ".", with: ","),
                     active: model.panel == .exposure || abs(s.exposureBias) > 0.05) { toggle(.exposure) },
        ]
        if model.info?.hasTorch ?? (s.lens != .front) {
            list.append(HintItem(id: "torch", icon: s.torch > 0.01 ? "flashlight.on.fill" : "flashlight.off.fill", title: "Latarka",
                                 status: s.torch < 0.01 ? "wyłączona" : "\(Int(s.torch * 100))%",
                                 active: model.panel == .torch || s.torch > 0.01) { toggle(.torch) })
        }
        list += [
            HintItem(id: "mirror", icon: "arrow.left.and.right.righttriangle.left.righttriangle.right", title: "Odbicie lustrzane",
                     status: s.mirrored ? "włączone" : "wyłączone",
                     active: s.mirrored) { model.change { $0.mirrored.toggle() } },
            HintItem(id: "stabilization", icon: "hand.raised.fill", title: "Stabilizacja",
                     status: s.stabilization ? "włączona" : "wyłączona",
                     active: s.stabilization) { model.change { $0.stabilization.toggle() } },
            HintItem(id: "effects", icon: "wand.and.stars", title: "Efekty iOS", active: false) { model.streamer.showSystemEffects() },
        ]
        return list
    }

    private func toggle(_ value: CameraPanel) {
        model.panel = model.panel == value ? nil : value
    }
}

enum CameraPanel { case exposure, torch, format }

/// Przycisk Kamery z podpisem (nazwa i krótki stan).
struct HintItem: Identifiable {
    let id: String
    let icon: String
    let title: String
    var status: String?
    let active: Bool
    let action: () -> Void
}

/// Rząd przycisków pod podglądem – jeden gest na całej kapsule, jak w pasku zakładek.
/// Stuknięcie = działanie. Przytrzymanie wyciąga szklaną kroplę: idzie za palcem, a nad ikoną pod nią wypływa podpis.
/// Puszczenie kropli niczego nie przełącza (samo oglądanie nie włączy np. latarki).
private struct CameraControls: View {
    let items: [HintItem]
    @ObservedObject var model: CameraModel

    private static let size: CGFloat = 46
    private static let spacing: CGFloat = 3
    private static let inset: CGFloat = 4
    /// Odległość między środkami sąsiednich ikon.
    static let step: CGFloat = size + spacing

    /// Palec na rzędzie (x w układzie kapsuły), gdy kropla jest wyciągnięta.
    @State private var lensX: CGFloat?
    @State private var hovered: Int?
    @State private var pressX: CGFloat = 0
    @State private var pressed = false
    /// W tym dotknięciu kropla już była – puszczenie palca nie jest stuknięciem.
    @State private var slid = false
    @State private var holdTask: Task<Void, Never>?
    /// Zeruje się także wtedy, gdy iOS przerwie gest (np. Centrum sterowania) – wtedy nie ma onEnded.
    @GestureState private var touching = false

    private let space = "cameraControls"

    var body: some View {
        HStack(spacing: Self.spacing) {
            ForEach(Array(items.enumerated()), id: \.element.id) { index, item in
                icon(item, lit: lensX != nil && hovered == index)
            }
        }
        .padding(Self.inset)
        // Kropla POD ikonami – ikony zostają ostre.
        .background(alignment: .topLeading) { lens }
        .contentShape(Capsule())
        .coordinateSpace(name: space)
        .gesture(drag)
        .glass(in: Capsule())
        .scaleEffect(lensX != nil ? 1.03 : 1)
        .onChange(of: touching) { down in
            if !down { finish() }
        }
    }

    private func icon(_ item: HintItem, lit: Bool) -> some View {
        Image(systemName: item.icon)
            .font(.system(size: 17, weight: .semibold))
            .foregroundStyle(lit && !item.active ? Theme.accentOnDark : Color.white)
            .rotationEffect(.degrees(model.uiAngle))
            .scaleEffect(lit ? 1.15 : 1)
            .frame(width: Self.size, height: Self.size)
            .background(Circle().fill(item.active ? Color(hex: 0x5B54EA) : Color.clear))
            .accessibilityElement()
            .accessibilityLabel(item.title)
            .accessibilityValue(item.status ?? "")
            .accessibilityAddTraits(.isButton)
            .accessibilityAction { item.action() }
    }

    /// Ta sama kropla co w pasku zakładek: szkło trochę większe niż ikona, wystaje nad i pod kapsułę.
    @ViewBuilder
    private var lens: some View {
        if let x = lensX {
            let width: CGFloat = 70
            let height: CGFloat = 62
            let middle = min(max(x, center(of: 0)), center(of: items.count - 1))
            Capsule()
                .fill(Theme.accentSoft.opacity(0.88))
                .liveGlass(in: Capsule(), tint: Theme.accentSoft)
                .overlay(Capsule().strokeBorder(
                    LinearGradient(colors: [.white.opacity(0.55), .white.opacity(0.08)], startPoint: .top, endPoint: .bottom),
                    lineWidth: 1))
                .shadow(color: .black.opacity(0.25), radius: 12, y: 4)
                .frame(width: width, height: height)
                .offset(x: middle - width / 2, y: Self.inset + (Self.size - height) / 2)
                .allowsHitTesting(false)
                .transition(.scale(scale: 0.7).combined(with: .opacity))
        }
    }

    private func center(of index: Int) -> CGFloat {
        Self.inset + Self.size / 2 + CGFloat(index) * Self.step
    }

    private func index(at x: CGFloat) -> Int {
        let raw = ((x - center(of: 0)) / Self.step).rounded()
        return min(max(Int(raw), 0), items.count - 1)
    }

    private var drag: some Gesture {
        DragGesture(minimumDistance: 0, coordinateSpace: .named(space))
            .updating($touching) { _, state, _ in state = true }
            .onChanged { value in
                pressX = value.location.x
                if !pressed {
                    pressed = true
                    slid = false
                    holdTask?.cancel()
                    holdTask = Task { @MainActor in
                        try? await Task.sleep(nanoseconds: 220_000_000)
                        guard !Task.isCancelled, pressed, lensX == nil else { return }
                        showLens()
                    }
                }
                guard lensX != nil else {
                    if abs(value.translation.width) > 8 { showLens() }
                    return
                }
                withAnimation(.interactiveSpring(response: 0.22, dampingFraction: 0.86)) { lensX = pressX }
                hover(index(at: pressX))
            }
            .onEnded { value in
                // Stuknięcie: kropli nie było, a palec został na miejscu.
                if !slid, abs(value.translation.height) < 20 {
                    let item = items[index(at: value.location.x)]
                    model.touched()
                    item.action()
                }
                finish()
            }
    }

    private func showLens() {
        slid = true
        withAnimation(.spring(response: 0.3, dampingFraction: 0.7)) { lensX = pressX }
        hover(index(at: pressX))
    }

    private func hover(_ index: Int) {
        guard hovered != index else { return }
        withAnimation(.spring(response: 0.25, dampingFraction: 0.8)) { hovered = index }
        UISelectionFeedbackGenerator().selectionChanged()
        model.holdHint(items[index].id)
    }

    private func finish() {
        holdTask?.cancel()
        pressed = false
        guard lensX != nil else { return }
        withAnimation(.spring(response: 0.3, dampingFraction: 0.8)) {
            lensX = nil
            hovered = nil
        }
        model.releaseHint()
    }
}

/// Początek i koniec ruchu podpisu wypływającego z ikony.
private struct DropEffect: ViewModifier {
    let offset: CGSize
    let scale: CGFloat
    let opacity: Double

    func body(content: Content) -> some View {
        content.scaleEffect(scale).offset(offset).opacity(opacity)
    }
}

/// Podpis przycisku: „Stabilizacja · wyłączona” w jednym wierszu, na szkle.
private struct HintLabel: View {
    let item: HintItem

    static let height: CGFloat = 36

    /// Długość podpisu w punktach (ten sam krój co niżej) – do ustawienia go nad ikoną bez wychodzenia za ekran.
    static func length(of item: HintItem) -> CGFloat {
        let font = UIFont.preferredFont(forTextStyle: .subheadline)
        let bold = UIFont.systemFont(ofSize: font.pointSize, weight: .semibold)
        var width = (item.title as NSString).size(withAttributes: [.font: bold]).width + 28
        if let status = item.status {
            width += 5 + ("· " + status as NSString).size(withAttributes: [.font: font]).width
        }
        return width.rounded(.up)
    }

    var body: some View {
        HStack(spacing: 5) {
            Text(item.title)
                .font(.subheadline.weight(.semibold))
            if let status = item.status {
                Text("· " + status)
                    .font(.subheadline)
                    .foregroundStyle(.white.opacity(0.78))
            }
        }
        .lineLimit(1)
        .fixedSize()
        .foregroundStyle(.white)
        .padding(.horizontal, 14)
        .frame(height: Self.height)
        .glass(in: Capsule())
    }
}

private extension View {
    /// Obrót w miejscu: treść mieści się w stałym kwadracie, więc obrócona zajmuje dokładnie tyle samo.
    func slot(angle: Double) -> some View {
        self.lineLimit(1)
            .minimumScaleFactor(0.6)
            .frame(width: CameraScreen.slot, height: CameraScreen.slot)
            .rotationEffect(.degrees(angle))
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
        case .connecting: return "Tandem musi działać na PC, a oba urządzenia być w tej samej sieci Wi-Fi albo połączone kablem (z Hotspotem osobistym)."
        case .waiting:
            return "Wybierz „Tandem Camera” w Zoomie, Teams, Discordzie albo aplikacji Aparat. Aparat włączy się sam, a do tego czasu nie zużywa baterii."
        case .live: return ""
        case .failed(let message): return message + "\nPróbuję ponownie…"
        }
    }
}

private struct StatusPill: View {
    let state: CameraStreamer.State
    /// 0 = pionowo: kapsułka z opisem. Poziomo: kwadrat z kropką i nazwą, obrócony w miejscu.
    let angle: Double
    @ObservedObject private var cable = CableMonitor.shared

    var body: some View {
        if angle == 0 {
            HStack(spacing: 9) {
                dot
                VStack(alignment: .leading, spacing: 1) {
                    Text(title)
                        .font(.caption.weight(.bold))
                        .tracking(0.5)
                    Text(subtitle)
                        .font(.caption2)
                        .foregroundStyle(.white.opacity(0.78))
                }
                .lineLimit(1)
                .minimumScaleFactor(0.8)
            }
            .foregroundStyle(.white)
            .padding(.leading, 11)
            .padding(.trailing, 14)
            .padding(.vertical, 7)
            .glass(in: Capsule())
            .transition(.opacity)
        } else {
            VStack(spacing: 4) {
                dot
                Text(title)
                    .font(.system(size: 10, weight: .bold))
            }
            .foregroundStyle(.white)
            .padding(.horizontal, 3)
            .slot(angle: angle)
            .glass(in: RoundedRectangle(cornerRadius: 16, style: .continuous))
            .transition(.opacity)
        }
    }

    private var dot: some View {
        Circle()
            .fill(color)
            .frame(width: 10, height: 10)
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
        case .failed: return angle == 0 ? "BRAK POŁĄCZENIA" : "BRAK PC"
        }
    }

    private var subtitle: String {
        switch state {
        case .live: return cable.overCable ? "PC odbiera obraz po kablu" : "PC odbiera obraz"
        case .waiting: return "Aparat śpi, czeka na aplikację na PC"
        case .connecting: return "Szukam komputera…"
        case .failed: return "Ponawiam…"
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

/// Te same statystyki w trzech krótkich wierszach – mieszczą się w kwadracie górnego pasa (telefon poziomo).
private struct StatsBlock: View {
    let state: CameraStreamer.State
    let stats: CameraStreamer.Stats

    var body: some View {
        VStack(spacing: 1) {
            if state == .live {
                Text(stats.sizeText)
                Text(stats.fpsText)
                Text(stats.rateText)
            }
        }
        .font(.system(size: 10, weight: .medium).monospacedDigit())
        .foregroundStyle(stats.hot ? Color.orange : Color.white.opacity(0.85))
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

// MARK: - Format: rozdzielczość, klatki, jakość

/// Kapsułka w prawym górnym rogu: stuknięcie otwiera własny panel formatu (systemowe menu nie mówi,
/// kiedy jest otwarte – a przy otwartym panelu ekran nie może zgasnąć).
private struct FormatButton: View {
    @ObservedObject var model: CameraModel

    var body: some View {
        Button {
            model.panel = model.panel == .format ? nil : .format
        } label: {
            if model.sideways {
                VStack(spacing: 2) {
                    Text(resolution)
                    if model.settings.fps != 0 { Text("\(model.settings.fps) kl.") }
                    chevron
                }
                .font(.system(size: 11, weight: .semibold).monospacedDigit())
                .foregroundStyle(.white)
                .slot(angle: model.uiAngle)
                .glass(in: RoundedRectangle(cornerRadius: 16, style: .continuous))
            } else {
                HStack(spacing: 4) {
                    Text(label)
                    chevron
                }
                .font(.footnote.weight(.semibold).monospacedDigit())
                .fixedSize()
                .foregroundStyle(.white)
                .padding(.horizontal, 10)
                .padding(.vertical, 8)
                .glass(in: Capsule())
            }
        }
        .buttonStyle(.plain)
    }

    private var chevron: some View {
        Image(systemName: model.panel == .format ? "chevron.up" : "chevron.down")
            .font(.system(size: model.sideways ? 8 : 11, weight: .bold))
    }

    private var resolution: String {
        model.settings.resolution == .auto ? "Auto" : model.settings.resolution.label
    }

    private var label: String {
        model.settings.fps == 0 ? resolution : "\(resolution) · \(model.settings.fps)"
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
                        .font(.system(size: lens == .front ? 11 : 13, weight: .semibold).monospacedDigit())
                        .fixedSize()
                        .foregroundStyle(selected ? Theme.accentOnDark : .white)
                        .rotationEffect(.degrees(model.uiAngle))
                        .frame(minWidth: 44, minHeight: 36)
                        .padding(.horizontal, 4)
                        .background(Circle().fill(.black.opacity(selected ? 0.55 : 0.3))
                            .frame(width: selected ? 42 : 38, height: selected ? 42 : 38))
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
