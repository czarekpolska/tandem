import AVFoundation
import UIKit
import VideoToolbox

/// iPhone jako kamera dla PC.
///
/// Aparat (1080p, NV12) → sprzętowy koder H.264 (VideoToolbox, tryb niskiego opóźnienia)
/// → WebSocket do Tandem na PC (/api/camera) → "Tandem Camera" w Windowsie.
///
/// Oszczędzanie baterii:
///  - aparat i koder pracują tylko, gdy PC przyśle "start" (jakaś aplikacja używa kamery),
///  - tylko sprzęt (bez obróbki obrazu na CPU), format sensora dopasowany do 1080p,
///  - przy nagrzaniu telefonu: mniej klatek i niższy bitrate.
///
/// Protokół (musi zgadzać się z CameraLink.cs na PC):
///  telefon → PC: [1 B typ=1][1 B flagi: 1=kluczowa][8 B czas w 100 ns, LE][H.264 Annex-B]
///                {"type":"state","settings":{…},"info":{…},"stats":{…}} – stan aparatu dla okna PC
///  PC → telefon: {"cmd":"start"|"stop"|"keyframe"}
///                {"cmd":"set","settings":{…}} – ustawienia zmienione w oknie PC
///                {"cmd":"focus","x":0…1,"y":0…1} – ostrość w punkcie obrazu (kliknięcie w podgląd na PC)
///                {"cmd":"consumer","width":…,"height":…,"fps":…} – format wybrany przez aplikację na PC
final class CameraStreamer: NSObject, AVCaptureVideoDataOutputSampleBufferDelegate {
    enum State: Equatable {
        case connecting
        case waiting      // połączono z PC, aparat śpi
        case live         // nadaje
        case failed(String)
    }

    struct Stats: Equatable {
        var fps: Double = 0
        var megabits: Double = 0
        var targetMegabits: Double = 0
        var hot = false
        var width = 0
        var height = 0
    }

    /// Wywoływane na wątku głównym.
    var onState: ((State) -> Void)?
    var onStats: ((Stats) -> Void)?

    let session = AVCaptureSession()

    private let pairing: Pairing
    private let sessionQueue = DispatchQueue(label: "tandem.camera.session")
    private let videoQueue = DispatchQueue(label: "tandem.camera.video")
    private let netQueue = DispatchQueue(label: "tandem.camera.net")
    private let urlSession = TLSPin.session(.default)
    private let videoOutput = AVCaptureVideoDataOutput()
    private var device: AVCaptureDevice?
    private var activeLens: CameraLens = .wide
    private var videoOrientation: AVCaptureVideoOrientation = .landscapeRight
    /// sessionQueue
    private var settings = CameraSettings.load()

    /// Wywoływane na wątku głównym.
    var onDeviceInfo: ((DeviceInfo) -> Void)?
    var onSettingsChanged: ((CameraSettings) -> Void)?

    /// Ustawienia zapisane (do pokazania w interfejsie przed włączeniem aparatu).
    var initialSettings: CameraSettings { CameraSettings.load() }

    // sessionQueue
    private var configured = false
    private var captureWanted = false
    /// Format wybrany przez aplikację na PC (0 = nieznany) – dla trybu "Auto".
    private var consumerHeight = 0
    private var consumerFps = 0
    /// Ograniczenie klatek, gdy telefon się grzeje.
    private var thermalFpsCap = 60

    // videoQueue (koder)
    private var encoder: VTCompressionSession?
    private var encoderSize = (width: Int32(0), height: Int32(0))
    private var forceKeyframe = true
    /// Podgląd tylko na iPhonie – klatek nie kodujemy.
    private var previewOnly = false
    private var bitrate = 10_000_000
    private var maxBitrate = 12_000_000
    private var fps: Int32 = 30
    private var quality: CameraQuality = .high
    private var lastCongestion = Date.distantPast
    private var lastRaise = Date()

    // netQueue
    private var socket: URLSessionWebSocketTask?
    private var connected = false
    private var stopped = true
    private var ipIndex = 0
    private var socketIP: String?
    private var inFlight = 0
    private var awaitingKeyframe = true
    private var sentFrames = 0
    private var sentBytes = 0
    private var statsStart = Date()

    // Ostatni stan dla okna PC (z różnych kolejek – pod blokadą).
    private let snapshotLock = NSLock()
    private var snapSettings = CameraSettings.load()
    private var snapInfo = InfoPayload()
    private var snapStats = StatsPayload()

