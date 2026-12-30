import AVFoundation
import CoreMedia
import SwiftUI
import UIKit

/// Ustawienia → Ekran PC.
enum PCScreenSettings {
    /// Sterowanie na start: false = gładzik, true = dotyk.
    static let direct = "pcScreenDirect"
    /// 0 = auto, 720 albo 1080.
    static let height = "pcScreenHeight"
    /// Pełny ekran po obróceniu telefonu.
    static let rotates = "pcScreenRotates"
}

/// Otwiera Ekran PC z dowolnego miejsca aplikacji (pokazuje go MainTabs, na całym ekranie).
@MainActor
final class PCScreenPresenter: ObservableObject {
    static let shared = PCScreenPresenter()
    @Published var open = false
}

/// Połączenie Ekranu PC (WebSocket /api/pc/screen): obraz z komputera, dotyk i klawisze z powrotem.
/// Protokół opisuje PcScreenLink.cs na PC.
final class PCScreenClient {
    enum State: Equatable {
        case connecting
        case live
        /// Ekran blokady, pytanie administratora albo uśpiony monitor.
        case locked
        case failed(String)
    }

    struct Monitor: Equatable {
        let name: String
        let width: Int
        let height: Int
        /// Gdzie stoi na pulpicie – stąd wiadomo, z której strony ma wjechać jego obraz (od 0.14.0).
        var left = 0, top = 0
    }

    struct Screen: Equatable {
        var width = 1920, height = 1080
        /// Prawdziwa wielkość monitora – w niej przychodzi położenie kursora.
        var pixels = CGSize(width: 1920, height: 1080)
        var monitor = 0
        var monitors: [Monitor] = []
    }

    struct Cursor { let image: CGImage; let size: CGSize; let hot: CGPoint }

    /// Co przeszkadza w sterowaniu.
    enum Obstacle: Equatable { case none, admin, guarded(String) }

    // Wszystko wołane na wątku głównym.
    var onState: ((State) -> Void)?
    var onScreen: ((Screen) -> Void)?
    var onFrame: ((CMSampleBuffer) -> Void)?
    /// Położenie, czy narysować kursor, czy jest już w obrazie (wtedy położenie to jego czubek).
    var onCursor: ((CGPoint, Bool, Bool) -> Void)?
    var onCursorShape: ((Cursor) -> Void)?
    var onObstacle: ((Obstacle) -> Void)?
    /// Komputer nie przyjmuje już naszego klucza.
    var onUnauthorized: (() -> Void)?

    private let pairing: Pairing
    private let queue = DispatchQueue(label: "tandem.pcscreen", qos: .userInteractive)
    private let urlSession = TLSPin.session(.default)

    // queue
    private var socket: URLSessionWebSocketTask?
    private var running = false
    private var gotMessage = false
    private var ipIndex = 0
    private var height = 0
    private var monitor = 0
    private var format: CMVideoFormatDescription?
    private var parameterSets: [Data] = []

    init(pairing: Pairing) {
        self.pairing = pairing
    }

    // MARK: - Połączenie

    func start(height: Int, monitor: Int) {
        queue.async {
            self.height = height
            self.monitor = monitor
            guard !self.running else { return }
            self.running = true
            self.ipIndex = 0
            self.connect()
        }
    }

    func stop() {
        queue.async {
            self.running = false
            self.socket?.cancel(with: .goingAway, reason: nil)
            self.socket = nil
        }
    }

    func configure(height: Int, monitor: Int) {
        queue.async {
            self.height = height
            self.monitor = monitor
            self.sendConfig()
        }
    }

    func requestKeyframe() { send(["cmd": "keyframe"]) }

    func send(_ message: [String: Any]) {
        queue.async {
            guard let socket = self.socket, let data = try? JSONSerialization.data(withJSONObject: message),
                  let text = String(data: data, encoding: .utf8) else { return }
            socket.send(.string(text)) { _ in }
        }
    }

    private func sendConfig() { send(["cmd": "config", "height": height, "monitor": monitor]) }

    private func report(_ state: State) {
        DispatchQueue.main.async { self.onState?(state) }
    }

    private func connect() {
        guard running else { return }
        let ips = pairing.candidateIPs
        guard !ips.isEmpty, let url = pairing.url(ip: ips[ipIndex % ips.count], path: "/api/pc/screen", websocket: true) else {
            report(.failed("Brak adresu komputera"))
            return
        }
        report(.connecting)
        var request = URLRequest(url: url)
        request.setValue(pairing.token, forHTTPHeaderField: PCClient.tokenHeader)
        request.timeoutInterval = 5
        let task = urlSession.webSocketTask(with: request)
        task.maximumMessageSize = 8 << 20 // klatka kluczowa z dużą ilością szczegółów
        socket = task
        gotMessage = false
        format = nil
        parameterSets = []
        task.resume()
        sendConfig()
        receive(on: task)
    }

