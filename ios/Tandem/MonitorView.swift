import SwiftUI

// Komputer na górze Aktywności: odbicie okna na PC, w którym po lewej stoi iPhone.

/// Monitor na podstawce z kręgami; `screen` rysuje zawartość ekranu (16:9).
struct MonitorView<Screen: View>: View {
    var width: CGFloat = 272
    @ViewBuilder var screen: Screen

    var body: some View {
        VStack(spacing: 0) {
            screen
                .frame(width: width - 14, height: ((width - 14) * 9 / 16).rounded())
                .background(Color(hex: 0x0B0B0C))
                .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                .padding(7)
                .background(Color(hex: 0x0B0B0C), in: RoundedRectangle(cornerRadius: 15, style: .continuous))
                .padding(2)
                .background(Theme.rim, in: RoundedRectangle(cornerRadius: 17, style: .continuous))
                .zIndex(1)
            MonitorStand()
        }
        .frame(maxWidth: .infinity)
    }
}

private struct MonitorStand: View {
    var body: some View {
        Canvas { context, size in
            let mid = size.width / 2
            for (rx, ry, opacity) in [(104.0, 9.0, 1.0), (142.0, 15.0, 0.7), (182.0, 22.0, 0.4), (222.0, 30.0, 0.2)] {
                let rect = CGRect(x: mid - rx, y: 34 - ry, width: rx * 2, height: ry * 2)
                context.stroke(Path(ellipseIn: rect), with: .color(Theme.ring.opacity(opacity)), lineWidth: 1.3)
            }
            var neck = Path()
            neck.addLines([CGPoint(x: mid - 21, y: 0), CGPoint(x: mid + 21, y: 0),
                           CGPoint(x: mid + 25, y: 30), CGPoint(x: mid - 25, y: 30)])
            neck.closeSubpath()
            context.fill(neck, with: .color(Theme.rimDark))
            context.fill(Path(CGRect(x: mid - 21, y: 0, width: 42, height: 6)), with: .color(.black.opacity(0.35)))
            let base = CGRect(x: mid - 49, y: 28, width: 98, height: 8)
            context.fill(Path(roundedRect: base, cornerRadius: 4), with: .color(Theme.rimDark))
            context.fill(Path(roundedRect: CGRect(x: base.minX, y: base.minY, width: base.width, height: 5), cornerRadius: 2.5),
                         with: .color(Theme.rim))
        }
        .frame(height: 66)
        .accessibilityHidden(true)
    }
}

/// Pulpit komputera (rysunek w układzie 640 × 360): góry, okno i pasek zadań z prawdziwą godziną.
struct PCDesktop: View {
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        let dark = scheme == .dark
        TimelineView(.everyMinute) { timeline in
            let time = TimeText.short(timeline.date)
            Canvas { context, size in
                context.scaleBy(x: size.width / 640, y: size.height / 360)
                Self.wallpaper(context, dark: dark)
                Self.window(context)
                Self.taskbar(context, time: time)
            }
        }
        .accessibilityHidden(true)
    }

    private static func wallpaper(_ context: GraphicsContext, dark: Bool) {
        let sky = Gradient(colors: dark ? [Color(hex: 0x16273D), Color(hex: 0x2C4A6B)] : [Color(hex: 0xB4D0E6), Color(hex: 0xF4E6DA)])
        context.fill(Path(CGRect(x: 0, y: 0, width: 640, height: 360)),
                     with: .linearGradient(sky, startPoint: .zero, endPoint: CGPoint(x: 0, y: 360)))
        context.fill(Path(ellipseIn: CGRect(x: 464, y: 45, width: 70, height: 70)), with: .color(Color(hex: dark ? 0xE8F0F8 : 0xFFFDF2)))
        context.fill(polygon([(0, 358), (122, 127), (216, 264), (348, 42), (485, 278), (560, 174), (640, 301), (640, 360), (0, 360)]),
                     with: .color(Color(hex: dark ? 0x2E4A68 : 0xA9BFD6)))
        context.fill(polygon([(122, 127), (89, 188), (118, 198), (136, 179), (165, 193)]),
                     with: .color(Color(hex: dark ? 0xC9DCEE : 0xF3F8FC)))
    }

    private static func window(_ context: GraphicsContext) {
        context.fill(Path(roundedRect: CGRect(x: 112, y: 44, width: 380, height: 236), cornerRadius: 9), with: .color(.white))
        context.fill(Path(roundedRect: CGRect(x: 112, y: 44, width: 380, height: 28), cornerRadius: 9), with: .color(Color(hex: 0xECECEA)))
        bar(context, 124, 52, 96, 20, 0xFFFFFF, radius: 5)
        bar(context, 134, 60, 52, 4, 0x8A8A85)
        bar(context, 136, 94, 132, 13, 0x171717, radius: 4)
        for (index, width) in [130.0, 109.0, 140.0, 93.0].enumerated() {
            let y = 126 + Double(index) * 24
            let done = index < 2
            bar(context, 136, y, 13, 13, done ? 0x15803D : 0xD6D6D3, radius: 3.5)
            bar(context, 160, y + 4, width, 5, done ? 0xB4B4B0 : 0x4D4D4A)
        }
        bar(context, 350, 92, 124, 96, 0xF2D38B, radius: 4)
        context.fill(Path(ellipseIn: CGRect(x: 424, y: 106, width: 25, height: 25)), with: .color(Color(hex: 0xFFF3D6)))
        context.fill(polygon([(350, 158), (388, 140), (420, 158), (474, 142), (474, 188), (350, 188)]), with: .color(Color(hex: 0xB8743C)))
        context.fill(polygon([(350, 174), (396, 164), (430, 176), (474, 164), (474, 188), (350, 188)]), with: .color(Color(hex: 0x6A3E24)))
        bar(context, 350, 200, 104, 5, 0xB4B4B0)
        bar(context, 350, 213, 78, 5, 0xD6D6D3)
        bar(context, 136, 236, 300, 5, 0xD6D6D3)
        bar(context, 136, 250, 246, 5, 0xD6D6D3)
    }

    private static func taskbar(_ context: GraphicsContext, time: String) {
        context.fill(Path(CGRect(x: 0, y: 328, width: 640, height: 32)), with: .color(Color(hex: 0x101418).opacity(0.88)))
        let icons: [UInt32] = [0x4FB2FA, 0xF2F2F0, 0xF7C948, 0x3CCB63, 0xF2659B]
        for (index, color) in icons.enumerated() {
            bar(context, 254 + Double(index) * 27, 336, 16, 16, color, radius: 4)
        }
        context.draw(Text(time).font(.system(size: 13, weight: .medium)).foregroundColor(.white),
                     at: CGPoint(x: 628, y: 344), anchor: .trailing)
    }

    private static func bar(_ context: GraphicsContext, _ x: Double, _ y: Double, _ width: Double, _ height: Double,
                            _ color: UInt32, radius: CGFloat = 2.5) {
        context.fill(Path(roundedRect: CGRect(x: x, y: y, width: width, height: height), cornerRadius: radius),
                     with: .color(Color(hex: color)))
    }

    private static func polygon(_ points: [(Double, Double)]) -> Path {
        var path = Path()
        path.addLines(points.map { CGPoint(x: $0.0, y: $0.1) })
        path.closeSubpath()
        return path
    }
}