    private var state: State = .connecting {
        didSet {
            guard state != oldValue else { return }
            let s = state
            DispatchQueue.main.async { self.onState?(s) }
            if s != .live {
                snapshotLock.lock(); snapStats.live = false; snapshotLock.unlock()
                sendState()
            }
        }
    }

    init(pairing: Pairing) {
        self.pairing = pairing
        super.init()
        snapInfo.lenses = lensPayloads // okno PC zna obiektywy, zanim aparat się włączy
        NotificationCenter.default.addObserver(self, selector: #selector(thermalChanged),
                                               name: ProcessInfo.thermalStateDidChangeNotification, object: nil)
        NotificationCenter.default.addObserver(self, selector: #selector(routeChanged),
                                               name: CableMonitor.routeChanged, object: nil)
    }

    deinit {
        NotificationCenter.default.removeObserver(self)
    }

    // MARK: - Start / stop

    /// Łączy się z PC (aparat ruszy dopiero na sygnał "start").
    func start() {
        netQueue.async {
            guard self.stopped else { return }
            self.stopped = false
            self.ipIndex = 0
            self.connect()
        }
        thermalChanged()
    }

    /// Rozłącza i wyłącza aparat (wyjście z ekranu kamery / aplikacja w tle).
    func stop() {
        netQueue.async {
            self.stopped = true
            self.connected = false
            self.socket?.cancel(with: .goingAway, reason: nil)
            self.socket = nil
        }
        setCapture(false)
        videoQueue.async {
            self.previewOnly = false
            if let encoder = self.encoder {
                VTCompressionSessionInvalidate(encoder)
                self.encoder = nil
            }
        }
    }

    /// Podgląd tylko na iPhonie, gdy PC nie potrzebuje obrazu: aparat działa, ale klatki nigdzie nie idą.
    func setLocalPreview(_ on: Bool) {
        netQueue.async {
            guard self.state == .waiting else { return } // w międzyczasie PC sam poprosił o obraz
            self.videoQueue.async { self.previewOnly = on }
            self.setCapture(on)
        }
    }

    /// Obrót obrazu zgodnie z tym, jak telefon leży (aplikacja ma interfejs tylko pionowy).
    func updateOrientation(_ orientation: UIDeviceOrientation) {
        let video: AVCaptureVideoOrientation
        switch orientation {
        case .landscapeLeft: video = .landscapeRight
        case .landscapeRight: video = .landscapeLeft
        default: return // w pionie zostaje ostatni poziomy układ (Tandem Camera jest 16:9)
        }
        sessionQueue.async {
            self.videoOrientation = video
            if let connection = self.videoOutput.connection(with: .video),
               connection.isVideoOrientationSupported,
               connection.videoOrientation != video {
                connection.videoOrientation = video
            }
        }
    }

    // MARK: - Połączenie z PC

    /// Kabel podłączony albo odłączony: przełączamy obraz na najlepszą drogę (aparat działa dalej, PC przyśle „start”).
    @objc private func routeChanged() {
        netQueue.async {
            guard !self.stopped, let best = self.pairing.candidateIPs.first else { return }
            if self.connected && self.socketIP == best { return }
            self.socket?.cancel(with: .goingAway, reason: nil)
            self.socket = nil
            self.ipIndex = 0
            self.connect()
        }
    }

    private func connect() {
        guard !stopped else { return }
        let ips = pairing.candidateIPs
        guard !ips.isEmpty, let url = pairing.url(ip: ips[ipIndex % ips.count], path: "/api/camera", websocket: true) else {
            state = .failed("Brak adresu komputera")
            return
        }
        state = .connecting
        var request = URLRequest(url: url)
        request.setValue(pairing.token, forHTTPHeaderField: PCClient.tokenHeader)
        request.timeoutInterval = 4
        let task = urlSession.webSocketTask(with: request)
        task.maximumMessageSize = 1 << 20
        socket = task
        socketIP = ips[ipIndex % ips.count]
        connected = false
        inFlight = 0
        awaitingKeyframe = true
        task.resume()
        receive(on: task)
    }

    private func receive(on task: URLSessionWebSocketTask) {
        task.receive { [weak self] result in
            guard let self else { return }
            self.netQueue.async {
                guard task === self.socket else { return }
                switch result {
                case .success(let message):
                    if !self.connected {
                        self.connected = true
                        self.sendState() // okno PC od razu widzi ustawienia i obiektywy
                    }
                    if case .string(let text) = message { self.handleCommand(text) }
                    self.receive(on: task)
                case .failure:
                    self.handleDisconnect()
                }
            }
        }
    }

