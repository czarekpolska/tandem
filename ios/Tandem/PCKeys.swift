import SwiftUI
import UIKit

/// Klawisz komputera na ekranie iPhone'a.
struct PCKeySpec {
    enum Kind { case key, modifier, action }

    /// Nazwa wysyłana na komputer („f4”, „alt”) albo nazwa czynności („abc”).
    let id: String
    var title = ""
    var icon: String?
    var kind = Kind.key
    /// Szerokość względem zwykłego klawisza.
    var weight: CGFloat = 1
    /// Przytrzymany powtarza się, jak strzałka albo kasowanie.
    var repeats = false
    let label: String

    static func key(_ id: String, _ title: String, _ label: String? = nil, repeats: Bool = false) -> PCKeySpec {
        PCKeySpec(id: id, title: title, repeats: repeats, label: label ?? title)
    }

    static func symbol(_ id: String, _ icon: String, _ label: String, kind: Kind = .key, weight: CGFloat = 1, repeats: Bool = false) -> PCKeySpec {
        PCKeySpec(id: id, icon: icon, kind: kind, weight: weight, repeats: repeats, label: label)
    }

    static func modifier(_ id: String, _ title: String) -> PCKeySpec { PCKeySpec(id: id, title: title, kind: .modifier, label: title) }

    static let windows = symbol("win", "square.grid.2x2.fill", "Windows", kind: .modifier)
}

@MainActor
protocol PCKeysTarget: AnyObject {
    func modifier(_ id: String, down: Bool)
    func press(_ key: String, with extra: [String])
    func action(_ id: String)
}

/// Klawisze, które można wciskać kilkoma palcami naraz, jak na prawdziwej klawiaturze (Alt trzymany, F4 stuknięte).
/// Zwykłe przyciski SwiftUI tego nie gwarantują, dlatego dotyk obsługujemy tu sami.
final class PCKeysView: UIView {
    weak var target: PCKeysTarget?
    /// Ctrl, Alt, Shift i Win, które teraz działają – świecą się na biało.
    var active: Set<String> = [] {
        didSet { if active != oldValue { refresh() } }
    }

    private struct Cap {
        let spec: PCKeySpec
        let view: UIView
        let content: UIView
    }

    private let rows: [[Cap]]
    private var held: [ObjectIdentifier: (row: Int, column: Int)] = [:]
    private var repeating: [ObjectIdentifier: Task<Void, Never>] = [:]
    private let haptic = UIImpactFeedbackGenerator(style: .light)
    private let gap: CGFloat = 6

    init(rows specs: [[PCKeySpec]]) {
        rows = specs.map { row in
            row.map { spec in
                let view = UIView()
                view.isUserInteractionEnabled = false
                view.layer.cornerRadius = 11
                view.layer.cornerCurve = .continuous
                let content: UIView
                if let icon = spec.icon {
                    let image = UIImageView(image: UIImage(systemName: icon, withConfiguration: UIImage.SymbolConfiguration(pointSize: 16, weight: .medium)))
                    image.contentMode = .center
                    content = image
                } else {
                    let label = UILabel()
                    label.text = spec.title
                    label.textAlignment = .center
                    label.font = .systemFont(ofSize: 15, weight: .medium)
                    label.adjustsFontSizeToFitWidth = true
                    label.minimumScaleFactor = 0.7
                    content = label
                }
                view.addSubview(content)
                view.isAccessibilityElement = true
                view.accessibilityLabel = spec.label
                view.accessibilityTraits = .keyboardKey
                return Cap(spec: spec, view: view, content: content)
            }
        }
        super.init(frame: .zero)
        isMultipleTouchEnabled = true
        for cap in rows.joined() { addSubview(cap.view) }
        refresh()
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) nieużywane") }

    override func willMove(toWindow newWindow: UIWindow?) {
        super.willMove(toWindow: newWindow)
        if newWindow == nil { releaseAll() }
    }

