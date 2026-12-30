import SwiftUI
import UIKit

/// Stan Ekranu PC: łączy obraz, gesty i klawiaturę z połączeniem do komputera.
@MainActor
final class PCScreenModel: ObservableObject, PCTouchTarget, PCKeysTarget {
    @Published private(set) var state: PCScreenClient.State = .connecting
    @Published private(set) var screen = PCScreenClient.Screen()
    @Published private(set) var obstacle: PCScreenClient.Obstacle = .none
    @Published private(set) var zoomed = false
    @Published var direct: Bool {
        didSet { canvas?.direct = direct }
    }
    @Published var height: Int {
        didSet {
            UserDefaults.standard.set(height, forKey: PCScreenSettings.height)
            client.configure(height: height, monitor: monitor)
        }
    }
    /// Klawiatura iPhone'a jest na ekranie.
    @Published var typing = false
    /// W jej miejscu są klawisze komputera (F1–F12, strzałki…).
    @Published var keypad = false
    /// Ctrl, Alt, Shift i Win, które zadziałają z następnym klawiszem: trzymane palcem albo stuknięte wcześniej.
    @Published private(set) var modifiers: Set<String> = []
    @Published private(set) var monitor = 0
    /// Przyszła już pierwsza klatka – do tego czasu widać zdjęcie monitora.
    @Published private(set) var hasPicture = false

    private var running = false
    private var latched: Set<String> = [] { didSet { updateModifiers() } }
    private var held: Set<String> = [] { didSet { updateModifiers() } }
    /// Trzymane, z którymi coś już wciśnięto: komputer dostał je jako naprawdę wciśnięte.
    private var engaged: Set<String> = []
    private var reminder: Task<Void, Never>?

    private let client: PCScreenClient
    private let store: PairingStore
    private let token: String
    private weak var canvas: PCCanvasView?
    private var lastKeyframeRequest = Date.distantPast
    private var shape: PCScreenClient.Cursor?

    init(pairing: Pairing, store: PairingStore) {
        client = PCScreenClient(pairing: pairing)
        self.store = store
        token = pairing.token
        direct = UserDefaults.standard.bool(forKey: PCScreenSettings.direct)
        height = UserDefaults.standard.integer(forKey: PCScreenSettings.height)

        client.onState = { [weak self] in self?.state = $0 }
        client.onObstacle = { [weak self] in self?.obstacle = $0 }
        client.onFrame = { [weak self] sample in
            guard let self, self.running else { return }
            self.canvas?.show(sample)
            if !self.hasPicture { withAnimation(.easeOut(duration: 0.25)) { self.hasPicture = true } }
        }
        client.onCursor = { [weak self] in self?.canvas?.moveCursor($0, visible: $1, drawn: $2) }
        client.onCursorShape = { [weak self] in
            self?.shape = $0
            self?.canvas?.setShape($0)
        }
        client.onScreen = { [weak self] in self?.show($0) }
        client.onUnauthorized = { [weak self] in
            guard let self else { return }
            self.store.unpairedByPC(token: self.token)
        }
    }

    /// Ten sam monitor (np. inna jakość) albo następny: wybrany z menu lub ten, na który przeszedł kursor.
    private func show(_ next: PCScreenClient.Screen) {
        let before = screen, first = !hasPicture
        if next.monitor != monitor { monitor = next.monitor }
        guard !first, before.monitor != next.monitor,
              before.monitors.indices.contains(before.monitor), next.monitors.indices.contains(next.monitor) else {
            screen = next
            canvas?.resize(next.pixels)
            return
        }
        let from = before.monitors[before.monitor], to = next.monitors[next.monitor]
        let dx = (to.left + to.width / 2) - (from.left + from.width / 2), dy = (to.top + to.height / 2) - (from.top + from.height / 2)
        let side = abs(dx) >= abs(dy) ? CGVector(dx: dx < 0 ? -1 : 1, dy: 0) : CGVector(dx: 0, dy: dy < 0 ? -1 : 1)
        UISelectionFeedbackGenerator().selectionChanged()
        canvas?.change(to: next.pixels, from: side)
        withAnimation(.easeInOut(duration: 0.3)) { screen = next }
    }

    func start() { start(monitor: monitor) }

    func start(monitor: Int) {
        UIApplication.shared.isIdleTimerDisabled = true
        guard !running else { return } // np. powrót z Centrum sterowania: obraz leci cały czas
        running = true
        self.monitor = monitor
        client.start(height: height, monitor: monitor)
    }

    func stop() {
        UIApplication.shared.isIdleTimerDisabled = false
        typing = false
        releaseModifiers()
        client.stop()
        running = false
        state = .connecting
        hasPicture = false
    }