    private func handleDisconnect() {
        let wasConnected = connected
        socket = nil
        connected = false
        setCapture(false)
        guard !stopped else { return }
        if !wasConnected { ipIndex += 1 }
        let triedAll = ipIndex >= pairing.candidateIPs.count
        if triedAll {
            ipIndex = 0
            state = .failed("Nie widzę komputera. Czy Tandem działa na PC?")
        }
        netQueue.asyncAfter(deadline: .now() + (triedAll ? 3 : 0.3)) {
            guard self.socket == nil else { return } // w międzyczasie połączył się już po kablu
            self.connect()
        }
    }

    private func handleCommand(_ text: String) {
        guard let data = text.data(using: .utf8),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let cmd = json["cmd"] as? String else { return }
        switch cmd {
        case "start":
            state = .live
            setCapture(true)
            videoQueue.async {
                self.previewOnly = false
                self.forceKeyframe = true
            }
        case "stop":
            state = .waiting
            setCapture(false)
        case "keyframe":
            videoQueue.async { self.forceKeyframe = true }
        case "set":
            guard let raw = json["settings"],
                  let data = try? JSONSerialization.data(withJSONObject: raw),
                  var incoming = try? JSONDecoder().decode(CameraSettings.self, from: data) else { return }
            if !CameraLens.available.contains(incoming.lens) { incoming.lens = snapshot().settings.lens }
            update { $0 = incoming }
        case "focus":
            guard let x = (json["x"] as? NSNumber)?.doubleValue, let y = (json["y"] as? NSNumber)?.doubleValue else { return }
            focusFromPC(x: x, y: y)
        case "consumer":
            let height = (json["height"] as? NSNumber)?.intValue ?? 0
            let fps = (json["fps"] as? NSNumber)?.intValue ?? 0
            sessionQueue.async {
                guard height != self.consumerHeight || fps != self.consumerFps else { return }
                self.consumerHeight = height
                self.consumerFps = fps
                if self.configured && (self.settings.resolution == .auto || self.settings.fps == 0) { self.applyFormat() }
            }
        default:
            break
        }
    }

    // MARK: - Stan dla okna PC

    struct LensPayload: Encodable { var id: String; var label: String }
    struct InfoPayload: Encodable {
        var lenses: [LensPayload] = []
        var maxZoom: Double = 1
        var hasTorch = false
        var minBias: Double = -2
        var maxBias: Double = 2
    }
    struct StatsPayload: Encodable {
        var live = false
        var fps: Double = 0
        var megabits: Double = 0
        var width = 0
        var height = 0
        var hot = false
    }
    private struct StateMessage: Encodable {
        var type = "state"
        var settings: CameraSettings
        var info: InfoPayload
        var stats: StatsPayload
    }

    private func snapshot() -> StateMessage {
        snapshotLock.lock()
        defer { snapshotLock.unlock() }
        return StateMessage(settings: snapSettings, info: snapInfo, stats: snapStats)
    }

    /// Wysyła aktualny stan na PC (z dowolnej kolejki).
    private func sendState() {
        guard let data = try? JSONEncoder().encode(snapshot()),
              let text = String(data: data, encoding: .utf8) else { return }
        netQueue.async {
            guard let socket = self.socket, self.connected, !self.stopped else { return }
            socket.send(.string(text)) { _ in }
        }
    }

    /// Ustawienia się zmieniły (sessionQueue): zapis, okno PC i interfejs telefonu.
    private func publishSettings() {
        let settings = self.settings
        snapshotLock.lock(); snapSettings = settings; snapshotLock.unlock()
        sendState()
        DispatchQueue.main.async { self.onSettingsChanged?(settings) }
    }

    // MARK: - Aparat

    private func setCapture(_ on: Bool) {
        sessionQueue.async {
            self.captureWanted = on
            if on {
                self.configureIfNeeded()
                if !self.session.isRunning {
                    self.session.startRunning()
                    self.applyDeviceSettings() // latarka gaśnie razem z sesją
                }
            } else if self.session.isRunning {
                self.session.stopRunning()
            }
        }
    }