    override func layoutSubviews() {
        super.layoutSubviews()
        let area = bounds
        let height = (area.height - gap * CGFloat(rows.count - 1)) / CGFloat(max(rows.count, 1))
        for (index, row) in rows.enumerated() {
            let total = row.reduce(0) { $0 + $1.spec.weight }
            let unit = (area.width - gap * CGFloat(row.count - 1)) / max(total, 1)
            var x = area.minX
            for cap in row {
                let width = unit * cap.spec.weight
                // bounds i center zamiast frame: klawisz może być akurat pomniejszony wciśnięciem.
                cap.view.bounds = CGRect(x: 0, y: 0, width: width, height: height)
                cap.view.center = CGPoint(x: x + width / 2, y: area.minY + CGFloat(index) * (height + gap) + height / 2)
                cap.content.frame = cap.view.bounds.insetBy(dx: 3, dy: 0)
                x += width + gap
            }
        }
    }

    // MARK: - Dotyk

    override func touchesBegan(_ touches: Set<UITouch>, with event: UIEvent?) {
        for touch in touches {
            guard let place = nearest(to: touch.location(in: self)) else { continue }
            let id = ObjectIdentifier(touch), spec = rows[place.row][place.column].spec
            held[id] = place
            haptic.impactOccurred(intensity: 0.6)
            switch spec.kind {
            case .modifier:
                target?.modifier(spec.id, down: true)
            case .key:
                target?.press(spec.id, with: [])
                if spec.repeats { startRepeating(id, spec.id) }
            case .action:
                break // dopiero po puszczeniu, bo zwykle zmienia układ klawiszy
            }
        }
        refresh()
    }

    override func touchesEnded(_ touches: Set<UITouch>, with event: UIEvent?) { release(touches, cancelled: false) }
    override func touchesCancelled(_ touches: Set<UITouch>, with event: UIEvent?) { release(touches, cancelled: true) }

    private func release(_ touches: Set<UITouch>, cancelled: Bool) {
        for touch in touches {
            let id = ObjectIdentifier(touch)
            guard let place = held.removeValue(forKey: id) else { continue }
            repeating.removeValue(forKey: id)?.cancel()
            let spec = rows[place.row][place.column].spec
            if spec.kind == .modifier { target?.modifier(spec.id, down: false) }
            if spec.kind == .action, !cancelled { target?.action(spec.id) }
        }
        refresh()
    }

    private func releaseAll() {
        for task in repeating.values { task.cancel() }
        repeating = [:]
        for place in held.values {
            let spec = rows[place.row][place.column].spec
            if spec.kind == .modifier { target?.modifier(spec.id, down: false) }
        }
        held = [:]
    }

    private func startRepeating(_ id: ObjectIdentifier, _ key: String) {
        repeating[id] = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 420_000_000)
            while !Task.isCancelled, let self {
                self.target?.press(key, with: [])
                try? await Task.sleep(nanoseconds: 55_000_000)
            }
        }
    }

    /// Klawisz pod palcem; szczelina między klawiszami należy do najbliższego.
    private func nearest(to point: CGPoint) -> (row: Int, column: Int)? {
        var best: (row: Int, column: Int)?
        var distance = CGFloat(18)
        for (r, row) in rows.enumerated() {
            for (c, cap) in row.enumerated() {
                let half = CGSize(width: cap.view.bounds.width / 2, height: cap.view.bounds.height / 2)
                let dx = max(abs(point.x - cap.view.center.x) - half.width, 0), dy = max(abs(point.y - cap.view.center.y) - half.height, 0)
                let away = hypot(dx, dy)
                if away < distance {
                    distance = away
                    best = (r, c)
                }
            }
        }
        return best
    }

    // MARK: - Wygląd

    private func refresh() {
        for (r, row) in rows.enumerated() {
            for (c, cap) in row.enumerated() {
                let down = held.values.contains { $0.row == r && $0.column == c }
                let lit = cap.spec.kind == .modifier && active.contains(cap.spec.id)
                let ink = UIColor(hex: lit ? 0x171717 : 0xF3F3F2)
                (cap.content as? UILabel)?.textColor = ink
                cap.content.tintColor = ink
                cap.view.accessibilityTraits = lit ? [.keyboardKey, .selected] : .keyboardKey
                UIView.animate(withDuration: down ? 0.06 : 0.16, delay: 0, options: [.allowUserInteraction, .beginFromCurrentState]) {
                    cap.view.backgroundColor = UIColor(hex: lit ? 0xF3F3F2 : down ? 0x48484B : 0x262628)
                    cap.view.transform = down ? CGAffineTransform(scaleX: 0.95, y: 0.95) : .identity
                }
            }
        }
    }
}

