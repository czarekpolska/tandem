import SwiftUI

// „Filmiki” do instrukcji Skrótów: makieta iPhone'a przechodzi krok po kroku przez ekrany aplikacji
// Ustawienia / Skróty / Zdjęcia, a kółko (jak dotyk na nagraniu ekranu) stuka we właściwe miejsca.
// Wszystko rysowane w SwiftUI – bez plików wideo, działa w jasnym i ciemnym motywie.

struct MockRow {
    enum Accessory { case chevron, none, check, toggle(Bool), value(String) }
    var icon: String? = nil
    var tint: Color = .gray
    var text: String
    var accessory: Accessory = .chevron
    /// Nagłówek sekcji nad wierszem (zaczyna nową grupę).
    var header: String? = nil
    var bold = false
    /// Niebieski tekst przycisku (np. „Dodaj czynność”).
    var action = false
}

enum MockTap { case row(Int), topRight, share, none }

enum MockApp {
    case settings, shortcuts, photos

    var name: String {
        switch self {
        case .settings: return "Ustawienia"
        case .shortcuts: return "Skróty"
        case .photos: return "Zdjęcia"
        }
    }
}

struct MockScreen {
    var app: MockApp
    var title: String
    var back: String? = nil
    /// Przycisk w prawym górnym rogu: „+”, „Gotowe”…
    var topRight: String? = nil
    var search: String? = nil
    var rows: [MockRow] = []
    /// Siatka zdjęć zamiast listy (Zdjęcia).
    var grid = false
    var tap: MockTap
    var caption: String
    /// Jak wyglądają wiersze po stuknięciu (zaznaczenie, przełącznik, wybrana zmienna).
    var after: [MockRow]? = nil
}

/// Odtwarzacz: ekran po ekranie, „palec” jedzie do celu, stuka, ekran przesuwa się na następny. W pętli.
struct ShortcutWalkthrough: View {
    let steps: [MockScreen]

    @State private var index = 0
    @State private var finger = CGPoint(x: 150, y: 330)
    @State private var fingerVisible = false
    @State private var pressed = false
    @State private var applied = false

    private let width: CGFloat = 190
    private let height: CGFloat = 372
    private let rowHeight: CGFloat = 26

    var body: some View {
        VStack(spacing: 12) {
            ZStack(alignment: .topLeading) {
                screen(steps[index])
                    .id(index)
                    .transition(.asymmetric(insertion: .move(edge: .trailing), removal: .move(edge: .leading)))
                touch
            }
            .frame(width: width, height: height)
            .clipShape(RoundedRectangle(cornerRadius: 28, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 28, style: .continuous)
                    .strokeBorder(Color.primary.opacity(0.22), lineWidth: 4)
            )
            .shadow(color: .black.opacity(0.12), radius: 10, y: 4)

            caption
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 8)
        .task { await loop() }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("Animacja krok po kroku: " + steps.map(\.caption).joined(separator: ", "))
    }

    // MARK: Pętla

    private func loop() async {
        while !Task.isCancelled {
            for i in steps.indices {
                if Task.isCancelled { return }
                withAnimation(.easeInOut(duration: 0.38)) {
                    index = i
                    applied = false
                    pressed = false
                }
                await pause(0.75)
                guard let target = tapPoint(steps[i]) else {
                    await pause(1.8)
                    continue
                }
                if !fingerVisible {
                    finger = CGPoint(x: min(width - 24, target.x + 40), y: height - 40)
                    withAnimation(.easeOut(duration: 0.25)) { fingerVisible = true }
                    await pause(0.25)
                }
                withAnimation(.easeInOut(duration: 0.65)) { finger = target }
                await pause(0.75)
                withAnimation(.easeOut(duration: 0.12)) { pressed = true }
                await pause(0.2)
                withAnimation(.easeOut(duration: 0.25)) {
                    pressed = false
                    applied = true
                }
                await pause(steps[i].after != nil ? 1.1 : 0.6)
            }
            withAnimation(.easeOut(duration: 0.3)) { fingerVisible = false }
            await pause(1.6)
        }
    }

