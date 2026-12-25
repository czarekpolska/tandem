import Combine
import PhotosUI
import SwiftUI

/// Zakładka „Aktywność”: u góry komputer (monitor, stan, wysyłanie), niżej wszystko, co działo się między iPhonem a PC.
struct ActivityView: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var activity = ActivityStore.shared
    /// Ostatnia próba połączenia się nie udała. Samo „łączę” (przy każdym otwarciu) nie zmienia wyglądu strony.
    @State private var offline = false
    private static let limit = 12

    var body: some View {
        NavigationStack {
            page.toolbar(.hidden, for: .navigationBar)
        }
    }

    private var page: some View {
        ScrollView {
            // Zwykły stos, bo wpisów jest najwyżej kilkanaście: strona zna swoją wysokość, więc pasek przewijania nie skacze.
            VStack(alignment: .leading, spacing: 10) {
                ComputerHero(offline: offline)
                    .padding(.horizontal, -16)

                if offline { OfflineHints(status: store.status) }

                if let transfer = store.transfer {
                    TransferProgressView(transfer: transfer)
                }

                if !waitingOnlyInInbox.isEmpty {
                    SectionTitle(text: "Czeka na odbiór").padding(.top, 8)
                    RowCard {
                        ForEach(waitingOnlyInInbox) { entry in
                            if entry.id != waitingOnlyInInbox.first?.id { RowDivider() }
                            InboxRow(entry: entry)
                        }
                    }
                }

                timeline
            }
            .padding(.horizontal, 16)
            .padding(.top, 14)
            .padding(.bottom, 24)
        }
        .statusBarShade()
        .tabBarSpace()
        .background(Theme.window.ignoresSafeArea())
        .refreshable { await store.connect() }
        .onAppear { update(store.status) }
        .onChange(of: store.status) { update($0) }
    }

    private func update(_ status: PairingStore.Status) {
        switch status {
        case .failed: withAnimation(.easeInOut(duration: 0.25)) { offline = true }
        case .connected: withAnimation(.easeInOut(duration: 0.25)) { offline = false }
        case .idle, .connecting: break
        }
    }

    // MARK: - Oś czasu

    @ViewBuilder
    private var timeline: some View {
        let items = TimelineItem.build(clips: activity.clips, transfers: activity.transfers)
        if items.isEmpty {
            EmptyActivity()
        } else {
            ForEach(TimelineItem.days(Array(items.prefix(Self.limit)))) { day in
                SectionTitle(text: DayHeader.title(for: day.date)).padding(.top, 8)
                RowCard {
                    ForEach(day.items) { item in
                        if item.id != day.items.first?.id { RowDivider() }
                        TimelineRow(item: item)
                    }
                }
            }
            if items.count > Self.limit {
                NavigationLink("Pokaż więcej") { AllActivityPage() }
                    .buttonStyle(WideStyle())
            }
        }
    }

    /// Pliki z PC, których nie ma w historii (np. starsza wersja na PC) – pokazujemy osobno.
    private var waitingOnlyInInbox: [OutboxEntry] {
        let known = Set(activity.transfers.compactMap(\.outboxId))
        return store.inbox.filter { !known.contains($0.id) }
    }
}

private struct TimelineRow: View {
    let item: TimelineItem

    var body: some View {
        switch item {
        case .clip(let entry): ClipFeedRow(entry: entry)
        case .transfer(let transfer): TransferRow(item: transfer)
        case .photos(let photos): PhotosRow(items: photos)
        }
    }
}

/// „Pokaż więcej”: cała historia na osobnej stronie. Wiersze powstają dopiero, gdy do nich dojedziesz,
/// więc nawet długa lista otwiera się od razu.
private struct AllActivityPage: View {
    /// Tylko odczyt: strona odświeża się przy zmianie historii, a nie przy każdej wczytanej miniaturze (to szarpało przewijaniem).
    private let activity = ActivityStore.shared
    @State private var days: [TimelineItem.Day] = []

