import AVFoundation
import UIKit

/// Co palce na gładziku albo na obrazie znaczą dla komputera.
@MainActor
protocol PCTouchTarget: AnyObject {
    /// Przesunięcie kursora w pikselach komputera.
    func pointerMoved(_ dx: Double, _ dy: Double)
    func clicked(_ button: String)
    /// Przeciąganie: lewy przycisk trzymany.
    func dragging(_ on: Bool)
    /// Przewijanie w punktach ekranu (w dół = treść w dół, jak na iPhonie).
    func scrolled(_ dx: CGFloat, _ dy: CGFloat)
    /// Powiększanie obrazu na telefonie; punkt w układzie widoku `view`.
    func pinched(_ factor: CGFloat, at point: CGPoint, in view: UIView)
    /// Przesuwanie powiększonego obrazu; false = nie ma czego przesuwać.
    func panned(_ dx: CGFloat, _ dy: CGFloat) -> Bool
    func touched(_ phase: String, at point: CGPoint)
}

/// Rozpoznaje gesty. Jeden widok obsługuje oba tryby: gładzik (`direct = false`) i dotyk wprost na obrazie.
///
/// Gładzik: ruch = kursor, stuknięcie = klik, dwa stuknięcia = dwuklik, stuknięcie i przytrzymanie albo samo przytrzymanie = przeciąganie,
/// stuknięcie dwoma palcami = prawy przycisk, dwa palce = przewijanie, szczypanie = powiększanie.
/// Dotyk: jeden palec trafia do Windowsa jako prawdziwe dotknięcie, dwa palce powiększają i przesuwają obraz.
class PCTouchView: UIView {
    weak var target: PCTouchTarget?
    var direct = false {
        didSet { if direct != oldValue { reset(cancelled: true) } }
    }

    private enum Kind { case undecided, scroll, zoom }

    private var active: [UITouch] = []
    private var maxFingers = 0
    private var startedAt: TimeInterval = 0
    private var startPoint = CGPoint.zero
    private var moved = false
    private var isDragging = false
    private var lastTap: (time: TimeInterval, point: CGPoint)?
    /// Drugie dotknięcie zaraz po stuknięciu – ruch będzie przeciąganiem.
    private var afterTap = false
    private var hold: Task<Void, Never>?

    private var kind = Kind.undecided
    private var pairStart = (center: CGPoint.zero, distance: CGFloat(1))
    private var pairLast = (center: CGPoint.zero, distance: CGFloat(1))

    /// Dotyk: czy Windows wie już o palcu. Czekamy chwilę, bo to może być początek szczypania.
    private var pressed = false

    private var momentum: CADisplayLink?
    private var velocity = CGVector.zero
    private var lastScroll: TimeInterval = 0

    override init(frame: CGRect) {
        super.init(frame: frame)
        isMultipleTouchEnabled = true
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) nieużywane") }

    override func willMove(toWindow newWindow: UIWindow?) {
        super.willMove(toWindow: newWindow)
        if newWindow == nil {
            reset(cancelled: true)
            stopMomentum()
        }
    }

    // MARK: - Dotknięcia

    override func touchesBegan(_ touches: Set<UITouch>, with event: UIEvent?) {
        stopMomentum()
        let fresh = active.isEmpty
        active.append(contentsOf: touches.filter { !active.contains($0) })
        maxFingers = max(fresh ? 0 : maxFingers, active.count)

        if fresh, let touch = active.first {
            startedAt = touch.timestamp
            startPoint = touch.location(in: self)
            moved = false
            kind = .undecided
            pressed = false
            if direct {
                wait(0.06) { $0.press() }
            } else {
                afterTap = lastTap.map { touch.timestamp - $0.time < 0.3 && Self.distance($0.point, startPoint) < 40 } ?? false
                wait(0.45) { view in
                    guard !view.moved, view.active.count == 1, !view.isDragging else { return }
                    view.startDrag()
                }
            }
        }
        if active.count == 2 {
            hold?.cancel()
            pairStart = pair()
            pairLast = pairStart
            kind = .undecided
            if direct, pressed {
                // To jednak szczypanie: Windows dostaje „palec zabrany”, a nie kliknięcie.
                target?.touched("cancel", at: startPoint)
                pressed = false
            }
        }
    }

