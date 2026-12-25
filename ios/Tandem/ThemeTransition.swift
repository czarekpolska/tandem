import UIKit

/// Przejście między motywami: spod palca rozchodzi się koło nowego wyglądu z miękkim brzegiem. Bez ozdób – ma być
/// szybkie i spokojne. Rysuje je Core Animation.
@MainActor
enum ThemeTransition {
    private static let duration = 0.62

    /// `old` = zdjęcie dotychczasowego wyglądu, już leżące na oknie. Znika od środka.
    static func run(over old: UIView, from start: CGPoint) {
        old.isUserInteractionEnabled = false
        let bounds = old.bounds
        let far = [CGPoint.zero, CGPoint(x: bounds.maxX, y: 0), CGPoint(x: 0, y: bounds.maxY), CGPoint(x: bounds.maxX, y: bounds.maxY)]
            .map { hypot($0.x - start.x, $0.y - start.y) }.max() ?? bounds.height
        let radius = far * 1.14

        // Maska: przezroczysty środek, potem miękkie przejście (do 11% promienia) i reszta zdjęcia nietknięta.
        let mask = CAGradientLayer()
        mask.type = .radial
        mask.frame = CGRect(x: start.x - radius, y: start.y - radius, width: radius * 2, height: radius * 2)
        mask.startPoint = CGPoint(x: 0.5, y: 0.5)
        mask.endPoint = CGPoint(x: 1, y: 1)
        mask.colors = [UIColor.clear.cgColor, UIColor.clear.cgColor, UIColor.black.cgColor]
        let closed: [NSNumber] = [0, 0, 0.001], opened: [NSNumber] = [0, 0.89, 1]
        mask.locations = closed
        old.layer.mask = mask

        CATransaction.begin()
        CATransaction.setCompletionBlock { Task { @MainActor in old.removeFromSuperview() } }
        let spread = CABasicAnimation(keyPath: "locations")
        spread.fromValue = closed
        spread.toValue = opened
        spread.duration = duration
        spread.timingFunction = CAMediaTimingFunction(controlPoints: 0.45, 0.05, 0.25, 1)
        mask.locations = opened
        mask.add(spread, forKey: "spread")
        CATransaction.commit()
    }
}