    private func pause(_ seconds: Double) async {
        try? await Task.sleep(nanoseconds: UInt64(seconds * 1_000_000_000))
    }

    // MARK: Układ (te same liczby rysują ekran i prowadzą palec)

    private var contentTop: CGFloat { 50 }

    private func rowTops(_ s: MockScreen) -> [(row: CGFloat, header: CGFloat?)] {
        var y = contentTop + (s.search != nil ? 28 : 0)
        var out: [(row: CGFloat, header: CGFloat?)] = []
        for (i, r) in s.rows.enumerated() {
            var header: CGFloat? = nil
            if r.header != nil {
                if i > 0 { y += 8 }
                header = y
                y += 16
            }
            out.append((row: y, header: header))
            y += rowHeight
        }
        return out
    }

    private func tapPoint(_ s: MockScreen) -> CGPoint? {
        switch s.tap {
        case .row(let i):
            guard i < s.rows.count else { return nil }
            return CGPoint(x: width * 0.58, y: rowTops(s)[i].row + rowHeight / 2)
        case .topRight:
            return CGPoint(x: width - 24, y: 30)
        case .share:
            return CGPoint(x: 26, y: height - 26)
        case .none:
            return nil
        }
    }

    // MARK: Rysowanie

    private func screen(_ s: MockScreen) -> some View {
        let rows = applied ? (s.after ?? s.rows) : s.rows
        let tops = rowTops(s)
        return ZStack(alignment: .topLeading) {
            (s.grid ? Color(.systemBackground) : Color(.systemGroupedBackground))

            // Pasek stanu i wyspa
            Text("9:41")
                .font(.system(size: 8, weight: .semibold))
                .offset(x: 20, y: 9)
            Capsule()
                .fill(Color.black)
                .frame(width: 52, height: 15)
                .offset(x: (width - 52) / 2, y: 6)

            // Nawigacja
            Text(s.title)
                .font(.system(size: 10.5, weight: .semibold))
                .lineLimit(1)
                .frame(width: width)
                .offset(y: 25)
            if let back = s.back {
                HStack(spacing: 1) {
                    Image(systemName: "chevron.left").font(.system(size: 9, weight: .semibold))
                    Text(back).font(.system(size: 9)).lineLimit(1)
                }
                .foregroundStyle(Color.blue)
                .offset(x: 6, y: 25)
            }
            if let top = s.topRight {
                Group {
                    if top == "+" {
                        Image(systemName: "plus").font(.system(size: 13, weight: .semibold))
                    } else {
                        Text(top).font(.system(size: 9.5, weight: .semibold))
                    }
                }
                .foregroundStyle(Color.blue)
                .opacity(pressed && isTopRight(s.tap) ? 0.35 : 1)
                .frame(width: 44, height: 20, alignment: .trailing)
                .offset(x: width - 54, y: 21)
            }

            // Wyszukiwanie
            if let search = s.search {
                HStack(spacing: 4) {
                    Image(systemName: "magnifyingglass").font(.system(size: 8))
                    Text(search).font(.system(size: 9))
                    Spacer()
                }
                .foregroundStyle(.secondary)
                .padding(.horizontal, 7)
                .frame(width: width - 20, height: 20)
                .background(Color(.tertiarySystemFill), in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                .offset(x: 10, y: contentTop)
            }

            if s.grid {
                photoGrid(s)
            } else {
                // Tła grup (jak listy w iOS)
                ForEach(Array(groups(s, tops).enumerated()), id: \.offset) { _, group in
                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                        .fill(Color(.secondarySystemGroupedBackground))
                        .frame(width: width - 20, height: group.bottom - group.top)
                        .offset(x: 10, y: group.top)
                }
                ForEach(Array(rows.enumerated()), id: \.offset) { i, row in
                    if let header = row.header, let y = tops[i].header {
                        Text(header.uppercased())
                            .font(.system(size: 6.5))
                            .foregroundStyle(.secondary)
                            .offset(x: 18, y: y + 5)
                    }
                    rowView(row, highlighted: pressed && isRow(s.tap, i))
                        .frame(width: width - 20, height: rowHeight)
                        .offset(x: 10, y: tops[i].row)
                }
            }
        }
        .frame(width: width, height: height, alignment: .topLeading)
    }

    private func groups(_ s: MockScreen, _ tops: [(row: CGFloat, header: CGFloat?)]) -> [(top: CGFloat, bottom: CGFloat)] {
        var out: [(top: CGFloat, bottom: CGFloat)] = []
        for (i, row) in s.rows.enumerated() {
            let y = tops[i].row
            if i == 0 || row.header != nil { out.append((top: y, bottom: y + rowHeight)) } else { out[out.count - 1].bottom = y + rowHeight }
        }
        return out
    }

    private func rowView(_ row: MockRow, highlighted: Bool) -> some View {
        HStack(spacing: 6) {
            if let icon = row.icon {
                RoundedRectangle(cornerRadius: 4, style: .continuous)
                    .fill(row.tint)
                    .frame(width: 15, height: 15)
                    .overlay(Image(systemName: icon).font(.system(size: 8, weight: .semibold)).foregroundStyle(.white))
            }
            Text(row.text)
                .font(.system(size: 9.5, weight: row.bold ? .semibold : .regular))
                .foregroundStyle(row.action ? Color.blue : Color.primary)
                .lineLimit(1)
                .minimumScaleFactor(0.8)
            Spacer(minLength: 2)
            accessory(row.accessory)
        }
        .padding(.horizontal, 8)
        .frame(maxHeight: .infinity)
        .background(highlighted ? Color.gray.opacity(0.28) : Color.clear,
                    in: RoundedRectangle(cornerRadius: 6, style: .continuous))
    }

    @ViewBuilder
    private func accessory(_ accessory: MockRow.Accessory) -> some View {
        switch accessory {
        case .chevron:
            Image(systemName: "chevron.right").font(.system(size: 7, weight: .semibold)).foregroundStyle(.tertiary)
        case .none:
            EmptyView()
        case .check:
            Image(systemName: "checkmark").font(.system(size: 9, weight: .bold)).foregroundStyle(Color.blue)
                .transition(.scale.combined(with: .opacity))
        case .toggle(let on):
            Capsule()
                .fill(on ? Color.green : Color.gray.opacity(0.35))
                .frame(width: 24, height: 14)
                .overlay(alignment: on ? .trailing : .leading) {
                    Circle().fill(.white).padding(1.5).shadow(radius: 0.5)
                }
        case .value(let value):
            HStack(spacing: 3) {
                Text(value).font(.system(size: 8.5)).foregroundStyle(.secondary).lineLimit(1)
                Image(systemName: "chevron.right").font(.system(size: 7, weight: .semibold)).foregroundStyle(.tertiary)
            }
        }
    }

    private func photoGrid(_ s: MockScreen) -> some View {
        let side = (width - 4) / 3
        return ZStack(alignment: .topLeading) {
            ForEach(0..<15, id: \.self) { i in
                Rectangle()
                    .fill(Color(hue: Double((i * 7) % 15) / 15, saturation: 0.35, brightness: 0.85))
                    .frame(width: side, height: side)
                    .overlay {
                        if i == 13 { Rectangle().strokeBorder(Color.blue, lineWidth: 3) }
                    }
                    .offset(x: CGFloat(i % 3) * (side + 2), y: contentTop + CGFloat(i / 3) * (side + 2))
            }
            // Dolny pasek z „Udostępnij”
            Rectangle()
                .fill(.bar)
                .frame(width: width, height: 44)
                .offset(y: height - 44)
            Image(systemName: "square.and.arrow.up")
                .font(.system(size: 13))
                .foregroundStyle(Color.blue)
                .opacity(pressed && isShare(s.tap) ? 0.35 : 1)
                .offset(x: 19, y: height - 35)
        }
    }

    private var touch: some View {
        ZStack {
            Circle()
                .stroke(Color.blue.opacity(0.5), lineWidth: 2)
                .frame(width: 26, height: 26)
                .scaleEffect(applied && !pressed ? 1.9 : 1)
                .opacity(applied && !pressed ? 0 : (pressed ? 0.8 : 0))
            Circle()
                .fill(Color.white.opacity(0.75))
                .overlay(Circle().strokeBorder(Color.black.opacity(0.25), lineWidth: 1))
                .frame(width: 24, height: 24)
                .scaleEffect(pressed ? 0.78 : 1)
                .shadow(color: .black.opacity(0.25), radius: 3, y: 1)
        }
        .position(finger)
        .opacity(fingerVisible ? 1 : 0)
        .allowsHitTesting(false)
    }

    private var caption: some View {
        let step = steps[index]
        return HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text("\(index + 1)/\(steps.count)")
                .font(.caption2.weight(.bold).monospacedDigit())
                .foregroundStyle(Theme.accentText)
                .padding(.horizontal, 6)
                .padding(.vertical, 2)
                .background(Theme.accentSoft, in: Capsule())
            Text(step.app.name + " · " + step.caption)
                .font(.footnote)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .id(index)
        .transition(.opacity)
        .frame(maxWidth: 300)
    }

    private func isRow(_ tap: MockTap, _ i: Int) -> Bool { if case .row(let r) = tap { return r == i } else { return false } }
    private func isTopRight(_ tap: MockTap) -> Bool { if case .topRight = tap { return true } else { return false } }
    private func isShare(_ tap: MockTap) -> Bool { if case .share = tap { return true } else { return false } }
}

// MARK: - Scenariusze

enum Walkthroughs {
    private static let tandemIcon = "laptopcomputer.and.iphone"
    private static let indigo = Color(red: 0.31, green: 0.27, blue: 0.90)