/// Ciemny ekran monitora z komunikatem (brak połączenia).
struct PCSleeping: View {
    let text: String

    var body: some View {
        VStack(spacing: 8) {
            Image(systemName: "moon").font(.system(size: 24))
            Text(text).font(.footnote)
        }
        .foregroundStyle(Color(hex: 0xA6A6A3))
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

// MARK: - Stan połączenia

/// Znak Bluetooth (SF Symbols go nie mają).
struct BluetoothShape: Shape {
    func path(in rect: CGRect) -> Path {
        func point(_ x: CGFloat, _ y: CGFloat) -> CGPoint {
            CGPoint(x: rect.minX + x / 24 * rect.width, y: rect.minY + y / 24 * rect.height)
        }
        var path = Path()
        path.addLines([point(7, 7.5), point(17, 16.5), point(12, 21), point(12, 3), point(17, 7.5), point(7, 16.5)])
        return path
    }
}

/// „Połączono” i trzy ikonki: Wi-Fi, Bluetooth, kabel (kolorowa = działa; Bluetooth na niebiesko).
struct ConnectionLine: View {
    let status: PairingStore.Status
    @ObservedObject private var cable = CableMonitor.shared
    @ObservedObject private var beacon = BluetoothBeacon.shared

    private var connected: Bool {
        if case .connected = status { return true }
        return false
    }

    private var bluetooth: Bool { beacon.shown == .connected }

    var body: some View {
        HStack(spacing: 11) {
            Text(word).font(.subheadline).foregroundStyle(Theme.ink)
            Image(systemName: "wifi")
                .foregroundStyle(color(connected && !cable.overCable))
            BluetoothShape()
                .stroke(bluetooth ? Theme.bluetooth : Theme.connectionOff, style: StrokeStyle(lineWidth: 1.7, lineCap: .round, lineJoin: .round))
                .frame(width: 18, height: 18)
            Image(systemName: "cable.connector")
                .foregroundStyle(color(connected && cable.overCable))
        }
        .font(.system(size: 15, weight: .medium))
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(spoken)
    }

    private func color(_ on: Bool) -> Color { on ? Theme.success : Theme.connectionOff }

    private var word: String {
        switch status {
        case .connected: return "Połączono"
        case .connecting: return "Łączę…"
        case .failed, .idle: return "Niepołączony"
        }
    }

    private var spoken: String {
        var parts = [word]
        if connected { parts.append(cable.overCable ? "przez kabel" : "przez Wi-Fi") }
        if bluetooth { parts.append("Bluetooth połączony") }
        return parts.joined(separator: ", ")
    }
}
