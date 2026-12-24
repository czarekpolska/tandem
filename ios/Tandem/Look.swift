import SwiftUI
import UIKit

// Wspólne elementy nowego wyglądu (0.11.0): karty, wiersze, przyciski. Kolory w Theme.swift.

// MARK: - Karty i wiersze

/// Biała (ciemna) karta z zaokrąglonymi rogami; wiersze w środku rozdziela `RowDivider`.
struct RowCard<Content: View>: View {
    @ViewBuilder var content: Content

    var body: some View {
        VStack(alignment: .leading, spacing: 0) { content }
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Theme.surface)
            .clipShape(RoundedRectangle(cornerRadius: Theme.radius, style: .continuous))
    }
}

struct RowDivider: View {
    var inset: CGFloat = 62

    var body: some View {
        Theme.line
            .frame(height: 1)
            .padding(.leading, inset)
    }
}

/// Wiersz: ikona, tytuł, podpis i coś po prawej.
struct LookRow<Trailing: View>: View {
    let icon: String
    let title: String
    var subtitle: String?
    var lines = 1
    @ViewBuilder var trailing: Trailing

    var body: some View {
        HStack(spacing: 14) {
            IconTile(systemName: icon, size: 34)
            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.callout)
                    .foregroundStyle(Theme.ink)
                    .lineLimit(lines)
                if let subtitle, !subtitle.isEmpty {
                    Text(subtitle)
                        .font(.footnote)
                        .foregroundStyle(Theme.inkMuted)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            trailing
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 11)
        .frame(minHeight: 56)
        .contentShape(Rectangle())
    }
}

extension LookRow where Trailing == EmptyView {
    init(icon: String, title: String, subtitle: String? = nil, lines: Int = 1) {
        self.init(icon: icon, title: title, subtitle: subtitle, lines: lines) { EmptyView() }
    }
}

/// Strzałka „dalej” z opcjonalną wartością.
struct RowArrow: View {
    var value = ""

    var body: some View {
        HStack(spacing: 6) {
            if !value.isEmpty {
                Text(value).font(.subheadline).foregroundStyle(Theme.inkMuted)
            }
            Image(systemName: "chevron.right")
                .font(.footnote.weight(.semibold))
                .foregroundStyle(Theme.inkMuted.opacity(0.7))
        }
    }
}

struct ToggleRow: View {
    let icon: String
    let title: String
    var subtitle: String?
    @Binding var isOn: Bool

    var body: some View {
        LookRow(icon: icon, title: title, subtitle: subtitle, lines: 2) {
            Toggle(title, isOn: $isOn)
                .labelsHidden()
                .tint(Theme.toggleOn)
        }
    }
}

struct ValueRow: View {
    let title: String
    let value: String

    var body: some View {
        HStack(spacing: 12) {
            Text(title).font(.callout)
            Spacer(minLength: 8)
            Text(value)
                .font(.subheadline)
                .foregroundStyle(Theme.inkMuted)
                .lineLimit(1)
                .minimumScaleFactor(0.8)
        }
        .padding(.horizontal, 16)
        .frame(minHeight: 48)
    }
}

// MARK: - Napisy

/// Nagłówek sekcji na stronie („Dziś”, „Historia”).
struct SectionTitle: View {
    let text: String

    var body: some View {
        Text(text)
            .font(.title3.weight(.bold))
            .foregroundStyle(Theme.ink)
            .padding(.horizontal, 4)
            .frame(maxWidth: .infinity, alignment: .leading)
            .accessibilityAddTraits(.isHeader)
    }
}

/// Mały nagłówek nad kartą w Ustawieniach.
struct CardCaption: View {
    let text: String

    var body: some View {
        Text(text)
            .font(.subheadline.weight(.semibold))
            .foregroundStyle(Theme.inkMuted)
            .padding(.horizontal, 14)
            .accessibilityAddTraits(.isHeader)
    }
}

struct CardNote: View {
    let text: LocalizedStringKey

    var body: some View {
        Text(text)
            .font(.footnote)
            .foregroundStyle(Theme.inkMuted)
            .padding(.horizontal, 14)
            .fixedSize(horizontal: false, vertical: true)
    }
}

/// Duży tytuł zakładki (zamiast paska nawigacji).
struct PageTitle<Trailing: View>: View {
    let text: String
    @ViewBuilder var trailing: Trailing

    var body: some View {
        HStack(spacing: 12) {
            Text(text)
                .font(.largeTitle.weight(.bold))
                .foregroundStyle(Theme.ink)
                .accessibilityAddTraits(.isHeader)
            Spacer(minLength: 8)
            trailing
        }
        .padding(.horizontal, 4)
        .frame(minHeight: 44)
    }
}

extension PageTitle where Trailing == EmptyView {
    init(text: String) { self.init(text: text) { EmptyView() } }
}

// MARK: - Przyciski

/// Czarna (w ciemnym motywie biała) pigułka – główny przycisk ekranu.
struct PillStyle: ButtonStyle {
    var height: CGFloat = 50
    var wide = false
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.callout.weight(.semibold))
            .lineLimit(1)
            .padding(.horizontal, 22)
            .frame(maxWidth: wide ? .infinity : nil)
            .frame(height: height)
            .foregroundStyle(Theme.onAccent)
            .background(Theme.accent, in: Capsule())
            .opacity(enabled ? 1 : 0.4)
            .scaleEffect(configuration.isPressed ? 0.96 : 1)
            .animation(.spring(response: 0.25, dampingFraction: 0.7), value: configuration.isPressed)
    }
}

