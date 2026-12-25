import UIKit

/// Przejście między motywami: od dotkniętego miejsca rozlewa się nieregularna fala nowego wyglądu ze świecącym brzegiem
/// i iskrami, a nad nią słońce zamienia się w księżyc (albo odwrotnie). Całość rysuje Core Animation, więc nie obciąża aplikacji.
@MainActor
final class ThemeTransition {
    private static let spread = 1.05
    private static let steps = 30

    private let stage = UIView()
    private let old: UIView
    private let window: UIWindow
    private let toDark: Bool
    private let start: CGPoint

    /// `old` = zdjęcie dotychczasowego wyglądu, już leżące na oknie.
    init(old: UIView, window: UIWindow, from start: CGPoint, toDark: Bool) {
        self.old = old
        self.window = window
        self.start = start
        self.toDark = toDark
        stage.frame = window.bounds
        stage.isUserInteractionEnabled = false
        old.isUserInteractionEnabled = false
        window.addSubview(stage)
    }

    private var glow: [UIColor] {
        toDark ? [UIColor(hex: 0xDCE6FF), UIColor(hex: 0x7C8CFF), UIColor(hex: 0x6D3BFF)]
               : [UIColor(hex: 0xFFF6D6), UIColor(hex: 0xFFC247), UIColor(hex: 0xFF7A3D)]
    }

    func run() {
        let paths = (0...Self.steps).map { step -> (hole: CGPath, edge: CGPath) in
            let blob = wave(at: Double(step) / Double(Self.steps))
            let hole = UIBezierPath(rect: old.bounds.insetBy(dx: -40, dy: -40))
            hole.append(blob)
            return (hole.cgPath, blob.cgPath)
        }

        let mask = CAShapeLayer()
        mask.frame = old.bounds
        mask.fillRule = .evenOdd
        mask.path = paths[0].hole
        old.layer.mask = mask

        CATransaction.begin()
        CATransaction.setCompletionBlock { [old] in
            Task { @MainActor in old.removeFromSuperview() }
        }
        mask.path = paths[Self.steps].hole
        mask.add(keyframes("path", paths.map { $0.hole }, Self.spread), forKey: "wave")
        CATransaction.commit()

        addGlow(paths.map { $0.edge })
        addSparks()
        addEmblem()

        UIImpactFeedbackGenerator(style: .soft).impactOccurred()
        Task { @MainActor [stage] in
            try? await Task.sleep(nanoseconds: 420_000_000)
            UIImpactFeedbackGenerator(style: .light).impactOccurred(intensity: 0.7)
            try? await Task.sleep(nanoseconds: 1_300_000_000)
            stage.removeFromSuperview()
        }
    }

    // MARK: - Fala

    /// Brzeg fali w chwili t (0…1): koło z kilkoma falującymi „językami”, które wygładzają się ku końcowi.
    private func wave(at t: Double) -> UIBezierPath {
        let bounds = old.bounds
        let far = [CGPoint(x: 0, y: 0), CGPoint(x: bounds.maxX, y: 0), CGPoint(x: 0, y: bounds.maxY), CGPoint(x: bounds.maxX, y: bounds.maxY)]
            .map { hypot($0.x - start.x, $0.y - start.y) }.max() ?? bounds.height
        // Powoli rusza, potem przyspiesza; zapas 18% chowa falujący brzeg poza ekranem.
        let eased = t < 0.5 ? 4 * t * t * t : 1 - pow(-2 * t + 2, 3) / 2
        let radius = 2 + Double(far) * 1.18 * eased
        let wobble = 0.15 * sin(.pi * min(1, t * 1.15)) + 0.012

        let count = 72
        let points = (0..<count).map { index -> CGPoint in
            let angle = Double(index) / Double(count) * 2 * .pi
            let ripple = 0.55 * sin(3 * angle + 5 * t) + 0.3 * sin(5 * angle - 7 * t + 1.3) + 0.15 * sin(9 * angle + 9 * t)
            let r = radius * (1 + wobble * ripple)
            return CGPoint(x: Double(start.x) + cos(angle) * r, y: Double(start.y) + sin(angle) * r)
        }
        func middle(_ a: CGPoint, _ b: CGPoint) -> CGPoint { CGPoint(x: (a.x + b.x) / 2, y: (a.y + b.y) / 2) }
        // Tyle samo punktów w każdej klatce – dzięki temu Core Animation płynnie przechodzi między nimi.
        let path = UIBezierPath()
        path.move(to: middle(points[count - 1], points[0]))
        for index in 0..<count {
            path.addQuadCurve(to: middle(points[index], points[(index + 1) % count]), controlPoint: points[index])
        }
        path.close()
        return path
    }