    /// Nowy widok obrazu (także po obróceniu telefonu) dostaje to, co już wiemy, i prosi o pełną klatkę.
    func attach(_ canvas: PCCanvasView) {
        self.canvas = canvas
        canvas.target = self
        canvas.direct = direct
        canvas.resize(screen.pixels)
        if let shape { canvas.setShape(shape) }
        canvas.onZoom = { [weak self] zoom in
            let zoomed = zoom > 1.05
            if self?.zoomed != zoomed { self?.zoomed = zoomed }
        }
        canvas.needsKeyframe = { [weak self] in
            guard let self, Date().timeIntervalSince(self.lastKeyframeRequest) > 0.5 else { return }
            self.lastKeyframeRequest = Date()
            self.client.requestKeyframe()
        }
        client.requestKeyframe()
    }

    func toggleZoom() { canvas?.toggleZoom() }

    func select(monitor: Int) {
        guard monitor != self.monitor else { return }
        client.configure(height: height, monitor: monitor) // obraz przyjdzie razem z wiadomością o nowym monitorze (`show`)
    }

    // MARK: - Klawisze

    private func updateModifiers() {
        let all = latched.union(held)
        if all != modifiers { modifiers = all }
    }

    /// Palec na Ctrl/Alt/Shift/Win. Samo stuknięcie zostawia klawisz „wciśnięty” do następnego (można tak ustawić kilka),
    /// a trzymany działa z każdym klawiszem stukniętym w tym czasie.
    func modifier(_ id: String, down: Bool) {
        if down {
            held.insert(id)
            return
        }
        held.remove(id)
        if engaged.remove(id) != nil {
            client.send(["cmd": "mod", "key": id, "down": false])
        } else if id == "win", latched.isEmpty {
            press("win") // sam klawisz Windows: menu Start
        } else if latched.remove(id) == nil {
            latched.insert(id)
        }
        if engaged.isEmpty { reminder?.cancel() }
    }

    /// Zanim pójdzie klawisz albo klik: trzymane palcem stają się naprawdę wciśnięte, a stuknięte idą razem z nim.
    private func takeModifiers() -> [String] {
        for id in held.subtracting(engaged).sorted() {
            engaged.insert(id)
            client.send(["cmd": "mod", "key": id, "down": true])
        }
        if !engaged.isEmpty { remind() }
        defer { if !latched.isEmpty { latched = [] } }
        return latched.subtracting(engaged).sorted()
    }

    /// Komputer sam puszcza klawisz, o którym telefon milczy 5 s (np. zniknęło Wi-Fi).
    private func remind() {
        reminder?.cancel()
        reminder = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 2_000_000_000)
                guard !Task.isCancelled, let self, !self.engaged.isEmpty else { return }
                for id in self.engaged { self.client.send(["cmd": "mod", "key": id, "down": true]) }
            }
        }
    }

    private func releaseModifiers() {
        for id in engaged { client.send(["cmd": "mod", "key": id, "down": false]) }
        reminder?.cancel()
        engaged = []
        held = []
        latched = []
    }

    func press(_ key: String, with extra: [String] = []) {
        client.send(["cmd": "key", "key": key, "mods": Array(Set(takeModifiers() + extra)).sorted()])
    }

    func action(_ id: String) {
        switch id {
        case "abc": keypad = false
        case "keys": keypad = true
        case "hide": typing = false
        case "show":
            keypad = false
            typing = true
        default: break
        }
    }

    /// Znak z klawiatury iPhone'a: zwykły tekst, a przy wciśniętym Ctrl/Alt/Shift skrót (np. Ctrl+C).
    func type(_ text: String) {
        if text == "\n" {
            press("enter")
        } else if !modifiers.isEmpty, text.count == 1 {
            press(text)
        } else {
            client.send(["cmd": "text", "text": text])
        }
    }

    /// Przyciski „Lewy” i „Prawy”: trzymane, więc drugą ręką da się przeciągać.
    func button(_ name: String, down: Bool) {
        if down, !modifiers.isEmpty {
            clicked(name)
        } else {
            client.send(["cmd": "button", "b": name, "down": down])
        }
    }

    // MARK: - Gesty

    func pointerMoved(_ dx: Double, _ dy: Double) { client.send(["cmd": "move", "x": dx, "y": dy]) }

    func clicked(_ button: String) {
        UIImpactFeedbackGenerator(style: button == "left" ? .light : .medium).impactOccurred()
        client.send(["cmd": "click", "b": button, "mods": takeModifiers()])
    }

    func dragging(_ on: Bool) { client.send(["cmd": "button", "b": "left", "down": on]) }

    /// 40 punktów na ekranie = jeden ząbek kółka (120).
    func scrolled(_ dx: CGFloat, _ dy: CGFloat) { client.send(["cmd": "wheel", "x": Double(-dx) * 3, "y": Double(dy) * 3]) }

    func pinched(_ factor: CGFloat, at point: CGPoint, in view: UIView) {
        guard let canvas else { return }
        canvas.magnify(factor, around: view === canvas ? point : canvas.cursorPoint)
    }

    func panned(_ dx: CGFloat, _ dy: CGFloat) -> Bool { canvas?.pan(dx, dy) == true }

    func viewReleased(_ velocity: CGVector) { canvas?.letGo(velocity) }

    func touched(_ phase: String, at point: CGPoint) {
        guard let canvas else { return }
        let spot = canvas.position(of: point)
        if phase == "down", !spot.inside { return }
        canvas.showFinger(at: phase == "up" || phase == "cancel" ? nil : point)
        client.send(["cmd": "touch", "p": phase, "x": spot.x, "y": spot.y])
    }
}

