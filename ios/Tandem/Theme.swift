import SwiftUI
import UIKit

/// Kolory systemu projektowego Tandem – te same wartości co w aplikacji na PC
/// (windows/Shared/Theme/Colors.Light.xaml i Colors.Dark.xaml).
enum Theme {
    static let accent = dynamic(light: 0x4F46E5, dark: 0x5B54EA)
    static let accentText = dynamic(light: 0x4338CA, dark: 0xABA6FF)
    static let accentSoft = dynamic(light: 0xEEEDFD, dark: 0x27254A)
    static let window = dynamic(light: 0xF3F3F6, dark: 0x141418)
    static let surface = dynamic(light: 0xFFFFFF, dark: 0x1C1C22)
    static let control = dynamic(light: 0xF7F7FA, dark: 0x26262E)
    static let line = dynamic(light: 0xE2E2E8, dark: 0x303039)
    static let ink = dynamic(light: 0x17171C, dark: 0xF2F2F6)
    static let inkMuted = dynamic(light: 0x5C5C68, dark: 0xA3A3AF)
    static let success = dynamic(light: 0x15803D, dark: 0x4ADE80)
    static let warning = dynamic(light: 0xA15C07, dark: 0xFBBF24)
    static let danger = dynamic(light: 0xC42B1C, dark: 0xFF7A6B)

    /// Gradient tylko w logo.
    static let markGradient = LinearGradient(colors: [Color(hex: 0x4F46E5), Color(hex: 0xA855F7)],
                                             startPoint: .topLeading, endPoint: .bottomTrailing)

    /// Na ciemnym podglądzie kamery (zawsze ciemne tło).
    static let accentOnDark = Color(hex: 0xABA6FF)

    static let radius: CGFloat = 12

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