    private func keyframes(_ keyPath: String, _ values: [Any], _ duration: Double) -> CAKeyframeAnimation {
        let animation = CAKeyframeAnimation(keyPath: keyPath)
        animation.values = values
        animation.duration = duration
        animation.calculationMode = .linear // tempo jest już w samych klatkach
        return animation
    }

    /// Świecący brzeg: jasna kreska i dwie szersze, coraz bledsze poświaty.
    private func addGlow(_ edges: [CGPath]) {
        for (index, style) in [(26.0, 0.22), (11.0, 0.5), (3.0, 1.0)].enumerated() {
            let ring = CAShapeLayer()
            ring.frame = stage.bounds
            ring.fillColor = nil
            ring.strokeColor = glow[2 - index].cgColor
            ring.lineWidth = style.0
            ring.opacity = 0
            ring.path = edges.last
            ring.shadowColor = glow[1].cgColor
            ring.shadowRadius = 14
            ring.shadowOpacity = index == 2 ? 0.9 : 0
            ring.shadowOffset = .zero
            stage.layer.addSublayer(ring)
            ring.add(keyframes("path", edges, Self.spread), forKey: "wave")
            let fade = CAKeyframeAnimation(keyPath: "opacity")
            fade.values = [0, style.1, style.1, 0]
            fade.keyTimes = [0, 0.12, 0.6, 1]
            fade.duration = Self.spread
            ring.add(fade, forKey: "fade")
        }
    }

    // MARK: - Iskry