    private func receive(on task: URLSessionWebSocketTask) {
        task.receive { [weak self] result in
            guard let self else { return }
            self.queue.async {
                guard task === self.socket else { return }
                switch result {
                case .success(let message):
                    self.gotMessage = true
                    switch message {
                    case .data(let data): self.handleFrame(data)
                    case .string(let text): self.handleText(text)
                    @unknown default: break
                    }
                    self.receive(on: task)
                case .failure(let error):
                    let status = (task.response as? HTTPURLResponse)?.statusCode
                    if status == nil || status == 101, !self.gotMessage, (error as? URLError)?.code == .badServerResponse {
                        self.socket = nil
                        self.diagnose() // komputer odmówił, ale iOS nie mówi dlaczego
                    } else {
                        self.disconnected(status: status)
                    }
                }
            }
        }
    }

    /// Pyta zwykłym zapytaniem, dlaczego komputer nie otworzył ekranu.
    private func diagnose() {
        let pairing = self.pairing
        Task { [weak self] in
            var status: Int?
            do {
                let info = try await PCClient.info(pairing)
                status = info?.pcScreen == nil ? 404 : info?.pcScreen == false ? 403 : nil
            } catch PCClientError.unauthorized {
                status = 401
            } catch {}
            let result = status
            self?.queue.async { [weak self] in self?.disconnected(status: result) }
        }
    }

    private func disconnected(status: Int?) {
        socket = nil
        guard running else { return }
        switch status {
        case 401:
            running = false
            DispatchQueue.main.async { self.onUnauthorized?() }
            return
        case 403:
            running = false
            report(.failed("Ekran PC jest wyłączony na komputerze. Włączysz go w Tandem: Ustawienia → Połączenie."))
            return
        case 404:
            running = false
            report(.failed("Zaktualizuj Tandem na komputerze do wersji 0.12.0 albo nowszej."))
            return
        default:
            break
        }
        var delay = 0.4
        if !gotMessage {
            ipIndex += 1 // ten adres nie odpowiedział – następnym razem inny
            if ipIndex >= pairing.candidateIPs.count {
                ipIndex = 0
                delay = 2
                report(.failed("Nie widzę komputera. Czy Tandem działa na PC?"))
            }
        }
        queue.asyncAfter(deadline: .now() + delay) {
            if self.running, self.socket == nil { self.connect() }
        }
    }

    // MARK: - Wiadomości