    override func touchesMoved(_ touches: Set<UITouch>, with event: UIEvent?) {
        if active.count >= 2 {
            pairMoved(at: event?.timestamp ?? 0)
            return
        }
        // Po oderwaniu jednego z dwóch palców drugi nie rusza już kursorem.
        guard maxFingers == 1, let touch = active.first, touches.contains(touch) else { return }
        let point = touch.location(in: self), previous = touch.previousLocation(in: self)
        if direct {
            if !pressed, Self.distance(point, startPoint) > 4 { press() }
            if pressed { target?.touched("move", at: point) }
            return
        }
        if !moved {
            guard Self.distance(point, startPoint) > 4 else { return }
            moved = true
            if afterTap, !isDragging { startDrag() }
        }
        let dx = Double(point.x - previous.x), dy = Double(point.y - previous.y)
        // Wolny ruch jest dokładny, szybki przelatuje przez cały ekran.
        let elapsed = max(touch.timestamp - lastMove, 0.004)
        lastMove = touch.timestamp
        let speed = hypot(dx, dy) / min(elapsed, 0.05)
        let gain = 1.3 + min(speed / 450, 3.2)
        target?.pointerMoved(dx * gain, dy * gain)
    }

    private var lastMove: TimeInterval = 0

    override func touchesEnded(_ touches: Set<UITouch>, with event: UIEvent?) { finish(touches, cancelled: false) }
    override func touchesCancelled(_ touches: Set<UITouch>, with event: UIEvent?) { finish(touches, cancelled: true) }

    private func finish(_ touches: Set<UITouch>, cancelled: Bool) {
        let time = touches.first?.timestamp ?? 0
        let point = active.first.map { $0.location(in: self) } ?? startPoint
        active.removeAll { touches.contains($0) }
        guard active.isEmpty else {
            if active.count == 1, kind == .scroll, !cancelled { startMomentum(at: time) }
            return
        }
        hold?.cancel()
        if cancelled {
            reset(cancelled: true)
            return
        }
        if maxFingers == 2, kind == .scroll, momentum == nil { startMomentum(at: time) } // oba palce puszczone naraz
        let quick = time - startedAt < 0.3
        if direct {
            guard maxFingers == 1 else { return }
            if pressed {
                target?.touched("up", at: point)
                pressed = false
            } else {
                // Bardzo krótkie stuknięcie: Windows potrzebuje chwili między dotknięciem a puszczeniem.
                target?.touched("down", at: startPoint)
                let target = self.target, spot = startPoint
                Task { @MainActor in
                    try? await Task.sleep(nanoseconds: 40_000_000)
                    target?.touched("up", at: spot)
                }
            }
            return
        }
        if isDragging {
            isDragging = false
            target?.dragging(false)
            lastTap = nil
        } else if maxFingers == 2 {
            if kind == .undecided, time - startedAt < 0.4 { target?.clicked("right") }
        } else if maxFingers == 1, !moved, quick {
            target?.clicked("left")
            lastTap = (time, point)
            return
        }
        lastTap = nil
    }

    private func reset(cancelled: Bool) {
        hold?.cancel()
        if isDragging { target?.dragging(false) }
        if pressed { target?.touched("cancel", at: startPoint) }
        isDragging = false
        pressed = false
        active = []
        lastTap = nil
        kind = .undecided
    }

    private func wait(_ seconds: Double, _ action: @escaping @MainActor (PCTouchView) -> Void) {
        hold?.cancel()
        hold = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: UInt64(seconds * 1_000_000_000))
            guard !Task.isCancelled, let self else { return }
            action(self)
        }
    }

    private func press() {
        guard !pressed, active.count == 1, maxFingers == 1 else { return }
        hold?.cancel()
        pressed = true
        target?.touched("down", at: startPoint)
    }

    private func startDrag() {
        isDragging = true
        UIImpactFeedbackGenerator(style: .medium).impactOccurred()
        target?.dragging(true)
    }

    // MARK: - Dwa palce

    private func pair() -> (center: CGPoint, distance: CGFloat) {
        guard active.count >= 2 else { return pairLast }
        let a = active[0].location(in: self), b = active[1].location(in: self)
        return (CGPoint(x: (a.x + b.x) / 2, y: (a.y + b.y) / 2), max(Self.distance(a, b), 1))
    }

    private func pairMoved(at time: TimeInterval) {
        let now = pair()
        if kind == .undecided {
            let pan = Self.distance(now.center, pairStart.center), stretch = abs(now.distance - pairStart.distance)
            guard max(pan, stretch) > 8 else { return }
            kind = stretch > pan ? .zoom : .scroll
            pairLast = now
            lastScroll = time
            velocity = .zero
            return
        }
        let dx = now.center.x - pairLast.center.x, dy = now.center.y - pairLast.center.y
        if kind == .zoom {
            target?.pinched(now.distance / pairLast.distance, at: now.center, in: self)
            _ = target?.panned(dx, dy) // obraz idzie za palcami także w bok
        } else if !(direct && target?.panned(dx, dy) == true) {
            target?.scrolled(dx, dy)
            let elapsed = CGFloat(max(time - lastScroll, 0.004))
            velocity = CGVector(dx: velocity.dx * 0.6 + dx / elapsed * 0.4, dy: velocity.dy * 0.6 + dy / elapsed * 0.4)
        }
        lastScroll = time
        pairLast = now
    }

    /// Po puszczeniu strona jedzie jeszcze chwilę sama, jak na iPhonie.
    private func startMomentum(at time: TimeInterval) {
        guard time - lastScroll < 0.08, hypot(velocity.dx, velocity.dy) > 180 else { return }
        let link = CADisplayLink(target: Weak(self), selector: #selector(Weak.tick(_:)))
        link.add(to: .main, forMode: .common)
        momentum = link
    }

    private func stopMomentum() {
        momentum?.invalidate()
        momentum = nil
    }

    fileprivate func coast(_ step: CGFloat) {
        target?.scrolled(velocity.dx * step, velocity.dy * step)
        let slow = pow(0.05, step)
        velocity = CGVector(dx: velocity.dx * slow, dy: velocity.dy * slow)
        if hypot(velocity.dx, velocity.dy) < 25 { stopMomentum() }
    }

    /// CADisplayLink trzyma swój cel – pośrednik, żeby widok mógł zniknąć.
    private final class Weak: NSObject {
        weak var view: PCTouchView?
        init(_ view: PCTouchView) { self.view = view }

        @MainActor @objc func tick(_ link: CADisplayLink) {
            guard let view else {
                link.invalidate()
                return
            }
            view.coast(CGFloat(min(link.targetTimestamp - link.timestamp, 0.05)))
        }
    }

    private static func distance(_ a: CGPoint, _ b: CGPoint) -> CGFloat { hypot(a.x - b.x, a.y - b.y) }
}

