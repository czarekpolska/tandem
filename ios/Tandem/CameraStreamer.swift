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
///  PC → telefon: {"cmd":"start"|"stop"|"keyframe"}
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
    }

    /// Wywoływane na wątku głównym.
    var onState: ((State) -> Void)?
    var onStats: ((Stats) -> Void)?

    let session = AVCaptureSession()

    private let pairing: Pairing
    private let sessionQueue = DispatchQueue(label: "tandem.camera.session")
    private let videoQueue = DispatchQueue(label: "tandem.camera.video")
    private let netQueue = DispatchQueue(label: "tandem.camera.net")
    private let urlSession = URLSession(configuration: .default)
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

    // videoQueue (koder)
    private var encoder: VTCompressionSession?
    private var encoderSize = (width: Int32(0), height: Int32(0))
    private var forceKeyframe = true
    private var bitrate = 10_000_000
    private var maxBitrate = 14_000_000
    private var fps: Int32 = 30
    private var lastCongestion = Date.distantPast
    private var lastRaise = Date()

    // netQueue
    private var socket: URLSessionWebSocketTask?
    private var connected = false
    private var stopped = true
    private var ipIndex = 0
    private var inFlight = 0
    private var awaitingKeyframe = true
    private var sentFrames = 0
    private var sentBytes = 0
    private var statsStart = Date()

    private var state: State = .connecting {
        didSet {
            guard state != oldValue else { return }
            let s = state
            DispatchQueue.main.async { self.onState?(s) }
        }
    }

    init(pairing: Pairing) {
        self.pairing = pairing
        super.init()
        NotificationCenter.default.addObserver(self, selector: #selector(thermalChanged),
                                               name: ProcessInfo.thermalStateDidChangeNotification, object: nil)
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
        applyThermalState()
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
            if let encoder = self.encoder {
                VTCompressionSessionInvalidate(encoder)
                self.encoder = nil
            }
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

    private func connect() {
        guard !stopped else { return }
        let ips = pairing.candidateIPs
        guard !ips.isEmpty, let url = URL(string: "ws://\(ips[ipIndex % ips.count]):\(pairing.port)/api/camera") else {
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
                    self.connected = true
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
        netQueue.asyncAfter(deadline: .now() + (triedAll ? 3 : 0.3)) { self.connect() }
    }

    private func handleCommand(_ text: String) {
        guard let data = text.data(using: .utf8),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let cmd = json["cmd"] as? String else { return }
        switch cmd {
        case "start":
            state = .live
            setCapture(true)
            videoQueue.async { self.forceKeyframe = true }
        case "stop":
            state = .waiting
            setCapture(false)
        case "keyframe":
            videoQueue.async { self.forceKeyframe = true }
        default:
            break
        }
    }

    // MARK: - Aparat

    private func setCapture(_ on: Bool) {
        sessionQueue.async {
            self.captureWanted = on
            if on {
                self.configureIfNeeded()
                if !self.session.isRunning {
                    self.session.startRunning()
                    self.applyDeviceSettings(resetZoom: false) // latarka gaśnie razem z sesją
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

        session.sessionPreset = .hd1920x1080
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
        applyConnectionSettings()
        applyFrameRate()
        applyDeviceSettings(resetZoom: false)
    }

    /// Podpina obiektyw (w trakcie beginConfiguration/commitConfiguration).
    private func attachInput(for lens: CameraLens) -> Bool {
        guard let device = lens.device(), let input = try? AVCaptureDeviceInput(device: device) else { return false }
        if let current = session.inputs.first { session.removeInput(current) }
        guard session.canAddInput(input) else { return false }
        session.addInput(input)
        // Nie każdy obiektyw ma tryb 1080p – wtedy najlepszy dostępny.
        if !session.canSetSessionPreset(.hd1920x1080) { session.sessionPreset = .high }
        else { session.sessionPreset = .hd1920x1080 }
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

    /// Zoom, ostrość/ekspozycja (blokada), jasność i latarka.
    private func applyDeviceSettings(resetZoom: Bool) {
        guard let device, (try? device.lockForConfiguration()) != nil else { return }
        defer { device.unlockForConfiguration() }

        if resetZoom { settings.zoom = 1 }
        let maxZoom = min(device.maxAvailableVideoZoomFactor, 10)
        device.videoZoomFactor = CGFloat(min(max(settings.zoom, 1), Double(maxZoom)))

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

    private func reportDeviceInfo() {
        guard let device else { return }
        let info = DeviceInfo(lens: activeLens,
                              maxZoom: Double(min(device.maxAvailableVideoZoomFactor, 10)),
                              hasTorch: device.hasTorch,
                              minBias: Double(device.minExposureTargetBias),
                              maxBias: Double(device.maxExposureTargetBias))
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
            guard self.configured else { return }

            if new.lens != old.lens {
                self.session.beginConfiguration()
                if !self.attachInput(for: new.lens) { _ = self.attachInput(for: old.lens) }
                self.session.commitConfiguration()
                self.applyConnectionSettings()
                self.applyFrameRate()
                self.applyDeviceSettings(resetZoom: true)
                self.settings.save()
                let settings = self.settings
                DispatchQueue.main.async { self.onSettingsChanged?(settings) }
                self.videoQueue.async { self.forceKeyframe = true }
                return
            }
            if new.mirrored != old.mirrored || new.stabilization != old.stabilization {
                self.applyConnectionSettings()
            }
            self.applyDeviceSettings(resetZoom: false)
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
                let settings = self.settings
                DispatchQueue.main.async { self.onSettingsChanged?(settings) }
            }
        }
    }

    /// Systemowe efekty wideo iOS (Portret, Oświetlenie studyjne) z Centrum sterowania.
    func showSystemEffects() {
        if #available(iOS 15.0, *) {
            AVCaptureDevice.showSystemUserInterface(.videoEffects)
        }
    }

    private func applyFrameRate() {
        guard let device else { return }
        let target = fps
        let supported = device.activeFormat.videoSupportedFrameRateRanges.contains {
            $0.minFrameRate <= Double(target) && Double(target) <= $0.maxFrameRate
        }
        guard supported, (try? device.lockForConfiguration()) != nil else { return }
        device.activeVideoMinFrameDuration = CMTime(value: 1, timescale: target)
        device.activeVideoMaxFrameDuration = CMTime(value: 1, timescale: target)
        device.unlockForConfiguration()
    }

    // MARK: - Ciepło telefonu

    @objc private func thermalChanged() {
        applyThermalState()
    }

    private func applyThermalState() {
        let thermal = ProcessInfo.processInfo.thermalState
        videoQueue.async {
            switch thermal {
            case .critical:
                self.fps = 15; self.maxBitrate = 4_000_000
            case .serious:
                self.fps = 24; self.maxBitrate = 7_000_000
            default:
                self.fps = 30; self.maxBitrate = 14_000_000
            }
            self.bitrate = min(self.bitrate, self.maxBitrate)
            if let encoder = self.encoder {
                VTSessionSetProperty(encoder, key: kVTCompressionPropertyKey_AverageBitRate, value: self.bitrate as CFNumber)
                VTSessionSetProperty(encoder, key: kVTCompressionPropertyKey_ExpectedFrameRate, value: self.fps as CFNumber)
            }
            self.sessionQueue.async { self.applyFrameRate() }
        }
    }

    // MARK: - Kodowanie (videoQueue)

    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer, from connection: AVCaptureConnection) {
        guard let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }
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
        bitrate = max(3_000_000, Int(Double(bitrate) * 0.7))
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
            let stats = Stats(fps: fps, megabits: megabits, targetMegabits: Double(self.bitrate) / 1_000_000,
                              hot: ProcessInfo.processInfo.thermalState.rawValue >= ProcessInfo.ThermalState.serious.rawValue)
            DispatchQueue.main.async { self.onStats?(stats) }
        }
    }
}
