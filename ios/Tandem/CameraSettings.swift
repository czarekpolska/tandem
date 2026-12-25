import AVFoundation
import Foundation

/// Obiektyw iPhone'a.
enum CameraLens: String, Codable, CaseIterable, Identifiable {
    case ultraWide, wide, tele, front

    var id: String { rawValue }

    var deviceType: AVCaptureDevice.DeviceType {
        switch self {
        case .ultraWide: return .builtInUltraWideCamera
        case .wide, .front: return .builtInWideAngleCamera
        case .tele: return .builtInTelephotoCamera
        }
    }

    var position: AVCaptureDevice.Position { self == .front ? .front : .back }

    /// Sam obiektyw (do sprawdzenia, czy jest, i do policzenia przybliżenia). Obraz bierzemy z `captureDevice`.
    func device() -> AVCaptureDevice? {
        AVCaptureDevice.default(deviceType, for: .video, position: position)
    }

    /// Aparat, z którego leci obraz: tylne obiektywy razem jako jeden (`BackCamera`), przedni osobno.
    var captureDevice: AVCaptureDevice? {
        BackCamera.starts[self] == nil ? device() : BackCamera.device
    }

    /// Od jakiego zoomu wspólnego aparatu zaczyna się ten obiektyw (1, gdy pracuje sam).
    var start: Double { BackCamera.starts[self] ?? 1 }

    /// Przybliżenie jak w Aparacie: 0,5 · 1 · 3.
    var magnification: Double { Self.magnifications[self] ?? 1 }

    private static let magnifications: [CameraLens: Double] = Dictionary(uniqueKeysWithValues: available.map { lens -> (CameraLens, Double) in
        if let start = BackCamera.starts[lens], let wide = BackCamera.starts[.wide] { return (lens, start / wide) }
        switch lens {
        case .ultraWide: return (lens, 0.5)
        case .tele: return (lens, lens.teleRatio ?? 2)
        case .wide, .front: return (lens, 1)
        }
    })

    /// Tylne obiektywy od najszerszego.
    static let back: [CameraLens] = available.filter { $0 != .front }.sorted { $0.magnification < $1.magnification }

    /// Obiektyw i jego zoom dla przybliżenia z ekranu (np. 1,8× = 1× z zoomem 1,8; 3,6× = 3× z zoomem 1,2).
    static func at(magnification value: Double) -> (lens: CameraLens, zoom: Double) {
        let lens = back.last { $0.magnification <= value + 0.001 } ?? back.first ?? .wide
        return (lens, max(value / lens.magnification, 1))
    }

    /// Obiektywy, które ma ten iPhone.
    static var available: [CameraLens] {
        allCases.filter { $0.device() != nil }
    }

    /// Napis na przycisku: "0,5×", "1×", "3×" (tele liczone z kąta widzenia), "Przód".
    var label: String {
        switch self {
        case .ultraWide: return "0,5×"
        case .wide: return "1×"
        case .front: return "Przód"
        case .tele:
            guard let ratio = teleRatio else { return "Tele" }
            let rounded = (ratio * 2).rounded() / 2
            return rounded == rounded.rounded()
                ? "\(Int(rounded))×"
                : String(format: "%.1f×", rounded).replacingOccurrences(of: ".", with: ",")
        }
    }
}

private extension CameraLens {
    /// Ile razy tele przybliża względem głównego (z kątów widzenia).
    var teleRatio: Double? {
        guard let tele = CameraLens.tele.device(), let wide = CameraLens.wide.device() else { return nil }
        return tan(Double(wide.activeFormat.videoFieldOfView) * .pi / 360)
            / tan(Double(tele.activeFormat.videoFieldOfView) * .pi / 360)
    }
}

/// Tylne obiektywy połączone w jeden aparat. Zoom przechodzi przez nie płynnie, a iOS sam zmienia obiektyw
/// w odpowiedniej chwili – także wtedy, gdy przy słabym świetle albo z bliska lepszy obraz da główny niż tele.
enum BackCamera {
    /// nil = iPhone z jednym tylnym obiektywem.
    static let device: AVCaptureDevice? = {
        for type in [AVCaptureDevice.DeviceType.builtInTripleCamera, .builtInDualWideCamera, .builtInDualCamera] {
            if let device = AVCaptureDevice.default(type, for: .video, position: .back) { return device }
        }
        return nil
    }()