/// Obraz komputera z kursorem. Powiększa się i przesuwa, a w trybie gładzika sam jedzie za kursorem.
final class PCCanvasView: PCTouchView {
    /// Klawiatura w poziomie zabiera połowę wysokości: obraz zostaje na całą szerokość, a widać część przy kursorze.
    var fillsWidth = false {
        didSet { if fillsWidth != oldValue { setNeedsLayout() } }
    }

    private(set) var zoom: CGFloat = 1
    var onZoom: ((CGFloat) -> Void)?

    private let content = UIView()
    private let video = AVSampleBufferDisplayLayer()
    private let cursorLayer = CALayer()
    private let finger = UIView()
    private var pixels = CGSize(width: 1920, height: 1080)
    private var cursor = CGPoint(x: 960, y: 540)
    private var cursorVisible = false
    /// Wiemy, gdzie jest kursor, nawet jeśli rysuje go sam komputer.
    private var cursorKnown = false
    private var shape: PCScreenClient.Cursor?
    /// Lewy górny róg obrazu względem widoku.
    private var origin = CGPoint.zero

    var needsKeyframe: (() -> Void)?

    override init(frame: CGRect) {
        super.init(frame: frame)
        clipsToBounds = true
        backgroundColor = .black
        content.isUserInteractionEnabled = false
        addSubview(content)
        video.videoGravity = .resize
        content.layer.addSublayer(video)
        cursorLayer.isHidden = true
        cursorLayer.contentsGravity = .resize
        content.layer.addSublayer(cursorLayer)

        finger.isUserInteractionEnabled = false
        finger.frame.size = CGSize(width: 46, height: 46)
        finger.layer.cornerRadius = 23
        finger.layer.borderWidth = 2
        finger.layer.borderColor = UIColor(hex: 0x2F8FF0).cgColor
        finger.backgroundColor = UIColor(hex: 0x2F8FF0).withAlphaComponent(0.28)
        finger.alpha = 0
        addSubview(finger)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) nieużywane") }

    // MARK: - Obraz

    func show(_ sample: CMSampleBuffer) {
        if video.status == .failed || video.requiresFlushToResumeDecoding {
            video.flush()
            needsKeyframe?()
        }
        video.enqueue(sample)
    }

    func clear() {
        video.flushAndRemoveImage()
        cursorVisible = false
        updateCursor()
    }

    func resize(_ pixels: CGSize) {
        guard pixels.width > 0, pixels.height > 0, pixels != self.pixels else { return }
        self.pixels = pixels
        cursor = CGPoint(x: pixels.width / 2, y: pixels.height / 2)
        zoom = 1
        onZoom?(1)
        setNeedsLayout()
    }

    func moveCursor(_ point: CGPoint, visible: Bool, drawn: Bool) {
        cursorVisible = visible
        cursorKnown = visible || drawn
        if drawn {
            cursor = point
        } else if visible {
            // Komputer podaje róg obrazka; dalej liczy się czubek kursora.
            cursor = CGPoint(x: point.x + (shape?.hot.x ?? 0), y: point.y + (shape?.hot.y ?? 0))
        }
        if cursorKnown, !direct { follow() }
        updateCursor()
    }