/// Mały przycisk w wierszu („Pobierz” – ciemny, „Kopiuj” – szary).
struct SmallPillStyle: ButtonStyle {
    var primary = false
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.subheadline.weight(.semibold))
            .lineLimit(1)
            .fixedSize()
            .padding(.horizontal, 16)
            .frame(height: 36)
            .foregroundStyle(primary ? Theme.onAccent : Theme.ink)
            .background(primary ? Theme.accent : Theme.control, in: Capsule())
            .opacity(enabled ? 1 : 0.4)
            .scaleEffect(configuration.isPressed ? 0.94 : 1)
            .animation(.spring(response: 0.25, dampingFraction: 0.7), value: configuration.isPressed)
            // Pole dotyku 44 pt, choć przycisk ma 36.
            .contentShape(Rectangle().inset(by: -4))
    }
}

/// Szeroki przycisk na karcie („Połącz ponownie”, „Rozłącz komputer”).
struct WideStyle: ButtonStyle {
    var color = Theme.ink
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.callout.weight(.semibold))
            .frame(maxWidth: .infinity)
            .frame(height: 52)
            .foregroundStyle(color)
            .background(Theme.surface, in: RoundedRectangle(cornerRadius: Theme.radius, style: .continuous))
            .opacity(enabled ? 1 : 0.5)
            .scaleEffect(configuration.isPressed ? 0.98 : 1)
            .animation(.spring(response: 0.25, dampingFraction: 0.7), value: configuration.isPressed)
    }
}

/// Okrągły przycisk z samą ikoną.
struct RoundIcon: View {
    let systemName: String
    var size: CGFloat = 50

    var body: some View {
        Image(systemName: systemName)
            .font(.system(size: size * 0.38, weight: .medium))
            .foregroundStyle(Theme.ink)
            .frame(width: size, height: size)
            .background(Theme.surface, in: Circle())
            .contentShape(Circle())
    }
}

/// Lekkie wciśnięcie dla przycisków z własnym tłem.
struct PressStyle: ButtonStyle {
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .opacity(enabled ? 1 : 0.4)
            .scaleEffect(configuration.isPressed ? 0.93 : 1)
            .animation(.spring(response: 0.25, dampingFraction: 0.7), value: configuration.isPressed)
    }
}

// MARK: - Pasek stanu

extension View {
    /// Zakładki bez paska nawigacji: przewijana treść nie miesza się z zegarem i baterią u góry.
    func statusBarShade() -> some View {
        safeAreaInset(edge: .top, spacing: 0) {
            Color.clear
                .frame(height: 0)
                .background(Theme.window.opacity(0.94), ignoresSafeAreaEdges: .top)
        }
    }
}

// MARK: - Wklejanie bez pytania

/// Systemowy przycisk „Wklej” (UIPasteControl) w naszych kolorach – iOS nie pyta wtedy o zgodę na schowek.
/// Napis i ikonę rysuje system, więc zmienić da się tylko kolory i kształt.
struct PasteControl: UIViewRepresentable {
    var iconOnly = false
    /// Czarna pigułka (główny przycisk) albo biała, jak okrągłe przyciski obok.
    var primary = true

    func makeUIView(context: Context) -> PasteView {
        PasteView(iconOnly: iconOnly, primary: primary)
    }

    func updateUIView(_ view: PasteView, context: Context) {
        view.isEnabled = context.environment.isEnabled
    }

    final class PasteView: UIView {
        private let control: UIPasteControl

        var isEnabled: Bool {
            get { control.isEnabled }
            set { control.isEnabled = newValue }
        }

        init(iconOnly: Bool, primary: Bool) {
            let configuration = UIPasteControl.Configuration()
            configuration.displayMode = iconOnly ? .iconOnly : .iconAndLabel
            configuration.cornerStyle = .capsule
            configuration.baseBackgroundColor = UIColor(primary ? Theme.accent : Theme.surface)
            configuration.baseForegroundColor = UIColor(primary ? Theme.onAccent : Theme.ink)
            control = UIPasteControl(configuration: configuration)
            super.init(frame: .zero)
            pasteConfiguration = UIPasteConfiguration(acceptableTypeIdentifiers: [
                "public.image", "public.utf8-plain-text", "public.plain-text", "public.text", "public.url",
            ])
            control.target = self
            control.frame = bounds
            control.autoresizingMask = [.flexibleWidth, .flexibleHeight]
            addSubview(control)
        }

        @available(*, unavailable)
        required init?(coder: NSCoder) { fatalError("init(coder:) nieużywane") }

        override func paste(itemProviders: [NSItemProvider]) {
            PhonePaste.send(itemProviders)
        }
    }
}

/// Wklejona rzecz (obraz, tekst albo link) od razu do schowka PC.
enum PhonePaste {
    static func send(_ providers: [NSItemProvider]) {
        guard let provider = providers.first else { return }
        if provider.canLoadObject(ofClass: UIImage.self) {
            _ = provider.loadObject(ofClass: UIImage.self) { object, _ in
                guard let image = object as? UIImage else { return }
                Task { @MainActor in await ActivityStore.shared.sendToPC(image: image) }
            }
        } else if provider.canLoadObject(ofClass: NSString.self) {
            _ = provider.loadObject(ofClass: NSString.self) { object, _ in
                guard let text = object as? String else { return }
                Task { @MainActor in await ActivityStore.shared.sendToPC(text: text) }
            }
        } else if provider.canLoadObject(ofClass: URL.self) {
            _ = provider.loadObject(ofClass: URL.self) { url, _ in
                guard let url else { return }
                Task { @MainActor in await ActivityStore.shared.sendToPC(text: url.absoluteString) }
            }
        }
    }
}