    /// Zoom wspólnego aparatu, od którego zaczyna się każdy obiektyw, np. ultraszeroki 1, główny 2, tele 6.
    static let starts: [CameraLens: Double] = {
        guard let device else { return [:] }
        let lenses: [CameraLens]
        switch device.deviceType {
        case .builtInTripleCamera: lenses = [.ultraWide, .wide, .tele]
        case .builtInDualWideCamera: lenses = [.ultraWide, .wide]
        default: lenses = [.wide, .tele]
        }
        let steps = [1.0] + device.virtualDeviceSwitchOverVideoZoomFactors.map(\.doubleValue)
        guard steps.count == lenses.count else { return [:] }
        return Dictionary(uniqueKeysWithValues: zip(lenses, steps))
    }()
}

/// Rozdzielczość obrazu wysyłanego na PC.
enum CameraResolution: String, Codable, CaseIterable, Identifiable {
    /// Tyle, ile wybrała aplikacja na PC (Discord, Teams…), domyślnie 1080p.
    case auto
    case p720 = "720p"
    case p1080 = "1080p"

    var id: String { rawValue }

    var label: String {
        switch self {
        case .auto: return "Auto"
        case .p720: return "720p"
        case .p1080: return "1080p"
        }
    }
}

/// Jakość (górna granica przepływności – przy słabym Wi-Fi i tak spada sama).
enum CameraQuality: String, Codable, CaseIterable, Identifiable {
    case low, medium, high, max

    var id: String { rawValue }

    var label: String {
        switch self {
        case .low: return "Niska"
        case .medium: return "Średnia"
        case .high: return "Wysoka"
        case .max: return "Maksymalna"
        }
    }

    /// Bitrate dla 1080p30 (dla 720p i 60 kl./s przeliczany w CameraStreamer).
    var bitrate: Int {
        switch self {
        case .low: return 3_000_000
        case .medium: return 6_000_000
        case .high: return 12_000_000
        case .max: return 20_000_000
        }
    }
}

/// Ustawienia kamery – zapamiętywane między uruchomieniami i zmieniane także z okna Tandem na PC
/// (te same pola co PhoneCameraSettings w PhoneCamera.cs).
struct CameraSettings: Codable, Equatable {
    var lens: CameraLens = .wide
    /// Zoom cyfrowy w obrębie obiektywu (1 = bez).
    var zoom: Double = 1
    /// Blokada ostrości, ekspozycji i balansu bieli (obraz nie "pływa").
    var locked = false
    /// Jasność: korekta ekspozycji w EV (-2…+2).
    var exposureBias: Double = 0
    /// Odbicie lustrzane obrazu wysyłanego na PC.
    var mirrored = false
    /// Latarka jako doświetlenie (0 = wyłączona, do 1).
    var torch: Double = 0
    /// Stabilizacja obrazu (lekko zwiększa opóźnienie – dobra, gdy trzymasz telefon w ręce).
    var stabilization = false
    var resolution: CameraResolution = .auto
    /// 0 = automatycznie (tyle, ile chce aplikacja na PC), albo 24 / 30 / 60.
    var fps: Int = 0
    var quality: CameraQuality = .high

    static let fpsChoices = [0, 24, 30, 60]

    private static let key = "cameraSettings"

    init() {}

    // Starsze wersje zapisywały mniej pól – brakujące biorą wartość domyślną.
    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let d = CameraSettings()
        lens = (try? c.decodeIfPresent(CameraLens.self, forKey: .lens)) ?? d.lens
        zoom = (try? c.decodeIfPresent(Double.self, forKey: .zoom)) ?? d.zoom
        locked = (try? c.decodeIfPresent(Bool.self, forKey: .locked)) ?? d.locked
        exposureBias = (try? c.decodeIfPresent(Double.self, forKey: .exposureBias)) ?? d.exposureBias
        mirrored = (try? c.decodeIfPresent(Bool.self, forKey: .mirrored)) ?? d.mirrored
        torch = (try? c.decodeIfPresent(Double.self, forKey: .torch)) ?? d.torch
        stabilization = (try? c.decodeIfPresent(Bool.self, forKey: .stabilization)) ?? d.stabilization
        resolution = (try? c.decodeIfPresent(CameraResolution.self, forKey: .resolution)) ?? d.resolution
        fps = (try? c.decodeIfPresent(Int.self, forKey: .fps)) ?? d.fps
        quality = (try? c.decodeIfPresent(CameraQuality.self, forKey: .quality)) ?? d.quality
        if !CameraSettings.fpsChoices.contains(fps) { fps = 0 }
    }

    static func load() -> CameraSettings {
        guard let data = UserDefaults.standard.data(forKey: key),
              var settings = try? JSONDecoder().decode(CameraSettings.self, from: data) else { return CameraSettings() }
        if !CameraLens.available.contains(settings.lens) { settings.lens = .wide }
        return settings
    }

    func save() {
        guard let data = try? JSONEncoder().encode(self) else { return }
        UserDefaults.standard.set(data, forKey: Self.key)
    }
}