// MARK: - Ekran

struct PCScreenView: View {
    @StateObject private var model: PCScreenModel
    @ObservedObject private var presenter = PCScreenPresenter.shared
    @Environment(\.scenePhase) private var scenePhase
    /// W telefonie „niska” wysokość to poziom – klawiatura tego nie zmienia, w przeciwieństwie do rozmiaru widoku.
    @Environment(\.verticalSizeClass) private var vertical
    @AppStorage(PCScreenSettings.rotates) private var rotates = true
    /// Pełny ekran włączony przyciskiem, a nie obróceniem telefonu.
    @State private var forcedWide = false
    private enum Phase { case loading, choosing, control }
    @State private var phase = Phase.loading
    @StateObject private var chooser: PCMonitorChooser
    @Namespace private var screens
    /// „Wróć” w poziomie: nie obracamy z powrotem, dopóki telefon nie stanie pionowo.
    @State private var stayUpright = false

    private let name: String

    init(pairing: Pairing, store: PairingStore) {
        _model = StateObject(wrappedValue: PCScreenModel(pairing: pairing, store: store))
        _chooser = StateObject(wrappedValue: PCMonitorChooser(pairing: pairing))
        name = pairing.pcName
    }

    private var wide: Bool { vertical == .compact }

    var body: some View {
        ZStack {
            Color(hex: 0x0B0B0C).ignoresSafeArea()
            switch phase {
            case .loading:
                ProgressView().tint(PCColors.ink)
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                    .overlay(alignment: .topLeading) { closeButton.padding(.horizontal, 12).padding(.vertical, 8) }
            case .choosing:
                PCMonitorPicker(chooser: chooser, computer: name, namespace: screens, close: close, choose: choose)
                    .transition(.opacity)
            case .control:
                Group { if wide { landscape } else { portrait } }
                    .transition(.opacity)
            }
            PCKeyboard(model: model)
                .frame(width: 1, height: 1)
                .opacity(0.01)
                .allowsHitTesting(false)
        }
        .overlay { HintOverlay() }
        .environment(\.colorScheme, .dark)
        .statusBarHidden(wide)
        .persistentSystemOverlays(wide ? .hidden : .automatic)
        // Pierwsze pociągnięcie od krawędzi trafia do komputera, dopiero drugie do iPhone'a.
        .defersSystemGestures(on: wide ? .all : .bottom)
        .task {
            await chooser.load()
            guard phase == .loading else { return }
            if chooser.monitors.count > 1 {
                withAnimation(.easeOut(duration: 0.2)) { phase = .choosing }
            } else {
                begin(monitor: 0)
            }
        }
        .onDisappear {
            // Także gdy komputer zakończył parowanie i ekran znika sam.
            model.stop()
            presenter.open = false
            OrientationLock.set(.portrait)
        }
        .onChange(of: scenePhase) { scene in
            if scene == .background { model.stop() }
            if scene == .active, phase == .control { model.start() }
        }
        .onReceive(NotificationCenter.default.publisher(for: UIDevice.orientationDidChangeNotification)) { _ in
            guard stayUpright, UIDevice.current.orientation.isPortrait else { return }
            stayUpright = false
            allowRotation()
        }
    }

    // MARK: Wybór monitora

    private func begin(monitor: Int) {
        model.start(monitor: monitor)
        withAnimation(.easeOut(duration: 0.2)) { phase = .control }
        allowRotation()
    }

    /// Zdjęcie monitora rośnie i staje się obrazem na żywo.
    private func choose(_ monitor: Int) {
        UIImpactFeedbackGenerator(style: .light).impactOccurred()
        model.start(monitor: monitor)
        withAnimation(.spring(response: 0.42, dampingFraction: 0.9)) { phase = .control }
        allowRotation()
    }

    private func leaveControl() {
        guard chooser.monitors.count > 1 else {
            close()
            return
        }
        model.stop()
        OrientationLock.set(.portrait)
        withAnimation(.spring(response: 0.42, dampingFraction: 0.9)) { phase = .choosing }
    }

    private var closeButton: some View {
        PCRoundButton(icon: "xmark", hint: ButtonHint(title: "Zamknij", detail: "Zamyka ekran komputera.")) { close() }
    }

    private func allowRotation() {
        OrientationLock.set(forcedWide ? .landscape : rotates && !stayUpright ? [.portrait, .landscape] : .portrait)
    }

    private func close() {
        model.stop()
        OrientationLock.set(.portrait)
        presenter.open = false
    }

    private func openWide() {
        forcedWide = true
        allowRotation()
    }