    func setShape(_ shape: PCScreenClient.Cursor) {
        let old = self.shape?.hot ?? .zero
        self.shape = shape
        if cursorVisible { cursor = CGPoint(x: cursor.x - old.x + shape.hot.x, y: cursor.y - old.y + shape.hot.y) }
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        cursorLayer.contents = shape.image
        CATransaction.commit()
        updateCursor()
    }

    // MARK: - Układ

    override func layoutSubviews() {
        super.layoutSubviews()
        if direct { place() } else { follow() }
    }

    private var baseScale: CGFloat {
        let across = bounds.width / pixels.width
        return fillsWidth ? across : min(across, bounds.height / pixels.height)
    }

    private var scale: CGFloat { max(baseScale * zoom, 0.0001) }

    /// Obraz nie odsłania pustego miejsca: mniejszy od widoku stoi na środku, większy dochodzi najdalej do krawędzi.
    private func place() {
        guard bounds.width > 0, bounds.height > 0 else { return }
        let size = CGSize(width: pixels.width * scale, height: pixels.height * scale)
        func clamp(_ value: CGFloat, _ length: CGFloat, _ room: CGFloat) -> CGFloat {
            length <= room ? (room - length) / 2 : min(0, max(room - length, value))
        }
        origin = CGPoint(x: clamp(origin.x, size.width, bounds.width), y: clamp(origin.y, size.height, bounds.height))
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        content.frame = CGRect(origin: origin, size: size)
        video.frame = content.bounds
        CATransaction.commit()
        updateCursor()
    }

    /// Kursor zostaje w środkowej części widoku; obraz przesuwa się pod nim.
    private func follow() {
        let marginX = bounds.width * 0.25, marginY = bounds.height * 0.25
        let x = origin.x + cursor.x * scale, y = origin.y + cursor.y * scale
        if x < marginX { origin.x += marginX - x } else if x > bounds.width - marginX { origin.x -= x - (bounds.width - marginX) }
        if y < marginY { origin.y += marginY - y } else if y > bounds.height - marginY { origin.y -= y - (bounds.height - marginY) }
        place()
    }

    private func updateCursor() {
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        defer { CATransaction.commit() }
        guard cursorVisible, let shape, shape.size.height > 0 else {
            cursorLayer.isHidden = true
            return
        }
        // Zmniejszony razem z obrazem byłby kropką – nie schodzi poniżej 20 pt.
        let factor = max(scale, 20 / shape.size.height)
        cursorLayer.isHidden = false
        cursorLayer.frame = CGRect(x: cursor.x * scale - shape.hot.x * factor, y: cursor.y * scale - shape.hot.y * factor,
                                   width: shape.size.width * factor, height: shape.size.height * factor)
    }

    // MARK: - Powiększanie

    func magnify(_ factor: CGFloat, around point: CGPoint) {
        let before = scale
        zoom = min(max(zoom * factor, 1), 6)
        let ratio = scale / before
        origin = CGPoint(x: point.x - (point.x - origin.x) * ratio, y: point.y - (point.y - origin.y) * ratio)
        place()
        onZoom?(zoom)
    }

    /// Przycisk „Powiększ”: 2,5× przy kursorze albo z powrotem cały obraz.
    func toggleZoom() {
        let spot = CGPoint(x: origin.x + cursor.x * scale, y: origin.y + cursor.y * scale)
        let point = cursorKnown && !direct && bounds.contains(spot) ? spot : CGPoint(x: bounds.midX, y: bounds.midY)
        UIView.animate(withDuration: 0.28, delay: 0, options: [.curveEaseInOut]) {
            self.magnify(self.zoom > 1.05 ? 1 / self.zoom : 2.5, around: point)
        }
    }

    var cursorPoint: CGPoint { CGPoint(x: origin.x + cursor.x * scale, y: origin.y + cursor.y * scale) }

    /// false = obraz mieści się cały, nie ma czego przesuwać.
    func pan(_ dx: CGFloat, _ dy: CGFloat) -> Bool {
        guard zoom > 1.01 || (fillsWidth && content.frame.height > bounds.height) else { return false }
        origin.x += dx
        origin.y += dy
        place()
        return true
    }

    // MARK: - Dotyk wprost na obrazie

    /// Punkt widoku → 0…1 na monitorze. inside = false: palec obok obrazu.
    func position(of point: CGPoint) -> (x: Double, y: Double, inside: Bool) {
        let x = Double((point.x - origin.x) / (pixels.width * scale)), y = Double((point.y - origin.y) / (pixels.height * scale))
        return (min(max(x, 0), 1), min(max(y, 0), 1), (0...1).contains(x) && (0...1).contains(y))
    }

    func showFinger(at point: CGPoint?) {
        guard let point else {
            UIView.animate(withDuration: 0.25) { self.finger.alpha = 0 }
            return
        }
        finger.center = point
        if finger.alpha < 1 { UIView.animate(withDuration: 0.08) { self.finger.alpha = 1 } }
    }
}
