import SwiftUI
import UIKit

/// Ustawienia → Wygląd: motyw aplikacji.
enum AppTheme: String, CaseIterable, Identifiable {
    case light, dark, system

    static let key = "appTheme"
    var id: String { rawValue }

    var title: String {
        switch self {
        case .light: return "Jasny"
        case .dark: return "Ciemny"
        case .system: return "Jak iPhone"
        }
    }

    private var style: UIUserInterfaceStyle {
        switch self {
        case .light: return .light
        case .dark: return .dark
        case .system: return .unspecified
        }
    }

    /// Ustawiane na oknie, a nie przez `preferredColorScheme`: obejmuje też arkusze i okienka z pytaniem,
    /// a powrót do „Jak iPhone” działa od razu.
    @MainActor
    func apply() {
        for scene in UIApplication.shared.connectedScenes {
            for window in (scene as? UIWindowScene)?.windows ?? [] {
                window.overrideUserInterfaceStyle = style
            }
        }
    }

    @MainActor
    static func applySaved() {
        (AppTheme(rawValue: UserDefaults.standard.string(forKey: key) ?? "") ?? .system).apply()
    }
}

/// Kolory systemu projektowego Tandem – te same wartości co w aplikacji na PC
/// (windows/Shared/Theme/Colors.Light.xaml i Colors.Dark.xaml).
enum Theme {
    /// Główny kolor przycisków: czarny na jasnym, biały na ciemnym. Tekst na nim zawsze `onAccent`, nigdy biały na stałe.
    static let accent = dynamic(light: 0x171717, dark: 0xF3F3F2)
    static let onAccent = dynamic(light: 0xFFFFFF, dark: 0x171717)
    static let accentText = dynamic(light: 0x171717, dark: 0xF3F3F2)
    static let accentSoft = dynamic(light: 0xEAEAE7, dark: 0x2E2E30)
    static let window = dynamic(light: 0xEDEDEB, dark: 0x0F0F10)
    static let surface = dynamic(light: 0xFFFFFF, dark: 0x1C1C1E)
    static let control = dynamic(light: 0xEFEFED, dark: 0x29292B)
    /// Wybrany element przełącznika segmentowego.
    static let segment = dynamic(light: 0xFFFFFF, dark: 0x4A4A4D)
    static let line = dynamic(light: 0xE4E4E1, dark: 0x2E2E30)
    static let ink = dynamic(light: 0x171717, dark: 0xF3F3F2)
    static let inkMuted = dynamic(light: 0x5F5F5C, dark: 0xA6A6A3)
    static let success = dynamic(light: 0x15803D, dark: 0x4ADE80)
    static let warning = dynamic(light: 0xA15C07, dark: 0xF0B45A)
    static let danger = dynamic(light: 0xC42B1C, dark: 0xFF7A6B)
    static let toggleOn = Color(hex: 0x15803D)

    /// Obudowa monitora i kręgi pod nim (jak telefon w oknie na PC).
    static let rim = dynamic(light: 0xB4B4B0, dark: 0x68686A)
    static let rimDark = dynamic(light: 0x86867F, dark: 0x55555A)
    static let ring = dynamic(light: 0xBDBDB8, dark: 0x3C3C40)
    static let connectionOff = dynamic(light: 0x777773, dark: 0x85858A)

    /// Gradient tylko w logo.
    static let markGradient = LinearGradient(colors: [Color(hex: 0x4F46E5), Color(hex: 0xA855F7)],
                                             startPoint: .topLeading, endPoint: .bottomTrailing)

    /// Wyróżnienie w Kamerze (zawsze ciemne tło), jak w systemowym Aparacie.
    static let accentOnDark = Color(hex: 0xFFD60A)

    static let radius: CGFloat = 22

    private static func dynamic(light: UInt32, dark: UInt32) -> Color {
        Color(UIColor { traits in
            UIColor(hex: traits.userInterfaceStyle == .dark ? dark : light)
        })
    }
}

extension UIColor {
    convenience init(hex: UInt32) {
        self.init(red: CGFloat((hex >> 16) & 0xFF) / 255,
                  green: CGFloat((hex >> 8) & 0xFF) / 255,
                  blue: CGFloat(hex & 0xFF) / 255,
                  alpha: 1)
    }
}

extension Color {
    init(hex: UInt32) {
        self.init(UIColor(hex: hex))
    }
}