    private func leaveWide() {
        model.typing = false
        forcedWide = false
        stayUpright = true
        allowRotation()
    }

    // MARK: Pion

    private var portrait: some View {
        VStack(spacing: 0) {
            HStack(spacing: 10) {
                PCRoundButton(icon: "chevron.left",
                              hint: ButtonHint(title: "Wróć", detail: chooser.monitors.count > 1 ? "Wraca do wyboru monitora." : "Zamyka ekran komputera.")) { leaveControl() }
                Spacer(minLength: 0)
                PCScreenTitle(model: model, name: name)
                Spacer(minLength: 0)
                PCRoundButton(icon: "viewfinder", hint: ButtonHint(title: "Pełny ekran", detail: "Obraz na cały telefon, w poziomie.")) { openWide() }
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 8)

            GeometryReader { proxy in
                PCScreenImage(model: model, fillsWidth: false, hasPoster: chooser.images[model.monitor] != nil)
                    .frame(width: proxy.size.width, height: proxy.size.height)
                    .overlay {
                        // Zdjęcie z wyboru monitora przykrywa łączenie i ustępuje pierwszej klatce.
                        if let poster = chooser.images[model.monitor], !model.hasPicture, model.state.isStarting {
                            Image(uiImage: poster)
                                .resizable()
                                .scaledToFit()
                                .matchedGeometryEffect(id: model.monitor, in: screens)
                                .allowsHitTesting(false)
                                .transition(.opacity)
                        }
                    }
            }
            // Monitor ustawiony pionowo nie może zabrać całego ekranu, stąd najmniejsza proporcja.
            .aspectRatio(max(model.screen.pixels.width / max(model.screen.pixels.height, 1), 0.95), contentMode: .fit)
            .layoutPriority(1)

            VStack(spacing: 12) {
                if let warning = model.warning { PCWarning(text: warning) }
                if !model.typing { PCModePicker(model: model) }
                if model.direct { touchHelp } else { PCTrackpad(model: model) }
                if model.typing {
                    PCKeyStrip(model: model)
                } else {
                    PCKeyRowView(keys: PCKeyLayout.basic, active: model.modifiers, target: model).frame(height: 44)
                }
            }
            .padding(.horizontal, 12)
            .padding(.top, 14)
            .padding(.bottom, model.typing ? 8 : 4)
        }
        .animation(.easeInOut(duration: 0.2), value: model.typing)
        .animation(.easeInOut(duration: 0.2), value: model.direct)
        .animation(.easeInOut(duration: 0.2), value: model.obstacle)
    }

    private var touchHelp: some View {
        VStack(spacing: 6) {
            Text("Dotykaj obrazu powyżej, jak tabletu")
            Text("Przytrzymanie = prawy przycisk, dwa palce powiększają")
        }
        .font(.footnote)
        .foregroundStyle(PCColors.muted)
        .multilineTextAlignment(.center)
        .padding(.horizontal, 30)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(PCColors.pad, in: RoundedRectangle(cornerRadius: 24, style: .continuous))
    }

    // MARK: Poziom

    private var landscape: some View {
        VStack(spacing: 0) {
            HStack(spacing: 0) {
                if !model.typing {
                    PCSideBar(items: [
                        .init(icon: "chevron.left", hint: ButtonHint(title: "Wróć", detail: "Wraca do widoku pionowego.")) { leaveWide() },
                        .init(icon: "hand.tap", hint: ButtonHint(title: "Dotyk", detail: "Stukasz wprost w obraz, jak na tablecie."),
                              on: model.direct) { model.direct = true },
                        .init(icon: "computermouse", hint: ButtonHint(title: "Gładzik", detail: "Cały obraz działa jak gładzik: palec przesuwa kursor."),
                              on: !model.direct) { model.direct = false },
                    ])
                }
                PCScreenImage(model: model, fillsWidth: model.typing, hasPoster: false)
                    .overlay(alignment: .top) {
                        if let warning = model.warning { PCWarning(text: warning).padding(10) }
                    }
                if !model.typing {
                    PCSideBar(items: [
                        .init(icon: "keyboard", hint: ButtonHint(title: "Klawiatura", detail: "Pisanie na komputerze, skróty i klawisze F1–F12.")) { model.action("show") },
                        .init(icon: model.zoomed ? "minus.magnifyingglass" : "plus.magnifyingglass",
                              hint: ButtonHint(title: "Powiększ", detail: "Przybliża obraz przy kursorze. Drugie stuknięcie wraca do całości."),
                              on: model.zoomed) { model.toggleZoom() },
                        .init(icon: "square.grid.2x2.fill", hint: ButtonHint(title: "Windows", detail: "Klawisz Windows: otwiera menu Start.")) { model.press("win") },
                    ])
                }
            }
            if model.typing {
                PCKeyStrip(model: model)
                    .padding(.horizontal, 60) // wycięcie na aparat i zaokrąglone rogi
                    .padding(.vertical, 5)
            }
        }
        .ignoresSafeArea(.container, edges: .all)
    }
}