    private func addSparks() {
        let emitter = CAEmitterLayer()
        emitter.frame = stage.bounds
        emitter.emitterPosition = start
        emitter.emitterSize = CGSize(width: 24, height: 24)
        emitter.emitterShape = .circle
        emitter.renderMode = .additive
        emitter.beginTime = CACurrentMediaTime()
        emitter.emitterCells = glow.enumerated().map { index, color in
            let cell = CAEmitterCell()
            cell.contents = (toDark ? Self.star : Self.dot).cgImage
            cell.color = color.cgColor
            cell.birthRate = 90
            cell.lifetime = 1.0
            cell.lifetimeRange = 0.35
            cell.velocity = 330 - CGFloat(index) * 60
            cell.velocityRange = 190
            cell.emissionRange = .pi * 2
            cell.scale = 0.34
            cell.scaleRange = 0.26
            cell.scaleSpeed = -0.22
            cell.alphaSpeed = -0.95
            cell.spin = 1.5
            cell.spinRange = 4
            return cell
        }
        stage.layer.addSublayer(emitter)
        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 220_000_000)
            emitter.birthRate = 0 // jeden wybuch, a nie fontanna
        }
    }

    private static let star = UIGraphicsImageRenderer(size: CGSize(width: 40, height: 40)).image { _ in
        let path = UIBezierPath()
        let center = CGPoint(x: 20, y: 20)
        path.move(to: CGPoint(x: 20, y: 0))
        for tip in [CGPoint(x: 40, y: 20), CGPoint(x: 20, y: 40), CGPoint(x: 0, y: 20), CGPoint(x: 20, y: 0)] {
            path.addQuadCurve(to: tip, controlPoint: center)
        }
        UIColor.white.setFill()
        path.fill()
    }

    private static let dot = UIGraphicsImageRenderer(size: CGSize(width: 40, height: 40)).image { context in
        let colors = [UIColor.white.cgColor, UIColor.white.withAlphaComponent(0).cgColor] as CFArray
        guard let gradient = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(), colors: colors, locations: [0, 1]) else { return }
        let center = CGPoint(x: 20, y: 20)
        context.cgContext.drawRadialGradient(gradient, startCenter: center, startRadius: 2, endCenter: center, endRadius: 20, options: [])
    }

    // MARK: - Słońce i księżyc

    /// Wylatuje łukiem spod palca na środek ekranu, po drodze zmienia się i znika.
    private func addEmblem() {
        let side: CGFloat = 132, middle = side / 2, disc: CGFloat = 34
        let emblem = CALayer()
        emblem.bounds = CGRect(x: 0, y: 0, width: side, height: side)
        emblem.position = start
        emblem.opacity = 0
        emblem.shadowColor = glow[1].cgColor
        emblem.shadowRadius = 22
        emblem.shadowOpacity = 0.9
        emblem.shadowOffset = .zero

        let sun = UIColor(hex: 0xFFC247).cgColor, moon = UIColor(hex: 0xEAF0FF).cgColor
        let from = toDark ? sun : moon, to = toDark ? moon : sun

        // Promienie: przy zachodzie chowają się w tarczę, przy wschodzie z niej wyrastają.
        let rays = CAReplicatorLayer()
        rays.frame = emblem.bounds
        rays.instanceCount = 8
        rays.instanceTransform = CATransform3DMakeRotation(.pi / 4, 0, 0, 1)
        let ray = CALayer()
        ray.backgroundColor = sun
        ray.cornerRadius = 3.5
        ray.bounds = CGRect(x: 0, y: 0, width: 7, height: 15)
        ray.position = CGPoint(x: middle, y: middle - disc - 16)
        rays.addSublayer(ray)
        emblem.addSublayer(rays)

        let body = CAShapeLayer()
        body.frame = emblem.bounds
        body.path = UIBezierPath(ovalIn: CGRect(x: middle - disc, y: middle - disc, width: disc * 2, height: disc * 2)).cgPath
        // Drugie koło wycina z tarczy sierp.
        func bite(_ offset: CGPoint) -> CGPath {
            let path = UIBezierPath(rect: emblem.bounds)
            path.append(UIBezierPath(ovalIn: CGRect(x: middle - 29 + offset.x, y: middle - 29 + offset.y, width: 58, height: 58)))
            return path.cgPath
        }
        let crescent = bite(CGPoint(x: 17, y: -13)), full = bite(CGPoint(x: 78, y: -62))
        let cut = CAShapeLayer()
        cut.frame = emblem.bounds
        cut.fillRule = .evenOdd
        body.mask = cut
        emblem.addSublayer(body)
        stage.layer.addSublayer(emblem)

        let total = 1.45, now = CACurrentMediaTime()
        func add(_ layer: CALayer, _ keyPath: String, _ values: [Any], _ times: [NSNumber], length: Double = total) {
            let animation = CAKeyframeAnimation(keyPath: keyPath)
            animation.values = values
            animation.keyTimes = times
            animation.duration = length
            animation.beginTime = layer.convertTime(now, from: nil)
            animation.timingFunctions = Array(repeating: CAMediaTimingFunction(name: .easeInEaseOut), count: values.count - 1)
            animation.fillMode = .both
            animation.isRemovedOnCompletion = false
            layer.add(animation, forKey: keyPath)
        }

        let end = CGPoint(x: stage.bounds.midX, y: stage.bounds.height * 0.4)
        let flight = UIBezierPath()
        flight.move(to: start)
        // Łuk wybrzusza się w bok, jak droga słońca po niebie.
        let bulge: CGFloat = start.x < stage.bounds.midX ? 1 : -1
        flight.addQuadCurve(to: end, controlPoint: CGPoint(x: (start.x + end.x) / 2 + bulge * 110, y: min(start.y, end.y) - 90))
        let fly = CAKeyframeAnimation(keyPath: "position")
        fly.path = flight.cgPath
        fly.duration = 0.62
        fly.beginTime = emblem.convertTime(now, from: nil)
        fly.timingFunction = CAMediaTimingFunction(controlPoints: 0.2, 0.8, 0.3, 1)
        fly.fillMode = .both
        fly.isRemovedOnCompletion = false
        emblem.add(fly, forKey: "position")

        add(emblem, "opacity", [0, 1, 1, 0], [0, 0.12, 0.76, 1])
        add(emblem, "transform.scale", [0.25, 1.12, 1.0, 1.0, 1.7], [0, 0.36, 0.46, 0.76, 1])
        add(rays, "transform.rotation.z", [toDark ? 0 : -1.6, toDark ? 1.6 : 0.4], [0, 1])
        add(ray, "transform.scale", toDark ? [1, 1, 0, 0] : [0, 0, 1, 1], [0, 0.28, 0.55, 1])
        add(ray, "opacity", toDark ? [1, 1, 0, 0] : [0, 0, 1, 1], [0, 0.28, 0.5, 1])
        add(body, "fillColor", [from, from, to, to], [0, 0.28, 0.55, 1])
        add(cut, "path", toDark ? [full, full, crescent, crescent] : [crescent, crescent, full, full], [0, 0.28, 0.58, 1])
    }
}
