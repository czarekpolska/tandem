import SwiftUI
import UIKit

/// Ustawienia → Wygląd: motyw aplikacji.
enum AppTheme: String, CaseIterable, Identifiable {
    case light, dark, system, schedule

    static let key = "appTheme"
    var id: String { rawValue }

    var title: String {
        switch self {
        case .light: return "Jasny"
        case .dark: return "Ciemny"
        case .system: return "Jak iPhone"
        case .schedule: return "Dzień i noc"
        }
    }
}

/// Godziny dla „Dzień i noc”: minuty od północy.
struct ThemeSchedule: Equatable {
    static let dayKey = "themeDayStart"
    static let nightKey = "themeNightStart"
    static let defaultDay = 7 * 60
    static let defaultNight = 20 * 60

    var day: Int
    var night: Int

    static var saved: ThemeSchedule {
        let defaults = UserDefaults.standard
        return ThemeSchedule(day: defaults.object(forKey: dayKey) as? Int ?? defaultDay,
                             night: defaults.object(forKey: nightKey) as? Int ?? defaultNight)
    }

    /// Dzień może też przechodzić przez północ (np. od 22:00 do 6:00 – dla kogoś, kto pracuje w nocy).
    func isNight(at date: Date = Date()) -> Bool {
        let now = Self.minutes(date)
        if day == night { return false } // te same godziny: cały czas dzień
        return day < night ? now < day || now >= night : now >= night && now < day
    }

    /// Najbliższa zmiana dnia na noc albo odwrotnie.
    func nextChange(after date: Date = Date()) -> Date? {
        guard day != night else { return nil }
        return [day, night].compactMap { minutes in
            Calendar.current.nextDate(after: date, matching: DateComponents(hour: minutes / 60, minute: minutes % 60),
                                      matchingPolicy: .nextTime)
        }.min()
    }

    static func minutes(_ date: Date) -> Int {
        let parts = Calendar.current.dateComponents([.hour, .minute], from: date)
        return (parts.hour ?? 0) * 60 + (parts.minute ?? 0)
    }

    static func date(_ minutes: Int) -> Date {
        Calendar.current.date(bySettingHour: minutes / 60, minute: minutes % 60, second: 0, of: Date()) ?? Date()
    }
}

/// Ustawia motyw na oknie, a nie przez `preferredColorScheme`: obejmuje też arkusze i okienka z pytaniem,
/// a powrót do „Jak iPhone” działa od razu. Pilnuje też godzin w „Dzień i noc”.
@MainActor
final class ThemeController {
    static let shared = ThemeController()

    private var timer: Task<Void, Never>?

    private var theme: AppTheme {
        AppTheme(rawValue: UserDefaults.standard.string(forKey: AppTheme.key) ?? "") ?? .system
    }

    private var style: UIUserInterfaceStyle {
        switch theme {
        case .light: return .light
        case .dark: return .dark
        case .system: return .unspecified
        case .schedule: return ThemeSchedule.saved.isNight() ? .dark : .light
        }
    }

    /// Start aplikacji: od razu właściwy motyw, bez animacji.
    func start() {
        for window in windows { window.overrideUserInterfaceStyle = style }
        planNextChange()
    }

    /// Wybór w Ustawieniach: nowy motyw rozlewa się kołem od dotkniętego miejsca.
    func apply(from point: CGPoint) {
        change(from: point)
        planNextChange()
    }

    /// Powrót do aplikacji, zmiana godzin albo pora dnia: zwykłe przenikanie, tylko gdy motyw naprawdę się zmienia.
    func refresh() {
        change(from: nil)
        planNextChange()
    }

    /// Budzik na najbliższą zmianę, gdy aplikacja jest otwarta. W tle nie jest potrzebny – po powrocie woła się `refresh`.
    private func planNextChange() {
        timer?.cancel()
        timer = nil
        guard theme == .schedule, let next = ThemeSchedule.saved.nextChange() else { return }
        timer = Task { [weak self] in
            // Sekunda zapasu, żeby godzina na pewno już minęła.
            try? await Task.sleep(nanoseconds: UInt64(max(next.timeIntervalSinceNow, 0) + 1) * 1_000_000_000)
            guard !Task.isCancelled else { return }
            self?.refresh()
        }
    }

    // MARK: - Animacja

    private var windows: [UIWindow] {
        UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }.flatMap(\.windows)
    }

    private func change(from point: CGPoint?) {
        let target = style
        guard windows.contains(where: { $0.overrideUserInterfaceStyle != target }) else { return }

        let main = windows.first(where: \.isKeyWindow) ?? windows.first
        let now = main?.traitCollection.userInterfaceStyle
        let then = target == .unspecified ? UIScreen.main.traitCollection.userInterfaceStyle : target
        // Bez zmiany kolorów (np. „Ciemny” → „Jak iPhone” wieczorem) nie ma czego animować.
        guard let window = main, now != then, UIApplication.shared.applicationState != .background,
              let old = window.snapshotView(afterScreenUpdates: false) else {
            for window in windows { window.overrideUserInterfaceStyle = target }
            return
        }

        // Zdjęcie starego wyglądu leży na wierzchu; pod nim aplikacja dostaje już nowy motyw.
        old.frame = window.bounds
        window.addSubview(old)
        for window in windows { window.overrideUserInterfaceStyle = target }

        guard let point, !UIAccessibility.isReduceMotionEnabled else {
            UIView.animate(withDuration: 0.45, delay: 0.03, options: [.curveEaseInOut]) {
                old.alpha = 0
            } completion: { _ in
                old.removeFromSuperview()
            }
            return
        }
        reveal(under: old, from: point)
    }

    /// W zdjęciu rośnie okrągła dziura, przez którą widać nowy motyw.
    private func reveal(under old: UIView, from point: CGPoint) {
        let bounds = old.bounds
        let corners = [CGPoint(x: bounds.minX, y: bounds.minY), CGPoint(x: bounds.maxX, y: bounds.minY),
                       CGPoint(x: bounds.minX, y: bounds.maxY), CGPoint(x: bounds.maxX, y: bounds.maxY)]
        let radius = corners.map { hypot($0.x - point.x, $0.y - point.y) }.max() ?? bounds.height

        func hole(_ radius: CGFloat) -> CGPath {
            let path = UIBezierPath(rect: bounds)
            path.append(UIBezierPath(ovalIn: CGRect(x: point.x - radius, y: point.y - radius, width: radius * 2, height: radius * 2)))
            return path.cgPath
        }

        let mask = CAShapeLayer()
        mask.frame = bounds
        mask.fillRule = .evenOdd
        mask.path = hole(1)
        old.layer.mask = mask

        // Chwila, żeby SwiftUI zdążyło przerysować aplikację w nowych kolorach.
        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 50_000_000)
            CATransaction.begin()
            CATransaction.setCompletionBlock { old.removeFromSuperview() }
            let animation = CABasicAnimation(keyPath: "path")
            animation.fromValue = mask.path
            animation.toValue = hole(radius)
            animation.duration = 0.55
            animation.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
            mask.path = hole(radius)
            mask.add(animation, forKey: "reveal")
            CATransaction.commit()
        }
    }
}