private enum PCColors {
    static let key = Color(hex: 0x262628)
    static let ink = Color(hex: 0xF3F3F2)
    static let muted = Color(hex: 0xA6A6A3)
    static let pad = Color(hex: 0x1A1A1B)
    static let line = Color(hex: 0x2E2E30)
}

extension PCScreenModel {
    /// Dlaczego sterowanie nie działa.
    var warning: String? {
        guard state == .live else { return nil }
        switch obstacle {
        case .none: return nil
        case .admin: return "To okno działa jako administrator. Windows nie pozwala nim sterować z iPhone'a."
        case .guarded(let name): return "Działa \(name), więc sterowanie jest wyłączone. Obraz widać dalej."
        }
    }
}

// MARK: - Elementy

/// Nazwa komputera, stan i menu z wyborem monitora i jakości.
private struct PCScreenTitle: View {
    @ObservedObject var model: PCScreenModel
    let name: String

    var body: some View {
        Menu {
            if model.screen.monitors.count > 1 {
                Picker("Monitor", selection: Binding(get: { model.screen.monitor }, set: { model.select(monitor: $0) })) {
                    ForEach(Array(model.screen.monitors.enumerated()), id: \.offset) { index, monitor in
                        Text("\(monitor.name), \(monitor.width) × \(monitor.height)").tag(index)
                    }
                }
            }
            Picker("Jakość", selection: $model.height) {
                Text("Auto").tag(0)
                Text("720p").tag(720)
                Text("1080p").tag(1080)
            }
        } label: {
            VStack(spacing: 1) {
                HStack(spacing: 5) {
                    Text(name).font(.headline).lineLimit(1)
                    Image(systemName: "chevron.down").font(.caption2.weight(.bold)).foregroundStyle(PCColors.muted)
                }
                HStack(spacing: 7) {
                    Circle().fill(dot).frame(width: 7, height: 7)
                    Text(status).font(.footnote).foregroundStyle(PCColors.muted)
                }
            }
            .foregroundStyle(PCColors.ink)
            .contentShape(Rectangle())
        }
        .accessibilityLabel("\(name), \(status). Monitor i jakość")
    }

    private var status: String {
        switch model.state {
        case .connecting: return "Łączę…"
        case .live: return "Na żywo, \(model.screen.height)p"
        case .locked: return "Zablokowany"
        case .failed: return "Brak obrazu"
        }
    }

    private var dot: Color {
        switch model.state {
        case .live: return Color(hex: 0x4ADE80)
        case .connecting, .locked: return Color(hex: 0xF0B45A)
        case .failed: return Color(hex: 0xFF7A6B)
        }
    }
}

/// Obraz z komputera albo powód, dla którego go nie ma.
private struct PCScreenImage: View {
    @ObservedObject var model: PCScreenModel
    let fillsWidth: Bool
    /// Łączenie zasłania zdjęcie monitora, więc napis jest zbędny.
    let hasPoster: Bool

    var body: some View {
        ZStack {
            PCCanvas(model: model, fillsWidth: fillsWidth)
                .opacity(model.state == .live ? 1 : 0.15)
            if model.state != .live, !(hasPoster && model.state == .connecting) {
                VStack(spacing: 10) {
                    if model.state == .connecting {
                        ProgressView().tint(PCColors.ink)
                    } else {
                        Image(systemName: icon).font(.system(size: 26, weight: .medium))
                    }
                    Text(message)
                        .font(.footnote)
                        .multilineTextAlignment(.center)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .foregroundStyle(PCColors.ink)
                .padding(.horizontal, 28)
                .allowsHitTesting(false)
            }
        }
        .accessibilityElement(children: .combine)
        .accessibilityLabel("Obraz komputera")
    }

    private var icon: String { model.state == .locked ? "lock" : "exclamationmark.triangle" }

    private var message: String {
        switch model.state {
        case .connecting: return "Łączę z ekranem komputera…"
        case .locked: return "Komputer jest zablokowany albo pyta o zgodę administratora. Tego ekranu Windows nie pokazuje innym programom."
        case .failed(let text): return text
        case .live: return ""
        }
    }
}

private struct PCCanvas: UIViewRepresentable {
    let model: PCScreenModel
    let fillsWidth: Bool

    func makeUIView(context: Context) -> PCCanvasView {
        let view = PCCanvasView()
        view.fillsWidth = fillsWidth
        // Po zakończeniu bieżącego odświeżenia: `attach` zmienia stan, który widok właśnie czyta.
        DispatchQueue.main.async { model.attach(view) }
        return view
    }

    func updateUIView(_ view: PCCanvasView, context: Context) {
        view.fillsWidth = fillsWidth
    }
}

private struct PCPad: UIViewRepresentable {
    let model: PCScreenModel

    func makeUIView(context: Context) -> PCTouchView {
        let view = PCTouchView()
        view.target = model
        return view
    }

    func updateUIView(_ view: PCTouchView, context: Context) {}
}

private struct PCTrackpad: View {
    @ObservedObject var model: PCScreenModel