    private func configureIfNeeded() {
        guard !configured else { return }
        session.beginConfiguration()
        defer { session.commitConfiguration() }

        if session.canSetSessionPreset(.inputPriority) { session.sessionPreset = .inputPriority }
        guard attachInput(for: settings.lens) || attachInput(for: .wide) else {
            state = .failed("Nie mogę włączyć aparatu")
            return
        }

        videoOutput.videoSettings = [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
        ]
        videoOutput.alwaysDiscardsLateVideoFrames = true
        videoOutput.setSampleBufferDelegate(self, queue: videoQueue)
        guard session.canAddOutput(videoOutput) else { return }
        session.addOutput(videoOutput)

        configured = true
        applyFormat()
        applyConnectionSettings()
        applyDeviceSettings()
    }

    /// Podpina obiektyw (w trakcie beginConfiguration/commitConfiguration).
    private func attachInput(for lens: CameraLens) -> Bool {
        guard let device = lens.captureDevice, let input = try? AVCaptureDeviceInput(device: device) else { return false }
        if let current = session.inputs.first { session.removeInput(current) }
        guard session.canAddInput(input) else { return false }
        session.addInput(input)
        self.device = device
        activeLens = lens
        reportDeviceInfo()
        return true
    }

    /// Orientacja, lustro i stabilizacja strumienia wysyłanego na PC.
    private func applyConnectionSettings() {
        guard let connection = videoOutput.connection(with: .video) else { return }
        if connection.isVideoOrientationSupported { connection.videoOrientation = videoOrientation }
        if connection.isVideoMirroringSupported {
            connection.automaticallyAdjustsVideoMirroring = false
            connection.isVideoMirrored = settings.mirrored
        }
        if connection.isVideoStabilizationSupported {
            // Stabilizacja dodaje opóźnienie – domyślnie wyłączona.
            connection.preferredVideoStabilizationMode = settings.stabilization ? .standard : .off
        }
    }

    /// Największy zoom w obrębie wybranego obiektywu.
    private func maxZoom(of device: AVCaptureDevice) -> Double {
        max(1, min(Double(device.maxAvailableVideoZoomFactor) / activeLens.start, 10))
    }

    /// Zoom obiektywu przeliczony na wspólny aparat (urządzenie musi być zablokowane do zmian). Bez tego wspólny
    /// aparat stałby na zoomie 1, czyli na obiektywie ultraszerokim.
    private func applyZoom(to device: AVCaptureDevice, smoothly: Bool = false) {
        let factor = CGFloat(activeLens.start * min(max(settings.zoom, 1), maxZoom(of: device)))
        if smoothly, session.isRunning {
            device.ramp(toVideoZoomFactor: factor, withRate: 7)
        } else if abs(device.videoZoomFactor - factor) > 0.001 || device.isRampingVideoZoom {
            device.videoZoomFactor = factor
        }
    }

    /// Zoom, ostrość/ekspozycja (blokada), jasność i latarka.
    private func applyDeviceSettings(smoothZoom: Bool = false) {
        guard let device, (try? device.lockForConfiguration()) != nil else { return }
        defer { device.unlockForConfiguration() }

        applyZoom(to: device, smoothly: smoothZoom)

        if settings.locked {
            if device.isFocusModeSupported(.locked) { device.focusMode = .locked }
            if device.isExposureModeSupported(.locked) { device.exposureMode = .locked }
            if device.isWhiteBalanceModeSupported(.locked) { device.whiteBalanceMode = .locked }
        } else {
            if device.isFocusModeSupported(.continuousAutoFocus) { device.focusMode = .continuousAutoFocus }
            if device.isExposureModeSupported(.continuousAutoExposure) { device.exposureMode = .continuousAutoExposure }
            if device.isWhiteBalanceModeSupported(.continuousAutoWhiteBalance) { device.whiteBalanceMode = .continuousAutoWhiteBalance }
        }

        let bias = Float(min(max(settings.exposureBias, Double(device.minExposureTargetBias)), Double(device.maxExposureTargetBias)))
        device.setExposureTargetBias(bias, completionHandler: nil)

        if device.hasTorch {
            if settings.torch > 0.01, session.isRunning, device.isTorchModeSupported(.on) {
                try? device.setTorchModeOn(level: Float(min(max(settings.torch, 0.05), 1)))
            } else if device.torchMode != .off {
                device.torchMode = .off
            }
        }
    }

    private lazy var lensPayloads: [LensPayload] = CameraLens.available.map { LensPayload(id: $0.rawValue, label: $0.label) }