    private func handleText(_ text: String) {
        guard let data = text.data(using: .utf8),
              let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return }
        func number(_ key: String) -> Double { (json[key] as? NSNumber)?.doubleValue ?? 0 }
        switch json["type"] as? String {
        case "cursor":
            let point = CGPoint(x: number("x"), y: number("y"))
            let visible = json["visible"] as? Bool ?? false
            let drawn = json["drawn"] as? Bool ?? false
            DispatchQueue.main.async { self.onCursor?(point, visible, drawn) }
        case "shape":
            guard let base64 = json["png"] as? String, let png = Data(base64Encoded: base64), let image = UIImage(data: png)?.cgImage else { return }
            let cursor = Cursor(image: image, size: CGSize(width: number("width"), height: number("height")),
                                hot: CGPoint(x: number("hotX"), y: number("hotY")))
            DispatchQueue.main.async { self.onCursorShape?(cursor) }
        case "screen":
            var screen = Screen()
            screen.width = Int(number("width"))
            screen.height = Int(number("height"))
            if let pixels = json["pixels"] as? [NSNumber], pixels.count == 2 {
                screen.pixels = CGSize(width: pixels[0].doubleValue, height: pixels[1].doubleValue)
            }
            screen.monitor = Int(number("monitor"))
            screen.monitors = (json["monitors"] as? [[String: Any]] ?? []).map {
                Monitor(name: $0["name"] as? String ?? "Monitor", width: ($0["width"] as? NSNumber)?.intValue ?? 0,
                        height: ($0["height"] as? NSNumber)?.intValue ?? 0,
                        left: ($0["left"] as? NSNumber)?.intValue ?? 0, top: ($0["top"] as? NSNumber)?.intValue ?? 0)
            }
            monitor = screen.monitor // kursor mógł sam przejść na inny – następne ustawienia mają dotyczyć tego, który widać
            DispatchQueue.main.async { self.onScreen?(screen) }
        case "state":
            report(json["image"] as? String == "live" ? .live : .locked)
            let obstacle: Obstacle
            switch json["input"] as? String {
            case "admin": obstacle = .admin
            case "guard": obstacle = .guarded(json["guard"] as? String ?? "program przeciw oszustwom")
            default: obstacle = .none
            }
            DispatchQueue.main.async { self.onObstacle?(obstacle) }
        default:
            break
        }
    }

    // MARK: - Obraz

    /// [1 B typ][1 B flagi][4 B numer][H.264 z nagłówkami 00 00 01]
    private func handleFrame(_ data: Data) {
        guard data.count > 6, data[data.startIndex] == 1 else { return }
        let bytes = [UInt8](data)
        let number = UInt32(bytes[2]) | UInt32(bytes[3]) << 8 | UInt32(bytes[4]) << 16 | UInt32(bytes[5]) << 24
        let sample = makeSample(bytes)
        DispatchQueue.main.async {
            if let sample { self.onFrame?(sample) }
            // Potwierdzenie dopiero po przekazaniu do wyświetlenia: gdy telefon nie nadąża, komputer sam zwalnia.
            self.send(["cmd": "ack", "n": Int(number)])
        }
    }

    private func makeSample(_ bytes: [UInt8]) -> CMSampleBuffer? {
        var picture = [UInt8]()
        picture.reserveCapacity(bytes.count + 64)
        var sets: [Data] = []
        for range in Self.units(bytes, from: 6) {
            switch bytes[range.lowerBound] & 0x1F {
            case 7, 8: // opis obrazu (SPS i PPS)
                sets.append(Data(bytes[range]))
            case 1, 5: // obraz; dekoder chce długości zamiast znacznika 00 00 01
                let length = UInt32(range.count)
                picture.append(UInt8(truncatingIfNeeded: length >> 24))
                picture.append(UInt8(truncatingIfNeeded: length >> 16))
                picture.append(UInt8(truncatingIfNeeded: length >> 8))
                picture.append(UInt8(truncatingIfNeeded: length))
                picture.append(contentsOf: bytes[range])
            default:
                break
            }
        }
        if sets.count >= 2, sets != parameterSets {
            parameterSets = sets
            format = Self.makeFormat(sets)
        }
        guard let format, !picture.isEmpty else { return nil }

        var block: CMBlockBuffer?
        guard CMBlockBufferCreateWithMemoryBlock(allocator: kCFAllocatorDefault, memoryBlock: nil, blockLength: picture.count,
                                                 blockAllocator: kCFAllocatorDefault, customBlockSource: nil, offsetToData: 0,
                                                 dataLength: picture.count, flags: kCMBlockBufferAssureMemoryNowFlag,
                                                 blockBufferOut: &block) == kCMBlockBufferNoErr, let block,
              CMBlockBufferReplaceDataBytes(with: picture, blockBuffer: block, offsetIntoDestination: 0,
                                            dataLength: picture.count) == kCMBlockBufferNoErr
        else { return nil }

        var sample: CMSampleBuffer?
        var size = picture.count
        guard CMSampleBufferCreateReady(allocator: kCFAllocatorDefault, dataBuffer: block, formatDescription: format, sampleCount: 1,
                                        sampleTimingEntryCount: 0, sampleTimingArray: nil, sampleSizeEntryCount: 1,
                                        sampleSizeArray: &size, sampleBufferOut: &sample) == noErr, let sample else { return nil }
        // Bez czekania na zegar: klatka ma się pokazać, gdy tylko się rozkoduje.
        if let list = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: true), CFArrayGetCount(list) > 0 {
            let first = unsafeBitCast(CFArrayGetValueAtIndex(list, 0), to: CFMutableDictionary.self)
            CFDictionarySetValue(first, Unmanaged.passUnretained(kCMSampleAttachmentKey_DisplayImmediately).toOpaque(),
                                 Unmanaged.passUnretained(kCFBooleanTrue).toOpaque())
        }
        return sample
    }

    private static func makeFormat(_ sets: [Data]) -> CMVideoFormatDescription? {
        let arrays = sets.map { [UInt8]($0) }
        var format: CMVideoFormatDescription?
        let status = arrays[0].withUnsafeBufferPointer { first in
            arrays[1].withUnsafeBufferPointer { second -> OSStatus in
                guard let a = first.baseAddress, let b = second.baseAddress else { return -1 }
                return CMVideoFormatDescriptionCreateFromH264ParameterSets(
                    allocator: kCFAllocatorDefault, parameterSetCount: 2, parameterSetPointers: [a, b],
                    parameterSetSizes: [first.count, second.count], nalUnitHeaderLength: 4, formatDescriptionOut: &format)
            }
        }
        return status == noErr ? format : nil
    }

    /// Części klatki między znacznikami 00 00 01 (albo 00 00 00 01).
    static func units(_ bytes: [UInt8], from start: Int) -> [Range<Int>] {
        var result: [Range<Int>] = []
        bytes.withUnsafeBufferPointer { p in
            let count = p.count
            var index = start
            var open = -1
            while index + 2 < count {
                // Trzeci bajt większy niż 1 = w tych trzech na pewno nie ma znacznika.
                if p[index + 2] > 1 { index += 3; continue }
                if p[index] == 0, p[index + 1] == 0, p[index + 2] == 1 {
                    if open >= 0 {
                        var end = index
                        while end > open, p[end - 1] == 0 { end -= 1 }
                        if end > open { result.append(open..<end) }
                    }
                    open = index + 3
                    index += 3
                } else {
                    index += 1
                }
            }
            if open >= 0, open < count { result.append(open..<count) }
        }
        return result
    }
}