    var body: some View {
        VStack(spacing: 0) {
            ZStack {
                PCPad(model: model)
                if !model.typing {
                    VStack(spacing: 6) {
                        Text("Przesuwaj palcem, stuknij = klik")
                        Text("Dwa palce przewijają i powiększają")
                    }
                    .font(.footnote)
                    .foregroundStyle(PCColors.muted)
                    .allowsHitTesting(false)
                }
            }
            .frame(maxHeight: .infinity)
            PCColors.line.frame(height: 1)
            HStack(spacing: 0) {
                PCMouseButton(title: "Lewy", name: "left", model: model)
                PCColors.line.frame(width: 1)
                PCMouseButton(title: "Prawy", name: "right", model: model)
            }
            .frame(height: model.typing ? 40 : 58)
        }
        .background(PCColors.pad)
        .clipShape(RoundedRectangle(cornerRadius: 24, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 24, style: .continuous).strokeBorder(PCColors.line, lineWidth: 1))
    }
}

private struct PCMouseButton: View {
    let title: String
    let name: String
    let model: PCScreenModel
    /// Wraca na false także wtedy, gdy iOS przerwie dotyk – przycisk na komputerze nie zostanie wciśnięty.
    @GestureState private var pressed = false

    var body: some View {
        Text(title)
            .font(.subheadline)
            .foregroundStyle(PCColors.ink)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(PCColors.key.opacity(pressed ? 1 : 0))
            .animation(.easeOut(duration: pressed ? 0.05 : 0.2), value: pressed)
            .contentShape(Rectangle())
            .gesture(DragGesture(minimumDistance: 0).updating($pressed) { _, state, _ in state = true })
            .onChange(of: pressed) { down in
                if down { UIImpactFeedbackGenerator(style: .light).impactOccurred() }
                model.button(name, down: down)
            }
            .accessibilityLabel("\(title) przycisk myszy")
            .accessibilityAddTraits(.isButton)
            .accessibilityAction { model.clicked(name) }
    }
}

private struct PCModePicker: View {
    @ObservedObject var model: PCScreenModel
    @Namespace private var picked

    var body: some View {
        HStack(spacing: 0) {
            option("Gładzik", icon: "computermouse", direct: false)
            option("Dotyk", icon: "hand.tap", direct: true)
        }
        .padding(4)
        .background(PCColors.key, in: Capsule())
    }

    private func option(_ title: String, icon: String, direct: Bool) -> some View {
        let selected = model.direct == direct
        return Button {
            UISelectionFeedbackGenerator().selectionChanged()
            withAnimation(.spring(response: 0.32, dampingFraction: 0.86)) { model.direct = direct }
        } label: {
            Label(title, systemImage: icon)
                .font(.subheadline.weight(.semibold))
                .foregroundStyle(selected ? Color(hex: 0x171717) : PCColors.ink)
                .frame(maxWidth: .infinity)
                .frame(height: 36)
                .background {
                    if selected { Capsule().fill(PCColors.ink).matchedGeometryEffect(id: "mode", in: picked) }
                }
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(selected ? [.isSelected] : [])
    }
}

private struct PCWarning: View {
    let text: String

    var body: some View {
        Label(text, systemImage: "exclamationmark.triangle.fill")
            .font(.footnote)
            .foregroundStyle(Color(hex: 0xF0B45A))
            .padding(.horizontal, 14)
            .padding(.vertical, 10)
            .background(PCColors.key, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
    }
}

private struct PCRoundButton: View {
    let icon: String
    let hint: ButtonHint
    var on = false
    let action: () -> Void

    var body: some View {
        HintButton(hint: hint, action: action) {
            Image(systemName: icon)
                .font(.system(size: 18, weight: .medium))
                .foregroundStyle(on ? Color(hex: 0x171717) : PCColors.ink)
                .frame(width: 46, height: 46)
                .background(on ? PCColors.ink : PCColors.key, in: Circle())
                .contentShape(Circle())
        }
        .accessibilityAddTraits(on ? [.isSelected] : [])
    }
}

/// Pas z boku obrazu w poziomie: pierwszy przycisk u góry, reszta na dole – środek zajmuje w iPhonie wycięcie na aparat.
private struct PCSideBar: View {
    struct Item: Identifiable {
        let icon: String
        let hint: ButtonHint
        var on = false
        let action: () -> Void
        var id: String { hint.title }
    }

    let items: [Item]

    var body: some View {
        VStack(spacing: 12) {
            ForEach(items) { item in
                PCRoundButton(icon: item.icon, hint: item.hint, on: item.on, action: item.action)
                if item.id == items.first?.id { Spacer(minLength: 12) }
            }
        }
        .padding(.vertical, 20)
        .frame(width: 75)
    }
}

// MARK: - Klawisze

private struct PCKey: View {
    var title = ""
    var icon: String?
    var on = false
    var width: CGFloat?
    let label: String
    let action: () -> Void