    private static let newShortcut = MockScreen(
        app: .shortcuts, title: "Skróty", topRight: "+",
        rows: [
            MockRow(icon: "square.stack.fill", tint: .blue, text: "Wszystkie skróty", header: "Skróty"),
            MockRow(icon: "square.and.arrow.up.fill", tint: .orange, text: "Arkusz udostępniania"),
            MockRow(icon: "applewatch", tint: .green, text: "Apple Watch"),
        ],
        tap: .topRight, caption: "stuknij +")

    private static let addAction = MockScreen(
        app: .shortcuts, title: "Nowy skrót", back: "Skróty",
        rows: [MockRow(icon: "plus", tint: .blue, text: "Dodaj czynność", accessory: .none, action: true)],
        tap: .row(0), caption: "„Dodaj czynność”")

    private static func searchTandem(pick: Int) -> MockScreen {
        MockScreen(
            app: .shortcuts, title: "Dodaj czynność", search: "Tandem",
            rows: [
                MockRow(icon: tandemIcon, tint: indigo, text: "Tandem", header: "Aplikacje"),
                MockRow(icon: "doc.on.clipboard.fill", tint: indigo, text: "Wyślij na PC", accessory: .none, header: "Czynności"),
                MockRow(icon: "doc.fill", tint: indigo, text: "Wyślij plik na PC", accessory: .none),
            ],
            tap: .row(pick), caption: pick == 1 ? "wyszukaj Tandem → „Wyślij na PC”" : "wyszukaj Tandem → „Wyślij plik na PC”")
    }

