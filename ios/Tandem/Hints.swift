import SwiftUI
import UIKit

// Podpisy przycisków z samą ikoną: przytrzymanie pokazuje nazwę i co przycisk robi. Puszczenie niczego nie uruchamia.

struct ButtonHint: Equatable {
    let title: String
    let detail: String
}

@MainActor
final class HintCenter: ObservableObject {
    static let shared = HintCenter()

    struct Shown: Equatable {
        /// Który przycisk – dymek jedzie za nim, gdy strona się przewija.
        let owner: UUID
        let hint: ButtonHint
        /// Przycisk, w układzie całego ekranu.
        var anchor: CGRect
        /// Kamera obraca napisy razem z telefonem (0, 90 albo -90).
        let angle: Double
    }

    @Published private(set) var shown: Shown?
    private var hiding: Task<Void, Never>?

    func show(_ hint: ButtonHint, owner: UUID, at anchor: CGRect, angle: Double = 0) {
        hiding?.cancel()
        UIImpactFeedbackGenerator(style: .light).impactOccurred()
        withAnimation(.spring(response: 0.32, dampingFraction: 0.75)) {
            shown = Shown(owner: owner, hint: hint, anchor: anchor, angle: angle)
        }
    }

    /// Przycisk się przesunął (przewijanie). Schowany pod górną krawędzią zabiera dymek ze sobą.
    func move(_ owner: UUID, to anchor: CGRect) {
        guard var current = shown, current.owner == owner, current.anchor != anchor else { return }
        if anchor.maxY < 50 {
            hide(owner)
            return
        }
        current.anchor = anchor
        shown = current
    }

    func hide(_ owner: UUID) {
        guard shown?.owner == owner else { return }
        hiding?.cancel()
        withAnimation(.easeOut(duration: 0.15)) { shown = nil }
    }

    /// Palec puszczony: podpis zostaje jeszcze chwilę, żeby zdążyć go przeczytać.
    func release() {
        hiding?.cancel()
        hiding = Task {
            try? await Task.sleep(nanoseconds: 1_600_000_000)
            guard !Task.isCancelled else { return }
            withAnimation(.easeOut(duration: 0.2)) { shown = nil }
        }
    }
}

/// Dymek nad przytrzymanym przyciskiem. Leży raz, na całej aplikacji (ContentView).
struct HintOverlay: View {
    @ObservedObject private var center = HintCenter.shared

    var body: some View {
        ZStack {
            if let shown = center.shown {
                HintPlacement(anchor: shown.anchor, sideways: shown.angle != 0) {
                    VStack(alignment: .leading, spacing: 3) {
                        Text(shown.hint.title).font(.subheadline.weight(.semibold))
                        Text(shown.hint.detail)
                            .font(.footnote)
                            .foregroundStyle(.white.opacity(0.78))
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    .foregroundStyle(.white)
                    .padding(.horizontal, 14)
                    .padding(.vertical, 10)
                    // Zawsze ciemny – widać go tak samo na jasnym tle, na ciemnym i nad obrazem z kamery.
                    .background(Color(hex: 0x2C2C2E), in: RoundedRectangle(cornerRadius: 16, style: .continuous))
                    .overlay(RoundedRectangle(cornerRadius: 16, style: .continuous).strokeBorder(.white.opacity(0.14), lineWidth: 1))
                    .shadow(color: .black.opacity(0.3), radius: 14, y: 6)
                    .rotationEffect(.degrees(shown.angle))
                }
                .transition(.scale(scale: 0.9).combined(with: .opacity))
            }
        }
        .ignoresSafeArea()
        .allowsHitTesting(false)
        .accessibilityHidden(true) // to samo mówi VoiceOver przy samym przycisku
    }
}

/// Stawia dymek nad przyciskiem (albo pod nim, gdy wyżej nie ma miejsca), tak żeby nie wyszedł poza ekran.
private struct HintPlacement: Layout {
    let anchor: CGRect
    /// Dymek obrócony o 90°: na ekranie zajmuje tyle w pionie, ile ma szerokości.
    let sideways: Bool

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        proposal.replacingUnspecifiedDimensions()
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        guard let bubble = subviews.first else { return }
        let offer = ProposedViewSize(width: min(250, bounds.width - 32), height: nil)
        let size = bubble.sizeThatFits(offer)
        let width = sideways ? size.height : size.width
        let height = sideways ? size.width : size.height
        let gap: CGFloat = 10