    var body: some View {
        // Bez paska przewijania: wysokość niewidocznych jeszcze wierszy jest tylko szacowana, więc skakałby w miejscu.
        ScrollView(showsIndicators: false) {
            LazyVStack(alignment: .leading, spacing: 0) {
                ForEach(days) { day in
                    SectionTitle(text: DayHeader.title(for: day.date))
                        .padding(.top, day.id == days.first?.id ? 4 : 26)
                        .padding(.bottom, 10)
                    ForEach(day.items) { item in
                        let first = item.id == day.items.first?.id, last = item.id == day.items.last?.id
                        VStack(spacing: 0) {
                            if !first { RowDivider() }
                            TimelineRow(item: item)
                        }
                        .background(Theme.surface)
                        .clipShape(CardEdge(top: first, bottom: last))
                    }
                }
            }
            .padding(.horizontal, 16)
            .padding(.top, 8)
            .padding(.bottom, 24)
        }
        .tabBarSpace()
        .background(Theme.window.ignoresSafeArea())
        .navigationTitle("Cała aktywność")
        .navigationBarTitleDisplayMode(.inline)
        .toolbar(.visible, for: .navigationBar)
        .refreshable { await activity.refresh() }
        .onReceive(activity.$clips.combineLatest(activity.$transfers)) { clips, transfers in
            days = TimelineItem.days(TimelineItem.build(clips: clips, transfers: transfers, limit: .max))
        }
    }
}

/// Karta złożona z osobnych wierszy: zaokrąglona tylko u góry pierwszego i na dole ostatniego.
private struct CardEdge: Shape {
    let top: Bool
    let bottom: Bool

    func path(in rect: CGRect) -> Path {
        var corners: UIRectCorner = []
        if top { corners.formUnion([.topLeft, .topRight]) }
        if bottom { corners.formUnion([.bottomLeft, .bottomRight]) }
        return Path(UIBezierPath(roundedRect: rect, byRoundingCorners: corners,
                                 cornerRadii: CGSize(width: Theme.radius, height: Theme.radius)).cgPath)
    }
}

// MARK: - Komputer u góry

private struct ComputerHero: View {
    let offline: Bool
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var activity = ActivityStore.shared
    @State private var showComputer = false
    @State private var photoItems: [PhotosPickerItem] = []
    @State private var showPhotos = false
    @State private var showFiles = false

    var body: some View {
        VStack(spacing: 0) {
            // Stuknięcie w monitor = informacje o komputerze; sam przycisk na nim = Ekran PC.
            MonitorView {
                if offline {
                    PCSleeping(text: store.status == .connecting ? "Szukam komputera…" : "Komputer nie odpowiada")
                } else {
                    PCDesktop().overlay(alignment: .bottomTrailing) {
                        Button { PCScreenPresenter.shared.open = true } label: {
                            Label("Ekran PC", systemImage: "viewfinder")
                                .font(.footnote.weight(.semibold))
                                .foregroundStyle(.white)
                                .padding(.horizontal, 11)
                                .frame(height: 30)
                                .background(Color(hex: 0x171717), in: Capsule())
                                // Pole dotyku większe od samego napisu.
                                .padding(.leading, 12)
                                .padding(.top, 10)
                                .padding(.trailing, 9)
                                .padding(.bottom, 21)
                                .contentShape(Rectangle())
                        }
                        .buttonStyle(PressStyle())
                        .accessibilityLabel("Otwórz ekran komputera")
                    }
                }
            }
            .contentShape(Rectangle())
            .onTapGesture { showComputer = true }
            .accessibilityAction(named: "Informacje o komputerze") { showComputer = true }

            Button { showComputer = true } label: {
                HStack(spacing: 4) {
                    Text(store.pairing?.pcName ?? "Komputer")
                        .font(.title2.weight(.bold))
                        .foregroundStyle(Theme.ink)
                        .lineLimit(1)
                        .minimumScaleFactor(0.7)
                    Image(systemName: "chevron.right")
                        .font(.footnote.weight(.semibold))
                        .foregroundStyle(Theme.inkMuted)
                }
                .padding(.horizontal, 24)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .padding(.top, 2)

            ConnectionLine(status: store.status)
                .padding(.top, 5)

            buttons.padding(.top, 18)
        }
        .padding(.bottom, 6)
        .sheet(isPresented: $showComputer) { ComputerSheet().environmentObject(store) }
        .photosPicker(isPresented: $showPhotos, selection: $photoItems, matching: .any(of: [.images, .videos]))
        .onChange(of: photoItems) { items in
            guard !items.isEmpty else { return }
            photoItems = []
            Task {
                await store.uploadPhotos(items)
                await activity.refresh()
            }
        }
        .fileImporter(isPresented: $showFiles, allowedContentTypes: [.item], allowsMultipleSelection: true) { result in
            if case .success(let urls) = result, !urls.isEmpty {
                Task {
                    await store.uploadFiles(urls, securityScoped: true)
                    await activity.refresh()
                }
            }
        }
    }

    @ViewBuilder
    private var buttons: some View {
        if offline {
            Button {
                Task { await store.connect() }
            } label: {
                Label(store.status == .connecting ? "Łączę…" : "Połącz ponownie", systemImage: "arrow.clockwise")
            }
            .buttonStyle(PillStyle())
            .disabled(store.status == .connecting)
        } else {
            HStack(spacing: 10) {
                HintButton(hint: ButtonHint(title: "Wyślij zdjęcia", detail: "Wybrane zdjęcia i filmy trafią do folderu Tandem na komputerze."),
                           action: { showPhotos = true }) {
                    Label("Wyślij zdjęcia", systemImage: "photo").pillLook()
                }
                .disabled(store.transfer != nil)

                HintButton(hint: ButtonHint(title: "Wyślij plik", detail: "Dowolny plik z aplikacji Pliki, prosto do folderu Tandem na komputerze."),
                           action: { showFiles = true }) {
                    RoundIcon(systemName: "folder")
                }
                .disabled(store.transfer != nil)

                LockPCButton { RoundIcon(systemName: "lock") }
            }
        }
    }
}

/// Co sprawdzić, gdy komputer nie odpowiada.
private struct OfflineHints: View {
    let status: PairingStore.Status

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            if case .failed(let message) = status {
                Text(message)
                    .font(.footnote)
                    .foregroundStyle(Theme.danger)
                    .frame(maxWidth: .infinity)
                    .multilineTextAlignment(.center)
                    .fixedSize(horizontal: false, vertical: true)
            }
            RowCard {
                LookRow(icon: "power", title: "Komputer jest włączony?", subtitle: "Mógł zasnąć. Tandem musi na nim działać.")
                RowDivider()
                LookRow(icon: "wifi", title: "To samo Wi-Fi?", subtitle: "Oba urządzenia muszą być w jednej sieci.")
                RowDivider()
                LookRow(icon: "cable.connector", title: "Bez Wi-Fi?", subtitle: "Podłącz kabel i włącz Hotspot osobisty.")
            }
        }
    }
}