    private func reportDeviceInfo() {
        guard let device else { return }
        let info = DeviceInfo(lens: activeLens,
                              maxZoom: maxZoom(of: device),
                              hasTorch: device.hasTorch,
                              minBias: Double(device.minExposureTargetBias),
                              maxBias: Double(device.maxExposureTargetBias))
        let payload = InfoPayload(lenses: lensPayloads, maxZoom: info.maxZoom, hasTorch: info.hasTorch,
                                  minBias: info.minBias, maxBias: info.maxBias)
        snapshotLock.lock(); snapInfo = payload; snapshotLock.unlock()
        sendState()
        DispatchQueue.main.async { self.onDeviceInfo?(info) }
    }

    // MARK: - Sterowanie z interfejsu (wątek główny)

    struct DeviceInfo: Equatable {
        var lens: CameraLens
        var maxZoom: Double
        var hasTorch: Bool
        var minBias: Double
        var maxBias: Double
    }

    /// Zmiana ustawień: zapisuje je i od razu stosuje (albo przy następnym włączeniu aparatu).
    func update(_ change: @escaping (inout CameraSettings) -> Void) {
        sessionQueue.async {
            let old = self.settings
            change(&self.settings)
            let new = self.settings
            guard new != old else { return }
            new.save()
            guard self.configured else {
                self.publishSettings()
                return
            }

            // Inny obiektyw tego samego (wspólnego) aparatu: obraz leci dalej, zmienia się tylko zoom.
            let sameCamera = new.lens != old.lens && self.device != nil && new.lens.captureDevice == self.device
            if sameCamera {
                self.activeLens = new.lens
                self.reportDeviceInfo()
            } else if new.lens != old.lens {
                self.session.beginConfiguration()
                if !self.attachInput(for: new.lens) { _ = self.attachInput(for: old.lens) }
                self.session.commitConfiguration()
                self.applyFormat()
                self.applyConnectionSettings()
                self.applyDeviceSettings()
                self.publishSettings()
                self.videoQueue.async { self.forceKeyframe = true }
                return
            }
            if new.resolution != old.resolution || new.fps != old.fps || new.quality != old.quality {
                self.applyFormat()
            }
            if new.mirrored != old.mirrored || new.stabilization != old.stabilization || new.resolution != old.resolution {
                self.applyConnectionSettings()
            }
            // Wybrany przycisk obiektywu (zoom od początku) – płynny dojazd; przy szczypaniu zoom idzie prosto za palcami.
            let jump = abs(old.lens.magnification * old.zoom / new.lens.magnification - 1) > 0.1
            self.applyDeviceSettings(smoothZoom: new.zoom == 1 && jump)
            self.publishSettings()
        }
    }

    /// Kliknięcie w podgląd na PC: punkt obrazu (0…1, po obrocie i lustrze) → punkt sensora.
    private func focusFromPC(x: Double, y: Double) {
        sessionQueue.async {
            guard self.configured, self.session.isRunning else { return }
            self.videoQueue.async {
                let w = Double(self.encoderSize.width), h = Double(self.encoderSize.height)
                guard w > 0, h > 0 else { return }
                self.sessionQueue.async {
                    let rect = CGRect(x: x * w, y: y * h, width: 1, height: 1)
                    let p = self.videoOutput.metadataOutputRectConverted(fromOutputRect: rect).origin
                    let point = CGPoint(x: min(max(p.x, 0), 1), y: min(max(p.y, 0), 1))
                    self.focus(at: point)
                }
            }
        }
    }

    /// Ostrość i ekspozycja w punkcie (współrzędne aparatu 0…1). Odblokowuje blokadę.
    func focus(at point: CGPoint) {
        sessionQueue.async {
            guard let device = self.device, (try? device.lockForConfiguration()) != nil else { return }
            defer { device.unlockForConfiguration() }
            if device.isFocusPointOfInterestSupported, device.isFocusModeSupported(.autoFocus) {
                device.focusPointOfInterest = point
                device.focusMode = .autoFocus
            }
            if device.isExposurePointOfInterestSupported, device.isExposureModeSupported(.autoExpose) {
                device.exposurePointOfInterest = point
                device.exposureMode = .autoExpose
            }
            if self.settings.locked {
                self.settings.locked = false
                self.settings.save()
                self.publishSettings()
            }
        }
    }