    var body: some View {
        Button {
            UIImpactFeedbackGenerator(style: .light).impactOccurred(intensity: 0.6)
            action()
        } label: {
            ZStack {
                if let icon { Image(systemName: icon).font(.system(size: 16, weight: .medium)) } else { Text(title).font(.subheadline.weight(.medium)) }
            }
            .lineLimit(1)
            .fixedSize()
            .foregroundStyle(on ? Color(hex: 0x171717) : PCColors.ink)
            .padding(.horizontal, width == nil ? 0 : 6)
            .frame(maxWidth: width == nil ? .infinity : nil)
            .frame(minWidth: width)
            .frame(height: 44)
            .background(on ? PCColors.ink : PCColors.key, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            .contentShape(Rectangle())
        }
        .buttonStyle(PressStyle())
        .accessibilityLabel(label)
        .accessibilityAddTraits(on ? [.isSelected] : [])
    }
}

enum PCKeyLayout {
    /// Pod gładzikiem.
    static let basic: [PCKeySpec] = [
        .key("esc", "Esc", "Escape"), .key("tab", "Tab"), .modifier("ctrl", "Ctrl"), .modifier("alt", "Alt"), .windows,
        .symbol("show", "keyboard", "Klawiatura", kind: .action),
    ]

    /// Nad klawiaturą iPhone'a: trzymasz albo stukasz Ctrl, a literę wybierasz na niej.
    static let aboveKeyboard: [PCKeySpec] = [
        .symbol("hide", "keyboard.chevron.compact.down", "Schowaj klawiaturę", kind: .action),
        .modifier("ctrl", "Ctrl"), .modifier("shift", "Shift"), .modifier("alt", "Alt"), .windows,
        PCKeySpec(id: "keys", title: "F1–F12", kind: .action, weight: 1.35, label: "Klawisze komputera"),
    ]

    /// Gotowe skróty jednym stuknięciem.
    static let shortcuts: [(title: String, key: String, with: [String], label: String)] = [
        ("Alt+F4", "f4", ["alt"], "Zamknij okno"), ("Alt+Tab", "tab", ["alt"], "Poprzednie okno"), ("Ctrl+C", "c", ["ctrl"], "Kopiuj"),
        ("Ctrl+V", "v", ["ctrl"], "Wklej"), ("Ctrl+Z", "z", ["ctrl"], "Cofnij"), ("Ctrl+A", "a", ["ctrl"], "Zaznacz wszystko"),
        ("Pulpit", "d", ["win"], "Pokaż pulpit"), ("Menedżer zadań", "esc", ["ctrl", "shift"], "Menedżer zadań"),
        ("Win+E", "e", ["win"], "Eksplorator plików"), ("Zrzut", "s", ["win", "shift"], "Wycinek ekranu"),
    ]
}

/// Pasek nad klawiaturą. Przy zwykłej: Ctrl, Shift, Alt i Windows. Przy klawiszach komputera (mają własne): gotowe skróty.
private struct PCKeyStrip: View {
    @ObservedObject var model: PCScreenModel

    var body: some View {
        if model.keypad {
            HStack(spacing: 6) {
                PCKey(icon: "keyboard.chevron.compact.down", width: 44, label: "Schowaj klawiaturę") { model.action("hide") }
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 6) {
                        ForEach(PCKeyLayout.shortcuts, id: \.title) { item in
                            PCKey(title: item.title, width: 60, label: item.label) { model.press(item.key, with: item.with) }
                        }
                    }
                }
                .clipShape(RoundedRectangle(cornerRadius: 12, style: .continuous))
                PCKey(title: "ABC", width: 52, label: "Zwykła klawiatura") { model.action("abc") }
            }
        } else {
            PCKeyRowView(keys: PCKeyLayout.aboveKeyboard, active: model.modifiers, target: model).frame(height: 44)
        }
    }
}

// MARK: - Wybór monitora

/// Monitory komputera i ich zdjęcia, odświeżane, dopóki widać wybór.
@MainActor
final class PCMonitorChooser: ObservableObject {
    @Published private(set) var monitors: [PCMonitor] = []
    @Published private(set) var images: [Int: UIImage] = [:]
    private let pairing: Pairing

    init(pairing: Pairing) {
        self.pairing = pairing
    }

    func load() async {
        monitors = (try? await PCClient.screens(pairing)) ?? []
        if monitors.count > 1 { await refresh() }
    }

    func refresh() async {
        for monitor in monitors {
            guard !Task.isCancelled else { return }
            if let image = await PCClient.screenImage(pairing, index: monitor.index) { images[monitor.index] = image }
        }
    }
}

private struct PCMonitorPicker: View {
    @ObservedObject var chooser: PCMonitorChooser
    let computer: String
    let namespace: Namespace.ID
    let close: () -> Void
    let choose: (Int) -> Void
    @State private var shown = false