// MARK: - Dane osi czasu

enum TimelineItem: Identifiable {
    case clip(ClipEntry)
    case transfer(TransferItem)
    /// Kilka zdjęć wysłanych razem = jeden wpis.
    case photos([TransferItem])

    var id: String {
        switch self {
        case .clip(let c): return "c" + c.id
        case .transfer(let t): return "t" + t.id
        case .photos(let list): return "p" + (list.last?.id ?? "") // najstarsze: nie zmienia się, gdy dochodzą kolejne
        }
    }

    var date: Date {
        switch self {
        case .clip(let c): return c.at
        case .transfer(let t): return t.at
        case .photos(let list): return list.first?.at ?? .distantPast
        }
    }

    struct Day: Identifiable {
        let date: Date
        var items: [TimelineItem]
        var id: Date { date }
    }

    /// Od najnowszego; zdjęcia i filmy z rzędu (w tę samą stronę, co najwyżej 3 minuty przerwy) sklejone w jeden wpis.
    static func build(clips: [ClipEntry], transfers: [TransferItem], limit: Int = 120) -> [TimelineItem] {
        let sorted = (clips.map(TimelineItem.clip) + transfers.map(TimelineItem.transfer))
            .sorted { $0.date > $1.date }
            .prefix(limit)
        var result: [TimelineItem] = []
        for item in sorted {
            guard case .transfer(let next) = item, groupable(next), let last = result.last else {
                result.append(item)
                continue
            }
            let group: [TransferItem]
            switch last {
            case .transfer(let one) where groupable(one): group = [one]
            case .photos(let many): group = many
            default: group = []
            }
            if let previous = group.last, previous.direction == next.direction,
               previous.at.timeIntervalSince(next.at) < 180,
               Calendar.current.isDate(previous.at, inSameDayAs: next.at) {
                result[result.count - 1] = .photos(group + [next])
            } else {
                result.append(item)
            }
        }
        return result
    }

    private static func groupable(_ item: TransferItem) -> Bool {
        !item.waiting && MediaKind(fileName: item.name) != nil
    }

    static func days(_ items: [TimelineItem]) -> [Day] {
        var days: [Day] = []
        for item in items {
            let start = Calendar.current.startOfDay(for: item.date)
            if days.last?.date == start {
                days[days.count - 1].items.append(item)
            } else {
                days.append(Day(date: start, items: [item]))
            }
        }
        return days
    }
}