    /// Stuknięcie w tył, część 1: skrót „Schowek na PC” w aplikacji Skróty.
    static let backTapShortcut: [MockScreen] = [
        newShortcut,
        addAction,
        searchTandem(pick: 1),
        MockScreen(
            app: .shortcuts, title: "Nowy skrót", back: "Skróty",
            rows: [MockRow(icon: "doc.on.clipboard.fill", tint: indigo, text: "Wyślij  [Tekst]  na PC", accessory: .none, header: "Czynności")],
            tap: .row(0), caption: "stuknij „Tekst” i wybierz zmienną Schowek",
            after: [MockRow(icon: "doc.on.clipboard.fill", tint: indigo, text: "Wyślij  [Schowek]  na PC", accessory: .none, header: "Czynności")]),
        MockScreen(
            app: .shortcuts, title: "Schowek na PC", back: "Skróty", topRight: "Gotowe",
            rows: [
                MockRow(text: "Schowek na PC", accessory: .none, header: "Nazwa", bold: true),
                MockRow(icon: "doc.on.clipboard.fill", tint: indigo, text: "Wyślij  [Schowek]  na PC", accessory: .none, header: "Czynności"),
            ],
            tap: .topRight, caption: "nazwij „Schowek na PC” → Gotowe"),
    ]

