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

/// Ustawienia kamery – zapamiętywane między uruchomieniami.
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

    private static let key = "cameraSettings"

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