private struct EmptyActivity: View {
    var body: some View {
        VStack(spacing: 10) {
            Text("Jeszcze nic się nie działo").font(.headline)
            Text("Skopiuj coś na komputerze albo iPhonie, wyślij zdjęcie – wszystko pojawi się tutaj.")
                .font(.subheadline)
                .foregroundStyle(Theme.inkMuted)
                .multilineTextAlignment(.center)
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 32)
        .padding(.horizontal)
    }
}

// MARK: - Wiersze

/// Wpis schowka w Aktywności: treść, skąd i kiedy, „Kopiuj”. Reszta (przypnij, usuń, na PC) po przytrzymaniu.
struct ClipFeedRow: View {
    let entry: ClipEntry
    @ObservedObject private var activity = ActivityStore.shared

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            LookRow(icon: entry.pinned ? "pin" : (entry.isImage ? "photo" : "doc.on.clipboard"),
                    title: entry.isImage ? "Obraz" : entry.text.trimmingCharacters(in: .whitespacesAndNewlines),
                    subtitle: (entry.source == "phone" ? "Z iPhone'a, " : "Z komputera, ") + TimeText.short(entry.at),
                    lines: 2) {
                Button("Kopiuj") { Task { await activity.copyToPhone(entry) } }
                    .buttonStyle(SmallPillStyle())
            }
            if entry.isImage {
                ClipImage(entry: entry)
                    .padding(.leading, 62)
                    .padding(.trailing, 14)
                    .padding(.bottom, 14)
            }
        }
        .background(Theme.surface)
        .contextMenu { ClipMenuItems(entry: entry) }
        .onDrag { ClipDrag.provider(for: entry) }
    }
}

/// Menu wpisu schowka (przytrzymanie).
struct ClipMenuItems: View {
    let entry: ClipEntry
    @ObservedObject private var activity = ActivityStore.shared

    var body: some View {
        Button {
            Task { await activity.copyToPhone(entry) }
        } label: {
            Label("Kopiuj na iPhonie", systemImage: "doc.on.doc")
        }
        Button {
            Task { await activity.applyOnPC(entry) }
        } label: {
            Label("Wklej do schowka PC", systemImage: "desktopcomputer")
        }
        if !entry.isImage {
            ShareLink(item: entry.text) {
                Label("Udostępnij", systemImage: "square.and.arrow.up")
            }
        }
        Button {
            Task { await activity.togglePin(entry) }
        } label: {
            Label(entry.pinned ? "Odepnij" : "Przypnij", systemImage: entry.pinned ? "pin.slash" : "pin")
        }
        Button(role: .destructive) {
            Task { await activity.delete(entry) }
        } label: {
            Label("Usuń z historii", systemImage: "trash")
        }
    }
}

/// Kilka zdjęć wysłanych razem: liczba, kierunek i miniatury (każdą można przeciągnąć do innej aplikacji).
struct PhotosRow: View {
    let items: [TransferItem]
    private static let shown = 5

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            LookRow(icon: "photo", title: title, subtitle: subtitle)
            HStack(spacing: 6) {
                ForEach(items.prefix(Self.shown)) { item in
                    FileThumb(item: item, size: 46)
                        .onDrag { FileDrag.provider(for: item) }
                }
                if items.count > Self.shown {
                    Text("+\(items.count - Self.shown)")
                        .font(.footnote.weight(.semibold))
                        .foregroundStyle(Theme.inkMuted)
                        .padding(.leading, 2)
                }
            }
            .padding(.leading, 62)
            .padding(.trailing, 14)
            .padding(.bottom, 14)
        }
    }

    private var toPC: Bool { items.first?.direction == "in" }

    private var title: String {
        let videos = items.filter { MediaKind(fileName: $0.name) == .video }.count
        let photos = items.count - videos
        var parts: [String] = []
        if photos > 0 { parts.append("\(photos) " + Self.plural(photos, "zdjęcie", "zdjęcia", "zdjęć")) }
        if videos > 0 { parts.append("\(videos) " + Self.plural(videos, "film", "filmy", "filmów")) }
        return parts.joined(separator: " i ") + (toPC ? " na komputerze" : " z komputera")
    }

    private var subtitle: String {
        (toPC ? "Wysłane o " : "Odebrane o ") + TimeText.short(items.first?.at ?? Date())
    }

    static func plural(_ count: Int, _ one: String, _ few: String, _ many: String) -> String {
        if count == 1 { return one }
        let last = count % 10, lastTwo = count % 100
        return (2...4).contains(last) && !(12...14).contains(lastTwo) ? few : many
    }
}