    /// Stuknięcie w tył, część 2: Ustawienia → Dostępność → Dotyk → Stuknięcie w tył.
    static let backTapSettings: [MockScreen] = {
        let doubleTapRows = [
            MockRow(text: "Brak", accessory: .check, header: "System"),
            MockRow(text: "Zrzut ekranu", accessory: .none),
            MockRow(text: "Latarka", accessory: .none),
            MockRow(icon: "doc.on.clipboard.fill", tint: indigo, text: "Schowek na PC", accessory: .none, header: "Skróty"),
        ]
        var doubleTapAfter = doubleTapRows
        doubleTapAfter[0].accessory = .none
        doubleTapAfter[3].accessory = .check
        return [
            MockScreen(
                app: .settings, title: "Ustawienia",
                rows: [
                    MockRow(icon: "gear", tint: .gray, text: "Ogólne"),
                    MockRow(icon: "sun.max.fill", tint: .blue, text: "Ekran i jasność"),
                    MockRow(icon: "accessibility", tint: .blue, text: "Dostępność"),
                    MockRow(icon: "photo.fill", tint: .cyan, text: "Tapeta"),
                    MockRow(icon: "hand.raised.fill", tint: .blue, text: "Prywatność", header: " "),
                ],
                tap: .row(2), caption: "„Dostępność”"),
            MockScreen(
                app: .settings, title: "Dostępność", back: "Ustawienia",
                rows: [
                    MockRow(icon: "speaker.wave.2.fill", tint: .gray, text: "VoiceOver", header: "Wzrok"),
                    MockRow(icon: "plus.magnifyingglass", tint: .gray, text: "Zoom"),
                    MockRow(icon: "textformat.size", tint: .blue, text: "Ekran i wielkość tekstu"),
                    MockRow(icon: "hand.point.up.left.fill", tint: .blue, text: "Dotyk", header: "Fizyczne i motoryczne"),
                    MockRow(icon: "faceid", tint: .green, text: "Face ID i uwaga"),
                ],
                tap: .row(3), caption: "„Dotyk”"),
            MockScreen(
                app: .settings, title: "Dotyk", back: "Dostępność",
                rows: [
                    MockRow(text: "AssistiveTouch", accessory: .value("Wył.")),
                    MockRow(text: "Haptyczny dotyk", accessory: .chevron),
                    MockRow(text: "Stuknij, aby obudzić", accessory: .toggle(true)),
                    MockRow(text: "Wstrząśnij, aby cofnąć", accessory: .toggle(true)),
                    MockRow(text: "Stuknięcie w tył", accessory: .value("Wył."), header: " "),
                ],
                tap: .row(4), caption: "na dole „Stuknięcie w tył”"),
            MockScreen(
                app: .settings, title: "Stuknięcie w tył", back: "Dotyk",
                rows: [
                    MockRow(text: "Stuknij dwukrotnie", accessory: .value("Brak")),
                    MockRow(text: "Stuknij trzykrotnie", accessory: .value("Brak")),
                ],
                tap: .row(0), caption: "„Stuknij dwukrotnie”"),
            MockScreen(
                app: .settings, title: "Stuknij dwukrotnie", back: "Wstecz",
                rows: doubleTapRows, tap: .row(3), caption: "zaznacz skrót „Schowek na PC”", after: doubleTapAfter),
            MockScreen(
                app: .settings, title: "Stuknięcie w tył", back: "Dotyk",
                rows: [
                    MockRow(text: "Stuknij dwukrotnie", accessory: .value("Schowek na PC")),
                    MockRow(text: "Stuknij trzykrotnie", accessory: .value("Brak")),
                ],
                tap: .none, caption: "gotowe – dwa stuknięcia w tył = schowek na PC"),
        ]
    }()

