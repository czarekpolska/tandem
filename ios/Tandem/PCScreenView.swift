import SwiftUI
import UIKit

/// Stan Ekranu PC: łączy obraz, gesty i klawiaturę z połączeniem do komputera.
@MainActor
final class PCScreenModel: ObservableObject, PCTouchTarget {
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
            client.configure(height: height, monitor: screen.monitor)
        }
    }
    /// Klawiatura iPhone'a jest na ekranie.
    @Published var typing = false
    /// Ctrl, Alt i Shift czekają na następny klawisz albo kliknięcie.
    @Published private(set) var modifiers: Set<String> = []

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
        client.onFrame = { [weak self] in self?.canvas?.show($0) }
        client.onCursor = { [weak self] in self?.canvas?.moveCursor($0, visible: $1, drawn: $2) }
        client.onCursorShape = { [weak self] in
            self?.shape = $0
            self?.canvas?.setShape($0)
        }
        client.onScreen = { [weak self] in
            self?.screen = $0
            self?.canvas?.resize($0.pixels)
        }
        client.onUnauthorized = { [weak self] in
            guard let self else { return }
            self.store.unpairedByPC(token: self.token)
        }
    }

    func start() {
        UIApplication.shared.isIdleTimerDisabled = true
        client.start(height: height)
    }

    func stop() {
        UIApplication.shared.isIdleTimerDisabled = false
        typing = false
        modifiers = []
        client.stop()
        state = .connecting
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
        guard monitor != screen.monitor else { return }
        client.configure(height: height, monitor: monitor)
    }

    // MARK: - Klawisze

    func toggle(_ modifier: String) {
        if modifiers.remove(modifier) == nil { modifiers.insert(modifier) }
    }

    private func takeModifiers() -> [String] {
        defer { if !modifiers.isEmpty { modifiers = [] } }
        return modifiers.sorted()
    }

    func press(_ key: String, with extra: [String] = []) {
        client.send(["cmd": "key", "key": key, "mods": Array(Set(takeModifiers() + extra)).sorted()])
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
        canvas.magnify(factor, around: view === canvas && direct ? point : canvas.cursorPoint)
    }

    func panned(_ dx: CGFloat, _ dy: CGFloat) -> Bool { direct && canvas?.pan(dx, dy) == true }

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
    /// „Wróć” w poziomie: nie obracamy z powrotem, dopóki telefon nie stanie pionowo.
    @State private var stayUpright = false

    private let name: String

    init(pairing: Pairing, store: PairingStore) {
        _model = StateObject(wrappedValue: PCScreenModel(pairing: pairing, store: store))
        name = pairing.pcName
    }

    private var wide: Bool { vertical == .compact }

    var body: some View {
        ZStack {
            Color(hex: 0x0B0B0C).ignoresSafeArea()
            if wide { landscape } else { portrait }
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
        .onAppear {
            model.start()
            allowRotation()
        }
        .onDisappear {
            // Także gdy komputer zakończył parowanie i ekran znika sam.
            model.stop()
            presenter.open = false
            OrientationLock.set(.portrait)
        }
        .onChange(of: scenePhase) { phase in
            if phase == .background { model.stop() }
            if phase == .active { model.start() }
        }
        .onReceive(NotificationCenter.default.publisher(for: UIDevice.orientationDidChangeNotification)) { _ in
            guard stayUpright, UIDevice.current.orientation.isPortrait else { return }
            stayUpright = false
            allowRotation()
        }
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
                PCRoundButton(icon: "chevron.left", hint: ButtonHint(title: "Wróć", detail: "Zamyka ekran komputera.")) { close() }
                Spacer(minLength: 0)
                PCScreenTitle(model: model, name: name)
                Spacer(minLength: 0)
                PCRoundButton(icon: "viewfinder", hint: ButtonHint(title: "Pełny ekran", detail: "Obraz na cały telefon, w poziomie.")) { openWide() }
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 8)

            GeometryReader { proxy in
                PCScreenImage(model: model, fillsWidth: false)
                    .frame(width: proxy.size.width, height: proxy.size.height)
            }
            // Monitor ustawiony pionowo nie może zabrać całego ekranu, stąd najmniejsza proporcja.
            .aspectRatio(max(model.screen.pixels.width / max(model.screen.pixels.height, 1), 0.95), contentMode: .fit)
            .layoutPriority(1)

            VStack(spacing: 12) {
                if let warning = model.warning { PCWarning(text: warning) }
                if !model.typing { PCModePicker(model: model) }
                if model.direct { touchHelp } else { PCTrackpad(model: model) }
                if model.typing { PCKeyStrip(model: model) } else { PCKeyRow(model: model) }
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
                PCScreenImage(model: model, fillsWidth: model.typing)
                    .overlay(alignment: .top) {
                        if let warning = model.warning { PCWarning(text: warning).padding(10) }
                    }
                if !model.typing {
                    PCSideBar(items: [
                        .init(icon: "keyboard", hint: ButtonHint(title: "Klawiatura", detail: "Pisanie na komputerze z klawiatury iPhone'a.")) { model.typing = true },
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

    var body: some View {
        ZStack {
            PCCanvas(model: model, fillsWidth: fillsWidth)
                .opacity(model.state == .live ? 1 : 0.15)
            if model.state != .live {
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
            .background(pressed ? PCColors.key : Color.clear)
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
            model.direct = direct
        } label: {
            Label(title, systemImage: icon)
                .font(.subheadline.weight(.semibold))
                .foregroundStyle(selected ? Color(hex: 0x171717) : PCColors.ink)
                .frame(maxWidth: .infinity)
                .frame(height: 36)
                .background(selected ? PCColors.ink : Color.clear, in: Capsule())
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

/// Najważniejsze klawisze pod gładzikiem. Ctrl i Alt czekają na następny klawisz albo kliknięcie.
private struct PCKeyRow: View {
    @ObservedObject var model: PCScreenModel

    var body: some View {
        HStack(spacing: 6) {
            PCKey(title: "Esc", label: "Escape") { model.press("esc") }
            PCKey(title: "Tab", label: "Tab") { model.press("tab") }
            PCKey(title: "Ctrl", on: model.modifiers.contains("ctrl"), label: "Control") { model.toggle("ctrl") }
            PCKey(title: "Alt", on: model.modifiers.contains("alt"), label: "Alt") { model.toggle("alt") }
            PCKey(icon: "square.grid.2x2.fill", label: "Windows") { model.press("win") }
            PCKey(icon: "keyboard", label: "Klawiatura") { model.typing = true }
        }
    }
}

/// Pasek nad klawiaturą iPhone'a: klawisze, których na niej nie ma. Przesuwa się w bok.
private struct PCKeyStrip: View {
    @ObservedObject var model: PCScreenModel

    var body: some View {
        HStack(spacing: 6) {
            PCKey(icon: "keyboard.chevron.compact.down", width: 44, label: "Schowaj klawiaturę") { model.typing = false }
            ScrollView(.horizontal, showsIndicators: false) {
                HStack(spacing: 6) {
                    PCKey(title: "Esc", width: 44, label: "Escape") { model.press("esc") }
                    PCKey(title: "Tab", width: 44, label: "Tab") { model.press("tab") }
                    PCKey(title: "Ctrl", on: model.modifiers.contains("ctrl"), width: 44, label: "Control") { model.toggle("ctrl") }
                    PCKey(title: "Alt", on: model.modifiers.contains("alt"), width: 44, label: "Alt") { model.toggle("alt") }
                    PCKey(title: "Shift", on: model.modifiers.contains("shift"), width: 48, label: "Shift") { model.toggle("shift") }
                    PCKey(icon: "square.grid.2x2.fill", width: 44, label: "Windows") { model.press("win") }
                    Group {
                        PCKey(icon: "arrow.left", width: 44, label: "Strzałka w lewo") { model.press("left") }
                        PCKey(icon: "arrow.up", width: 44, label: "Strzałka w górę") { model.press("up") }
                        PCKey(icon: "arrow.down", width: 44, label: "Strzałka w dół") { model.press("down") }
                        PCKey(icon: "arrow.right", width: 44, label: "Strzałka w prawo") { model.press("right") }
                        PCKey(title: "Del", width: 44, label: "Delete") { model.press("delete") }
                    }
                    .repeatsWhenHeld()
                    Group {
                        PCKey(title: "Home", width: 52, label: "Home") { model.press("home") }
                        PCKey(title: "End", width: 44, label: "End") { model.press("end") }
                        PCKey(title: "PgUp", width: 52, label: "Page Up") { model.press("pgup") }
                        PCKey(title: "PgDn", width: 52, label: "Page Down") { model.press("pgdn") }
                        PCKey(title: "Alt+Tab", width: 70, label: "Poprzednie okno") { model.press("tab", with: ["alt"]) }
                        PCKey(title: "Pulpit", width: 60, label: "Pokaż pulpit") { model.press("d", with: ["win"]) }
                    }
                    ForEach(1..<13) { number in
                        PCKey(title: "F\(number)", width: 44, label: "F\(number)") { model.press("f\(number)") }
                    }
                }
            }
            .clipShape(RoundedRectangle(cornerRadius: 12, style: .continuous))
        }
    }
}

private extension View {
    /// Przytrzymana strzałka powtarza się jak na zwykłej klawiaturze (od iOS 17).
    @ViewBuilder
    func repeatsWhenHeld() -> some View {
        if #available(iOS 17.0, *) { buttonRepeatBehavior(.enabled) } else { self }
    }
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
        // Poza odświeżaniem SwiftUI – zmiana klawiatury od razu zmienia układ.
        DispatchQueue.main.async {
            if wanted, !view.isFirstResponder { view.becomeFirstResponder() }
            if !wanted, view.isFirstResponder { view.resignFirstResponder() }
        }
    }

    final class KeyView: UIView, UIKeyInput {
        weak var model: PCScreenModel?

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
