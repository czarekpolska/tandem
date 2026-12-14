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
            Task { @MainActor in self?.streamer.updateOrientation(UIDevice.current.orientation) }
        }
        streamer.updateOrientation(UIDevice.current.orientation)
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

    /// Stuknięcie: pokaż podgląd na 5 s.
    func touched() {
        lastTouch = Date()
        undim()
    }

    /// Po 5 s bez dotyku: czarny ekran i minimalna jasność (OLED – prawie zero prądu na ekran).
    private func dimIfIdle() {
        guard !dimmed, Date().timeIntervalSince(lastTouch) > 5 else { return }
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

                VStack(spacing: 14) {
                    StatusPill(state: model.state, stats: model.stats)
                        .padding(.top, 8)
                    Spacer()
                    if model.state != .live { WaitingInfo(state: model.state) }
                    Spacer()
                    CameraControls(model: model)
                }
                .padding(.bottom, 16)
            } else {
                DimmedView(state: model.state)
            }
        }
        .contentShape(Rectangle())
        .simultaneousGesture(TapGesture().onEnded { model.touched() })
        .navigationTitle("Kamera")
        .navigationBarTitleDisplayMode(.inline)
        .toolbar {
            ToolbarItem(placement: .navigationBarTrailing) {
                FormatMenu(model: model)
            }
        }
        .toolbar(model.dimmed ? .hidden : .visible, for: .navigationBar)
        // Kamera jest zakładką – po wygaszeniu znika też pasek zakładek (czarny ekran OLED).
        .toolbar(model.dimmed ? .hidden : .visible, for: .tabBar)
        .toolbarColorScheme(.dark, for: .navigationBar, .tabBar)
        .statusBarHidden(model.dimmed)
        .environment(\.colorScheme, .dark)
        .animation(.easeInOut(duration: 0.4), value: model.dimmed)
        .onAppear { model.appear() }
        .onDisappear { model.disappear() }
        .onChange(of: scenePhase) { phase in
            // W tle iOS i tak wyłącza aparat – rozłączamy się i wracamy po powrocie.
            if phase == .background { model.streamer.stop() }
            if phase == .active { model.streamer.start(); model.touched() }
        }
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
    let stats: CameraStreamer.Stats

    var body: some View {
        HStack(spacing: 8) {
            Circle()
                .fill(color)
                .frame(width: 8, height: 8)
            Text(text)
                .font(.footnote.weight(.semibold).monospacedDigit())
            if stats.hot && state == .live {
                Image(systemName: "thermometer.sun.fill")
                    .foregroundStyle(.orange)
            }
        }
        .foregroundStyle(.white)
        .padding(.horizontal, 14)
        .padding(.vertical, 8)
        .background(.ultraThinMaterial, in: Capsule())
    }

    private var color: Color {
        switch state {
        case .live: return .red
        case .waiting: return .green
        case .connecting: return .yellow
        case .failed: return .orange
        }
    }

    private var text: String {
        switch state {
        case .live:
            let size = stats.height > 0 ? "\(stats.height)p" : "HD"
            return "NA ŻYWO · \(size) · " + String(format: "%.0f kl/s · %.1f Mb/s", stats.fps, stats.megabits)
        case .waiting: return "Połączono · czeka na aplikację na PC"
        case .connecting: return "Łączenie…"
        case .failed: return "Ponawiam połączenie…"
        }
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

/// Menu w pasku: to samo, co na stronie Kamera w oknie Tandem na PC.
private struct FormatMenu: View {
    @ObservedObject var model: CameraModel

    var body: some View {
        Menu {
            Picker("Rozdzielczość", selection: Binding(
                get: { model.settings.resolution },
                set: { value in model.change { $0.resolution = value } }
            )) {
                ForEach(CameraResolution.allCases) { Text($0.label).tag($0) }
            }
            Picker("Klatki na sekundę", selection: Binding(
                get: { model.settings.fps },
                set: { value in model.change { $0.fps = value } }
            )) {
                ForEach(CameraSettings.fpsChoices, id: \.self) { fps in
                    Text(fps == 0 ? "Auto" : "\(fps) kl/s").tag(fps)
                }
            }
            Picker("Jakość", selection: Binding(
                get: { model.settings.quality },
                set: { value in model.change { $0.quality = value } }
            )) {
                ForEach(CameraQuality.allCases) { Text($0.label).tag($0) }
            }
        } label: {
            Text(label)
                .font(.footnote.weight(.semibold).monospacedDigit())
                .padding(.horizontal, 10)
                .padding(.vertical, 5)
                .background(.ultraThinMaterial, in: Capsule())
        }
    }

    private var label: String {
        let res = model.settings.resolution == .auto ? "Auto" : model.settings.resolution.label
        let fps = model.settings.fps == 0 ? "" : " · \(model.settings.fps)"
        return res + fps
    }
}

// MARK: - Sterowanie kamerą

private struct CameraControls: View {
    @ObservedObject var model: CameraModel
    @State private var panel: Panel?

    enum Panel { case exposure, torch }

    var body: some View {
        VStack(spacing: 14) {
            if let panel {
                SliderPanel(panel: panel, model: model)
                    .transition(.move(edge: .bottom).combined(with: .opacity))
            }

            LensPicker(model: model)

            HStack(spacing: 14) {
                RoundButton(icon: model.settings.locked ? "lock.fill" : "lock.open.fill",
                            active: model.settings.locked,
                            label: "Blokada") {
                    model.change { $0.locked.toggle() }
                }
                RoundButton(icon: "sun.max.fill",
                            active: panel == .exposure || abs(model.settings.exposureBias) > 0.05,
                            label: "Jasność") {
                    toggle(.exposure)
                }
                if model.info?.hasTorch ?? (model.settings.lens != .front) {
                    RoundButton(icon: model.settings.torch > 0.01 ? "flashlight.on.fill" : "flashlight.off.fill",
                                active: panel == .torch || model.settings.torch > 0.01,
                                label: "Światło") {
                        toggle(.torch)
                    }
                }
                RoundButton(icon: "arrow.left.and.right.righttriangle.left.righttriangle.right",
                            active: model.settings.mirrored,
                            label: "Lustro") {
                    model.change { $0.mirrored.toggle() }
                }
                RoundButton(icon: "hand.raised.fill",
                            active: model.settings.stabilization,
                            label: "Stabiliz.") {
                    model.change { $0.stabilization.toggle() }
                }
                RoundButton(icon: "wand.and.stars", active: false, label: "Efekty") {
                    model.touched()
                    model.streamer.showSystemEffects()
                }
            }
        }
        .padding(.horizontal, 12)
        .animation(.spring(response: 0.35, dampingFraction: 0.85), value: panel)
    }

    private func toggle(_ value: Panel) {
        model.touched()
        panel = panel == value ? nil : value
    }
}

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
                        .frame(minWidth: 44, minHeight: 36)
                        .padding(.horizontal, 4)
                        .background(Circle().fill(.black.opacity(selected ? 0.55 : 0.3))
                            .frame(width: selected ? 42 : 34, height: selected ? 42 : 34))
                }
                .buttonStyle(.plain)
            }
        }
        .padding(6)
        .background(.ultraThinMaterial, in: Capsule())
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

private struct RoundButton: View {
    let icon: String
    let active: Bool
    let label: String
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            VStack(spacing: 4) {
                Image(systemName: icon)
                    .font(.system(size: 17, weight: .semibold))
                    .foregroundStyle(.white)
                    .frame(width: 44, height: 44)
                    .background(Circle().fill(active ? AnyShapeStyle(Color(hex: 0x5B54EA)) : AnyShapeStyle(Material.ultraThinMaterial)))
                Text(label)
                    .font(.system(size: 10, weight: .medium))
                    .foregroundStyle(.white.opacity(0.75))
                    .lineLimit(1)
                    .fixedSize()
            }
        }
        .buttonStyle(.plain)
    }
}

/// Suwak jasności (EV) albo mocy latarki.
private struct SliderPanel: View {
    let panel: CameraControls.Panel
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
            }
            Image(systemName: panel == .exposure ? "sun.max.fill" : "flashlight.on.fill")
        }
        .foregroundStyle(.white)
        .tint(Theme.accentOnDark)
        .padding(.horizontal, 16)
        .padding(.vertical, 10)
        .background(.ultraThinMaterial, in: Capsule())
    }
}