        let half = width / 2 + 12
        let x = min(max(anchor.midX, half), max(bounds.width - half, half))
        var y = anchor.minY - gap - height / 2
        if y - height / 2 < 54 { y = anchor.maxY + gap + height / 2 }
        bubble.place(at: CGPoint(x: bounds.minX + x, y: bounds.minY + y), anchor: .center, proposal: offer)
    }
}

/// Przycisk z podpisem po przytrzymaniu. Wygląd rysuje `label`.
struct HintButton<Label: View>: View {
    let hint: ButtonHint
    var angle: Double = 0
    let action: () -> Void
    @ViewBuilder var label: Label
    /// W tym dotknięciu pokazał się podpis – puszczenie palca nie jest już stuknięciem.
    @State private var held = false

    var body: some View {
        Button {
            if !held { action() }
        } label: {
            label
        }
        .buttonStyle(HoldStyle(hint: hint, angle: angle, held: $held))
        .accessibilityLabel(hint.title)
        .accessibilityHint(hint.detail)
    }
}

/// Styl, a nie gest: `isPressed` nie przeszkadza w przewijaniu strony i kończy się dokładnie z puszczeniem palca.
private struct HoldStyle: ButtonStyle {
    let hint: ButtonHint
    let angle: Double
    @Binding var held: Bool

    func makeBody(configuration: Configuration) -> some View {
        HoldBody(label: configuration.label, pressed: configuration.isPressed, hint: hint, angle: angle, held: $held)
    }

    private final class Place {
        var frame = CGRect.zero
    }

    private struct HoldBody<Content: View>: View {
        let label: Content
        let pressed: Bool
        let hint: ButtonHint
        let angle: Double
        @Binding var held: Bool
        @Environment(\.isEnabled) private var enabled
        /// Klasa, a nie wartość: położenie zmienia się przy każdym ruchu strony i nie ma przez to przerysowywać przycisku.
        @State private var place = Place()
        @State private var holding: Task<Void, Never>?
        @State private var owner = UUID()

        var body: some View {
            label
                .opacity(enabled ? 1 : 0.4)
                .scaleEffect(pressed ? (held ? 1.06 : 0.94) : 1)
                .animation(.spring(response: 0.25, dampingFraction: 0.7), value: pressed)
                .animation(.spring(response: 0.3, dampingFraction: 0.6), value: held)
                .onScreenFrame {
                    place.frame = $0
                    HintCenter.shared.move(owner, to: $0)
                }
                .onDisappear { HintCenter.shared.hide(owner) }
                .onChange(of: pressed) { down in
                    holding?.cancel()
                    if down {
                        held = false
                        holding = Task { @MainActor in
                            try? await Task.sleep(nanoseconds: 350_000_000)
                            guard !Task.isCancelled else { return }
                            held = true
                            HintCenter.shared.show(hint, owner: owner, at: place.frame, angle: angle)
                        }
                    } else if held {
                        HintCenter.shared.release()
                    }
                }
        }
    }
}

extension View {
    /// Położenie widoku w układzie całego ekranu, także po przewinięciu.
    func onScreenFrame(_ action: @escaping (CGRect) -> Void) -> some View {
        background(GeometryReader { proxy in
            Color.clear
                .onAppear { action(proxy.frame(in: .global)) }
                .onChange(of: proxy.frame(in: .global)) { action($0) }
        })
    }
}