/// Plik w historii: miniatura, nazwa, kierunek, rozmiar; z PC i jeszcze nieodebrany – Pobierz / Odrzuć.
struct TransferRow: View {
    let item: TransferItem
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var activity = ActivityStore.shared

    private var entry: OutboxEntry? {
        guard item.waiting, let id = item.outboxId else { return nil }
        return store.inbox.first { $0.id == id } ?? OutboxEntry(id: id, name: item.name, size: item.size)
    }

    var body: some View {
        HStack(spacing: 14) {
            FileThumb(item: item, size: 34)
            FileTitle(name: item.name, detail: detail)
            if let entry {
                DownloadButtons(entry: entry) { await activity.refresh() }
            }
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 11)
        .frame(minHeight: 56)
        .background(Theme.surface)
        .contentShape(Rectangle())
        // Przytrzymaj i przesuń: cały plik (oryginał z PC) do innej aplikacji.
        .onDrag { FileDrag.provider(for: item) }
    }

    private var detail: String {
        let size = ByteCountFormatter.string(fromByteCount: item.size, countStyle: .file)
        let direction = item.direction == "in" ? "Na komputer" : "Z komputera"
        if entry != nil { return "\(direction), \(size)" }
        var status = ""
        if item.direction == "out" && item.dismissed { status = ", odrzucony" }
        else if !item.exists { status = ", usunięty z PC" }
        return "\(direction), \(TimeText.short(item.at)), \(size)\(status)"
    }
}

/// Plik z PC, którego nie ma w historii (starsza wersja Tandem na PC).
struct InboxRow: View {
    let entry: OutboxEntry

    var body: some View {
        HStack(spacing: 14) {
            IconTile(systemName: FileThumb.icon(entry.name), size: 34)
            FileTitle(name: entry.name, detail: ByteCountFormatter.string(fromByteCount: entry.size, countStyle: .file))
            DownloadButtons(entry: entry) {}
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 11)
        .frame(minHeight: 56)
    }
}

private struct FileTitle: View {
    let name: String
    let detail: String

    var body: some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(name)
                .font(.callout)
                .foregroundStyle(Theme.ink)
                .lineLimit(1)
                .truncationMode(.middle)
            Text(detail)
                .font(.footnote)
                .foregroundStyle(Theme.inkMuted)
                .lineLimit(1)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

private struct DownloadButtons: View {
    let entry: OutboxEntry
    let after: () async -> Void
    @EnvironmentObject private var store: PairingStore

    var body: some View {
        if store.downloadingID == entry.id {
            ProgressView()
        } else {
            HStack(spacing: 4) {
                Button("Pobierz") {
                    Task {
                        await store.download(entry)
                        await after()
                    }
                }
                .buttonStyle(SmallPillStyle(primary: true))
                .disabled(store.downloadingID != nil)

                Button {
                    Task {
                        await store.dismiss(entry)
                        await after()
                    }
                } label: {
                    Image(systemName: "xmark")
                        .font(.footnote.weight(.semibold))
                        .foregroundStyle(Theme.inkMuted)
                        .frame(width: 34, height: 44)
                        .contentShape(Rectangle())
                }
                .buttonStyle(PressStyle())
                .accessibilityLabel("Odrzuć")
            }
            .padding(.trailing, -8)
        }
    }
}

/// Miniatura pliku z PC (zdjęcia i filmy), inaczej ikona.
struct FileThumb: View {
    let item: TransferItem
    var size: CGFloat = 44
    @ObservedObject private var activity = ActivityStore.shared

    var body: some View {
        ZStack {
            if let image = activity.thumb(for: item) {
                Image(uiImage: image)
                    .resizable()
                    .scaledToFill()
                    .frame(width: size, height: size)
                    .clipShape(RoundedRectangle(cornerRadius: size * 0.22, style: .continuous))
                if MediaKind(fileName: item.name) == .video {
                    Image(systemName: "play.fill")
                        .font(.system(size: size * 0.3))
                        .foregroundStyle(.white)
                        .shadow(color: .black.opacity(0.5), radius: 3)
                }
            } else {
                IconTile(systemName: Self.icon(item.name), size: size)
            }
        }
        .frame(width: size, height: size)
        .task { await activity.loadThumb(item) }
    }

    static func icon(_ name: String) -> String {
        switch MediaKind(fileName: name) {
        case .photo?: return "photo"
        case .video?: return "film"
        case nil: return "doc"
        }
    }
}