/// Rząd klawiszy w układzie SwiftUI.
struct PCKeyRowView: UIViewRepresentable {
    let keys: [PCKeySpec]
    let active: Set<String>
    let target: PCKeysTarget

    func makeUIView(context: Context) -> PCKeysView {
        let view = PCKeysView(rows: [keys])
        view.target = target
        view.active = active
        return view
    }

    func updateUIView(_ view: PCKeysView, context: Context) { view.active = active }
}

/// Klawisze komputera w miejscu klawiatury iPhone'a: F1–F12, strzałki i reszta, której na niej nie ma.
final class PCKeyPad: UIInputView {
    private static let functionKeys: [PCKeySpec] = (1...12).map { number in PCKeySpec.key("f\(number)", "F\(number)") }
    private static let first: [PCKeySpec] = [.key("esc", "Esc", "Escape")]
    private static let second: [PCKeySpec] = [.key("delete", "Del", "Delete", repeats: true)]
    private static let third: [PCKeySpec] = [
        .key("tab", "Tab"), .key("insert", "Ins", "Insert"), .key("home", "Home"), .key("pgup", "PgUp", "Page Up", repeats: true),
        .symbol("up", "arrow.up", "Strzałka w górę", repeats: true), .key("pgdn", "PgDn", "Page Down", repeats: true),
    ]
    private static let fourth: [PCKeySpec] = [
        .key("print", "PrtSc", "Print Screen"), .key("end", "End"), .symbol("back", "delete.left", "Kasuj", repeats: true),
        .symbol("left", "arrow.left", "Strzałka w lewo", repeats: true), .symbol("down", "arrow.down", "Strzałka w dół", repeats: true),
        .symbol("right", "arrow.right", "Strzałka w prawo", repeats: true),
    ]
    private static let fifth: [PCKeySpec] = [
        .modifier("ctrl", "Ctrl"), .modifier("shift", "Shift"), .modifier("alt", "Alt"), .windows,
        PCKeySpec(id: "space", title: "Spacja", weight: 1.7, repeats: true, label: "Spacja"), .symbol("enter", "return", "Enter", weight: 1.2),
    ]

    let keys = PCKeysView(rows: [first + Array(functionKeys.prefix(6)), second + Array(functionKeys.suffix(6)), third, fourth, fifth])
    private var height: NSLayoutConstraint?

    init() {
        super.init(frame: CGRect(x: 0, y: 0, width: 390, height: 300), inputViewStyle: .keyboard)
        allowsSelfSizing = true
        translatesAutoresizingMaskIntoConstraints = false
        backgroundColor = UIColor(hex: 0x0B0B0C)
        addSubview(keys)
        let height = heightAnchor.constraint(equalToConstant: 300)
        height.priority = .init(999)
        height.isActive = true
        self.height = height
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) nieużywane") }

    override func didMoveToWindow() {
        super.didMoveToWindow()
        fit()
    }

    override func safeAreaInsetsDidChange() {
        super.safeAreaInsetsDidChange()
        fit()
    }

    override func traitCollectionDidChange(_ previous: UITraitCollection?) {
        super.traitCollectionDidChange(previous)
        fit()
    }

    /// W poziomie klawisze są niższe, żeby zostało miejsce na obraz.
    private func fit() {
        let rows: CGFloat = traitCollection.verticalSizeClass == .compact ? 178 : 246
        height?.constant = rows + 14 + safeAreaInsets.bottom
        setNeedsLayout()
    }

    override func layoutSubviews() {
        super.layoutSubviews()
        let side = max(8, safeAreaInsets.left, safeAreaInsets.right)
        keys.frame = CGRect(x: side, y: 6, width: bounds.width - side * 2, height: bounds.height - 14 - safeAreaInsets.bottom)
    }
}
