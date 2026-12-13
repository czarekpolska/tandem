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

    func device() -> AVCaptureDevice? {
        AVCaptureDevice.default(deviceType, for: .video, position: position)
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
            guard let tele = device(), let wide = CameraLens.wide.device() else { return "Tele" }
            let ratio = tan(Double(wide.activeFormat.videoFieldOfView) * .pi / 360)
                / tan(Double(tele.activeFormat.videoFieldOfView) * .pi / 360)
            let rounded = (ratio * 2).rounded() / 2
            return rounded == rounded.rounded()
                ? "\(Int(rounded))×"
                : String(format: "%.1f×", rounded).replacingOccurrences(of: ".", with: ",")
        }
    }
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