    /// Udostępnij, część 1: skrót „Tandem – na PC” w aplikacji Skróty.
    static let shareShortcut: [MockScreen] = [
        newShortcut,
        addAction,
        searchTandem(pick: 2),
        MockScreen(
            app: .shortcuts, title: "Nowy skrót", back: "Skróty",
            rows: [MockRow(icon: "doc.fill", tint: indigo, text: "Wyślij  [Pliki]  na PC", accessory: .none, header: "Czynności")],
            tap: .row(0), caption: "„Pliki” → Dane wejściowe skrótu",
            after: [MockRow(icon: "doc.fill", tint: indigo, text: "Wyślij  [Dane wejściowe]  na PC", accessory: .none, header: "Czynności")]),
        MockScreen(
            app: .shortcuts, title: "Szczegóły (ⓘ)", back: "Nowy skrót",
            rows: [
                MockRow(text: "Pokaż w arkuszu udostępniania", accessory: .toggle(false)),
                MockRow(text: "Pokaż na Apple Watch", accessory: .toggle(false)),
            ],
            tap: .row(0), caption: "ⓘ → włącz „Pokaż w arkuszu udostępniania”",
            after: [
                MockRow(text: "Pokaż w arkuszu udostępniania", accessory: .toggle(true)),
                MockRow(text: "Pokaż na Apple Watch", accessory: .toggle(false)),
            ]),
        MockScreen(
            app: .shortcuts, title: "Tandem – na PC", back: "Skróty", topRight: "Gotowe",
            rows: [
                MockRow(text: "Tandem – na PC", accessory: .none, header: "Nazwa", bold: true),
                MockRow(icon: "doc.fill", tint: indigo, text: "Wyślij  [Dane wejściowe]  na PC", accessory: .none, header: "Czynności"),
            ],
            tap: .topRight, caption: "nazwij „Tandem – na PC” → Gotowe"),
    ]

    /// Udostępnij, część 2: używanie ze Zdjęć.
    static let shareUse: [MockScreen] = [
        MockScreen(app: .photos, title: "Zdjęcie", back: "Wszystkie", grid: true, tap: .share, caption: "zaznacz zdjęcie → Udostępnij"),
        MockScreen(
            app: .photos, title: "Udostępnij",
            rows: [
                MockRow(icon: "dot.radiowaves.left.and.right", tint: .blue, text: "AirDrop", accessory: .none),
                MockRow(icon: "message.fill", tint: .green, text: "Wiadomości", accessory: .none),
                MockRow(icon: "doc.on.doc", tint: .gray, text: "Kopiuj", accessory: .none, header: " "),
                MockRow(icon: tandemIcon, tint: indigo, text: "Tandem – na PC", accessory: .none),
            ],
            tap: .row(3), caption: "przewiń i wybierz „Tandem – na PC”"),
        MockScreen(app: .photos, title: "Zdjęcie", back: "Wszystkie", grid: true, tap: .none,
                   caption: "gotowe – zdjęcie jest w folderze Tandem na PC"),
    ]
}