    var body: some View {
        VStack(spacing: 0) {
            ZStack {
                HStack {
                    PCRoundButton(icon: "xmark", hint: ButtonHint(title: "Zamknij", detail: "Zamyka ekran komputera."), action: close)
                    Spacer()
                }
                VStack(spacing: 1) {
                    Text("Wybierz monitor").font(.headline).foregroundStyle(PCColors.ink)
                    Text(computer).font(.footnote).foregroundStyle(PCColors.muted).lineLimit(1)
                }
                .padding(.horizontal, 60)
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 8)

            ScrollView(showsIndicators: false) {
                VStack(spacing: 22) {
                    ForEach(Array(chooser.monitors.enumerated()), id: \.element.id) { index, monitor in
                        card(monitor)
                            .opacity(shown ? 1 : 0)
                            .offset(y: shown ? 0 : 18)
                            .animation(.spring(response: 0.45, dampingFraction: 0.86).delay(Double(index) * 0.06), value: shown)
                    }
                }
                .padding(.horizontal, 24)
                .padding(.vertical, 20)
            }
        }
        .onAppear { shown = true }
        .task {
            // Zdjęcia żyją, dopóki patrzysz na wybór.
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 2_000_000_000)
                guard !Task.isCancelled else { return }
                await chooser.refresh()
            }
        }
    }

    private func card(_ monitor: PCMonitor) -> some View {
        Button { choose(monitor.index) } label: {
            VStack(spacing: 10) {
                ZStack {
                    PCColors.pad
                    if let image = chooser.images[monitor.index] {
                        Image(uiImage: image)
                            .resizable()
                            .scaledToFit()
                            .matchedGeometryEffect(id: monitor.index, in: namespace)
                    } else {
                        Image(systemName: "display").font(.system(size: 30)).foregroundStyle(PCColors.muted)
                    }
                }
                .aspectRatio(max(CGFloat(monitor.width) / CGFloat(max(monitor.height, 1)), 0.95), contentMode: .fit)
                .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PCColors.line, lineWidth: 1))
                HStack(spacing: 8) {
                    Text(monitor.name).font(.callout.weight(.semibold)).foregroundStyle(PCColors.ink)
                    Text("\(monitor.width) × \(monitor.height)").font(.footnote).foregroundStyle(PCColors.muted)
                }
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(PressStyle())
        .accessibilityLabel("\(monitor.name), \(monitor.width) na \(monitor.height)")
    }
}

private extension PCScreenClient.State {
    /// Jeszcze bez obrazu, ale nic złego się nie dzieje.
    var isStarting: Bool { self == .connecting || self == .live }
}

// MARK: - Klawiatura iPhone'a

/// Niewidoczne pole, które wysuwa klawiaturę iPhone'a. Każdy znak leci od razu na komputer, nic nie zostaje w telefonie.
private struct PCKeyboard: UIViewRepresentable {
    @ObservedObject var model: PCScreenModel

    func makeUIView(context: Context) -> KeyView {
        let view = KeyView()
        view.model = model
        return view
    }

    func updateUIView(_ view: KeyView, context: Context) {
        let wanted = model.typing
        view.pad.keys.active = model.modifiers
        // Poza odświeżaniem SwiftUI – zmiana klawiatury od razu zmienia układ.
        DispatchQueue.main.async {
            if wanted, !view.isFirstResponder { view.becomeFirstResponder() }
            if !wanted, view.isFirstResponder { _ = view.resignFirstResponder() }
            view.showsPad = model.keypad
        }
    }

    final class KeyView: UIView, UIKeyInput {
        weak var model: PCScreenModel? {
            didSet { pad.keys.target = model }
        }

        let pad = PCKeyPad()
        /// Klawisze komputera zamiast zwykłej klawiatury – iOS podmienia je w tym samym miejscu.
        var showsPad = false {
            didSet { if showsPad != oldValue, isFirstResponder { reloadInputViews() } }
        }

        override var inputView: UIView? { showsPad ? pad : nil }

        // Bez poprawiania i zgadywania: na komputer idzie dokładnie to, co wpisujesz.
        var autocorrectionType: UITextAutocorrectionType = .no
        var autocapitalizationType: UITextAutocapitalizationType = .none
        var spellCheckingType: UITextSpellCheckingType = .no
        var smartQuotesType: UITextSmartQuotesType = .no
        var smartDashesType: UITextSmartDashesType = .no
        var smartInsertDeleteType: UITextSmartInsertDeleteType = .no
        var keyboardAppearance: UIKeyboardAppearance = .dark
        var keyboardType: UIKeyboardType = .default

        override var canBecomeFirstResponder: Bool { true }

        /// Zawsze „jest tekst” – inaczej iOS nie przysyłałby kasowania.
        var hasText: Bool { true }

        func insertText(_ text: String) { model?.type(text) }
        func deleteBackward() { model?.press("back") }

        /// Klawiaturę może schować też system.
        override func resignFirstResponder() -> Bool {
            let done = super.resignFirstResponder()
            if done, model?.typing == true { DispatchQueue.main.async { [weak model] in model?.typing = false } }
            return done
        }
    }
}