    /// Systemowe efekty wideo iOS (Portret, Oświetlenie studyjne) z Centrum sterowania.
    func showSystemEffects() {
        if #available(iOS 15.0, *) {
            AVCaptureDevice.showSystemUserInterface(.videoEffects)
        }
    }

    // MARK: - Format: rozdzielczość i klatki

    /// Docelowy format: z ustawień, a w trybie "Auto" – taki, jaki wybrała aplikacja na PC.
    private func targetFormat() -> (width: Int32, height: Int32, fps: Int) {
        let height: Int32
        switch settings.resolution {
        case .p720: height = 720
        case .p1080: height = 1080
        case .auto: height = (consumerHeight > 0 && consumerHeight <= 720) ? 720 : 1080
        }
        var fps = settings.fps > 0 ? settings.fps : (consumerFps > 0 ? consumerFps : 30)
        fps = max(15, min(fps, thermalFpsCap, 60))
        return (height == 720 ? 1280 : 1920, height, fps)
    }

    /// Wybiera format aparatu (sessionQueue): dokładny rozmiar, wymagane klatki, najlepiej "binned"
    /// (sensor łączy piksele – mniej prądu i ciepła). Bez dokładnego formatu – preset sesji.
    private func applyFormat() {
        guard let device else { return }
        let target = targetFormat()
        let videoRange = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        func maxRate(_ f: AVCaptureDevice.Format) -> Double {
            f.videoSupportedFrameRateRanges.map { $0.maxFrameRate }.max() ?? 0
        }
        let sized = device.formats.filter { f in
            let d = CMVideoFormatDescriptionGetDimensions(f.formatDescription)
            return d.width == target.width && d.height == target.height
                && CMFormatDescriptionGetMediaSubType(f.formatDescription) == videoRange
        }
        let fast = sized.filter { maxRate($0) >= Double(target.fps) }
        let chosen = fast.sorted { a, b in
            if a.isVideoBinned != b.isVideoBinned { return a.isVideoBinned }
            return maxRate(a) < maxRate(b)
        }.first ?? sized.max { maxRate($0) < maxRate($1) }

        var actualFps = Int32(target.fps)
        if let chosen, (try? device.lockForConfiguration()) != nil {
            if device.activeFormat != chosen { device.activeFormat = chosen }
            actualFps = Int32(min(Double(target.fps), maxRate(chosen)))
            let duration = CMTime(value: 1, timescale: actualFps)
            device.activeVideoMinFrameDuration = duration
            device.activeVideoMaxFrameDuration = duration
            device.unlockForConfiguration()
        } else {
            let preset: AVCaptureSession.Preset = target.height == 720 ? .hd1280x720 : .hd1920x1080
            session.sessionPreset = session.canSetSessionPreset(preset) ? preset : .high
            let supported = device.activeFormat.videoSupportedFrameRateRanges.contains {
                $0.minFrameRate <= Double(target.fps) && Double(target.fps) <= $0.maxFrameRate
            }
            if supported, (try? device.lockForConfiguration()) != nil {
                device.activeVideoMinFrameDuration = CMTime(value: 1, timescale: actualFps)
                device.activeVideoMaxFrameDuration = CMTime(value: 1, timescale: actualFps)
                device.unlockForConfiguration()
            } else {
                actualFps = 30
            }
        }

        // Zmiana formatu ustawia zoom od nowa.
        if (try? device.lockForConfiguration()) != nil {
            applyZoom(to: device)
            device.unlockForConfiguration()
        }

        let quality = settings.quality
        let height = target.height
        videoQueue.async { self.configureRates(quality: quality, fps: actualFps, height: height) }
        reportDeviceInfo() // zoom maksymalny zależy od formatu
    }

    // MARK: - Ciepło telefonu

    @objc private func thermalChanged() {
        let thermal = ProcessInfo.processInfo.thermalState
        sessionQueue.async {
            let cap: Int
            switch thermal {
            case .critical: cap = 15
            case .serious: cap = 24
            default: cap = 60
            }
            guard cap != self.thermalFpsCap else { return }
            self.thermalFpsCap = cap
            if self.configured { self.applyFormat() }
        }
    }

    /// Bitrate z jakości, rozdzielczości, klatek i temperatury (videoQueue).
    private func configureRates(quality: CameraQuality, fps: Int32, height: Int32) {
        var target = Double(quality.bitrate)
        if height <= 720 { target *= 0.55 }
        if fps > 30 { target *= 1.4 } else if fps < 30 { target *= 0.85 }
        switch ProcessInfo.processInfo.thermalState {
        case .critical: target *= 0.35
        case .serious: target *= 0.6
        default: break
        }
        let qualityChanged = quality != self.quality
        self.quality = quality
        self.fps = fps
        maxBitrate = max(1_500_000, Int(target))
        bitrate = qualityChanged ? maxBitrate : min(bitrate, maxBitrate)
        if let encoder {
            VTSessionSetProperty(encoder, key: kVTCompressionPropertyKey_AverageBitRate, value: bitrate as CFNumber)
            VTSessionSetProperty(encoder, key: kVTCompressionPropertyKey_ExpectedFrameRate, value: fps as CFNumber)
        }
    }

    // MARK: - Kodowanie (videoQueue)

    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer, from connection: AVCaptureConnection) {
        guard !previewOnly, let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }
        let width = Int32(CVPixelBufferGetWidth(pixelBuffer))
        let height = Int32(CVPixelBufferGetHeight(pixelBuffer))
        if encoder == nil || encoderSize.width != width || encoderSize.height != height {
            makeEncoder(width: width, height: height)
        }
        guard let encoder else { return }
        raiseBitrateIfCalm()

        var properties: CFDictionary?
        if forceKeyframe {
            properties = [kVTEncodeFrameOptionKey_ForceKeyFrame as String: true] as CFDictionary
            forceKeyframe = false
        }
        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        VTCompressionSessionEncodeFrame(encoder, imageBuffer: pixelBuffer, presentationTimeStamp: pts,
                                        duration: .invalid, frameProperties: properties,
                                        infoFlagsOut: nil) { [weak self] status, _, encoded in
            guard status == noErr, let encoded, let self else { return }
            self.handleEncoded(encoded)
        }
    }

    private func makeEncoder(width: Int32, height: Int32) {
        if let old = encoder { VTCompressionSessionInvalidate(old) }
        encoder = nil

        var session: VTCompressionSession?
        // Tryb niskiego opóźnienia (sprzętowy koder, bez buforowania klatek).
        let lowLatency = [kVTVideoEncoderSpecification_EnableLowLatencyRateControl as String: true] as CFDictionary
        var status = VTCompressionSessionCreate(allocator: nil, width: width, height: height,
                                                codecType: kCMVideoCodecType_H264,
                                                encoderSpecification: lowLatency, imageBufferAttributes: nil,
                                                compressedDataAllocator: nil, outputCallback: nil, refcon: nil,
                                                compressionSessionOut: &session)
        if status != noErr {
            status = VTCompressionSessionCreate(allocator: nil, width: width, height: height,
                                                codecType: kCMVideoCodecType_H264,
                                                encoderSpecification: nil, imageBufferAttributes: nil,
                                                compressedDataAllocator: nil, outputCallback: nil, refcon: nil,
                                                compressionSessionOut: &session)
        }
        guard status == noErr, let session else {
            state = .failed("Koder wideo nie wystartował (\(status))")
            return
        }

        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_RealTime, value: kCFBooleanTrue)
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_ProfileLevel,
                             value: kVTProfileLevel_H264_ConstrainedHigh_AutoLevel)
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_AllowFrameReordering, value: kCFBooleanFalse)
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_AverageBitRate, value: bitrate as CFNumber)
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_ExpectedFrameRate, value: fps as CFNumber)
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration, value: 2 as CFNumber)
        // Kolory HD – tak samo opisuje je Tandem Camera na PC (BT.709).
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_ColorPrimaries,
                             value: kCMFormatDescriptionColorPrimaries_ITU_R_709_2)
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_TransferFunction,
                             value: kCMFormatDescriptionTransferFunction_ITU_R_709_2)
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_YCbCrMatrix,
                             value: kCMFormatDescriptionYCbCrMatrix_ITU_R_709_2)
        VTCompressionSessionPrepareToEncodeFrames(session)

        encoder = session
        encoderSize = (width, height)
        forceKeyframe = true
    }

    /// Wi-Fi nie nadąża → niższy bitrate (płynność ważniejsza niż ostrość).
    private func lowerBitrate() {
        lastCongestion = Date()
        bitrate = max(1_500_000, Int(Double(bitrate) * 0.7))
        if let encoder {
            VTSessionSetProperty(encoder, key: kVTCompressionPropertyKey_AverageBitRate, value: bitrate as CFNumber)
        }
    }

    /// Spokojnie od kilku sekund → stopniowo wracamy do pełnej jakości.
    private func raiseBitrateIfCalm() {
        let now = Date()
        guard bitrate < maxBitrate,
              now.timeIntervalSince(lastCongestion) > 8,
              now.timeIntervalSince(lastRaise) > 4 else { return }
        lastRaise = now
        bitrate = min(maxBitrate, Int(Double(bitrate) * 1.15))
        if let encoder {
            VTSessionSetProperty(encoder, key: kVTCompressionPropertyKey_AverageBitRate, value: bitrate as CFNumber)
        }
    }

    // MARK: - Pakowanie i wysyłanie

    /// AVCC (długości) → Annex-B (00 00 00 01); przed klatką kluczową SPS i PPS.
    private func handleEncoded(_ sample: CMSampleBuffer) {
        guard let block = CMSampleBufferGetDataBuffer(sample) else { return }
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[CFString: Any]]
        let notSync = (attachments?.first?[kCMSampleAttachmentKey_NotSync] as? Bool) ?? false
        let keyframe = !notSync

        let startCode: [UInt8] = [0, 0, 0, 1]
        var packet = Data(capacity: CMBlockBufferGetDataLength(block) + 128)
        packet.append(1)
        packet.append(keyframe ? 1 : 0)
        let pts = CMSampleBufferGetPresentationTimeStamp(sample)
        var time = pts.isValid ? Int64(CMTimeGetSeconds(pts) * 10_000_000).littleEndian : 0
        withUnsafeBytes(of: &time) { packet.append(contentsOf: $0) }

        if keyframe, let format = CMSampleBufferGetFormatDescription(sample) {
            var count = 0
            CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: 0, parameterSetPointerOut: nil,
                                                              parameterSetSizeOut: nil, parameterSetCountOut: &count,
                                                              nalUnitHeaderLengthOut: nil)
            for i in 0..<count {
                var pointer: UnsafePointer<UInt8>?
                var size = 0
                if CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: i,
                                                                      parameterSetPointerOut: &pointer,
                                                                      parameterSetSizeOut: &size,
                                                                      parameterSetCountOut: nil,
                                                                      nalUnitHeaderLengthOut: nil) == noErr,
                   let pointer {
                    packet.append(contentsOf: startCode)
                    packet.append(pointer, count: size)
                }
            }
        }

        let total = CMBlockBufferGetDataLength(block)
        var avcc = Data(count: total)
        let copied = avcc.withUnsafeMutableBytes { raw -> OSStatus in
            guard let base = raw.baseAddress else { return -1 }
            return CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: total, destination: base)
        }
        guard copied == noErr else { return }

        var offset = 0
        while offset + 4 <= total {
            let length = Int(avcc[offset]) << 24 | Int(avcc[offset + 1]) << 16 | Int(avcc[offset + 2]) << 8 | Int(avcc[offset + 3])
            offset += 4
            guard length > 0, offset + length <= total else { break }
            packet.append(contentsOf: startCode)
            packet.append(avcc[offset..<(offset + length)])
            offset += length
        }

        netQueue.async { self.send(packet, keyframe: keyframe) }
    }

    private func send(_ packet: Data, keyframe: Bool) {
        guard let socket, connected, !stopped else { return }

        if keyframe {
            awaitingKeyframe = false
        } else if awaitingKeyframe {
            return // po zgubionej klatce czekamy na kluczową
        }

        // Za dużo w drodze = Wi-Fi nie nadąża: gubimy klatkę, prosimy o kluczową i zbijamy bitrate.
        if inFlight >= 4 {
            awaitingKeyframe = true
            videoQueue.async {
                self.forceKeyframe = true
                self.lowerBitrate()
            }
            return
        }

        inFlight += 1
        socket.send(.data(packet)) { [weak self] _ in
            guard let self else { return }
            self.netQueue.async { self.inFlight = max(0, self.inFlight - 1) }
        }
        updateStats(bytes: packet.count)
    }

    private func updateStats(bytes: Int) {
        sentFrames += 1
        sentBytes += bytes
        let elapsed = Date().timeIntervalSince(statsStart)
        guard elapsed >= 1 else { return }
        let fps = Double(sentFrames) / elapsed
        let megabits = Double(sentBytes) * 8 / elapsed / 1_000_000
        sentFrames = 0
        sentBytes = 0
        statsStart = Date()
        videoQueue.async {
            let hot = ProcessInfo.processInfo.thermalState.rawValue >= ProcessInfo.ThermalState.serious.rawValue
            let width = Int(self.encoderSize.width), height = Int(self.encoderSize.height)
            let stats = Stats(fps: fps, megabits: megabits, targetMegabits: Double(self.bitrate) / 1_000_000,
                              hot: hot, width: width, height: height)
            self.snapshotLock.lock()
            self.snapStats = StatsPayload(live: true, fps: fps, megabits: megabits, width: width, height: height, hot: hot)
            self.snapshotLock.unlock()
            self.sendState()
            DispatchQueue.main.async { self.onStats?(stats) }
        }
    }
}
