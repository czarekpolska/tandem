import AVFoundation
import SwiftUI
import UIKit

/// Stan ekranu kamery (wątek główny).
@MainActor
final class CameraModel: ObservableObject {
    @Published var state: CameraStreamer.State = .connecting
    @Published var stats = CameraStreamer.Stats()
    @Published var dimmed = false

    let streamer: CameraStreamer
    private var lastTouch = Date()
    private var savedBrightness: CGFloat?
    private var dimTask: Task<Void, Never>?
    private var orientationObserver: NSObjectProtocol?

    init(pairing: Pairing) {
        streamer = CameraStreamer(pairing: pairing)
        streamer.onState = { [weak self] state in self?.state = state }
        streamer.onStats = { [weak self] stats in self?.stats = stats }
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
                CameraPreview(session: model.streamer.session)
                    .ignoresSafeArea()
                    .opacity(model.state == .live ? 1 : 0)

                VStack(spacing: 16) {
                    Spacer()
                    if model.state != .live { WaitingInfo(state: model.state) }
                    Spacer()
                    StatusPill(state: model.state, stats: model.stats)
                    Text("Połóż telefon poziomo – obraz w Tandem Camera jest panoramiczny (16:9).")
                        .font(.footnote)
                        .foregroundStyle(.white.opacity(0.6))
                        .multilineTextAlignment(.center)
                        .padding(.horizontal, 32)
                }
                .padding(.bottom, 24)
            } else {
                DimmedView(state: model.state)
            }
        }
        .contentShape(Rectangle())
        .onTapGesture { model.touched() }
        .navigationTitle("Kamera")
        .navigationBarTitleDisplayMode(.inline)
        .toolbar(model.dimmed ? .hidden : .visible, for: .navigationBar)
        .statusBarHidden(model.dimmed)
        .preferredColorScheme(.dark)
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
                    LinearGradient(colors: [.indigo, .purple], startPoint: .topLeading, endPoint: .bottomTrailing)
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
            return String(format: "NA ŻYWO · 1080p · %.0f kl/s · %.1f Mb/s", stats.fps, stats.megabits)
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
private struct CameraPreview: UIViewRepresentable {
    let session: AVCaptureSession

    final class PreviewView: UIView {
        override class var layerClass: AnyClass { AVCaptureVideoPreviewLayer.self }
        var previewLayer: AVCaptureVideoPreviewLayer { layer as! AVCaptureVideoPreviewLayer }
    }

    func makeUIView(context: Context) -> PreviewView {
        let view = PreviewView()
        view.previewLayer.session = session
        view.previewLayer.videoGravity = .resizeAspect
        view.backgroundColor = .black
        return view
    }

    func updateUIView(_ uiView: PreviewView, context: Context) {}
}
