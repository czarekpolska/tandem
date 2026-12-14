import PhotosUI
import SwiftUI

/// Zakładka „Aktywność”: wszystko, co działo się między iPhonem a PC, od najnowszego.
struct ActivityView: View {
    @Binding var tab: AppTab
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var activity = ActivityStore.shared
    @State private var showPhotos = false
    @State private var photoItems: [PhotosPickerItem] = []
    @State private var showFiles = false

    var body: some View {
        NavigationStack {
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 12) {
                    actions

                    if let transfer = store.transfer {
                        TransferProgressView(transfer: transfer)
                    }

                    if !waitingOnlyInInbox.isEmpty {
                        DayHeader.Custom(text: "Czeka na odbiór")
                        ForEach(waitingOnlyInInbox) { entry in
                            InboxCard(entry: entry)
                        }
                    }

                    if timeline.isEmpty {
                        EmptyActivity()
                    } else {
                        ForEach(days, id: \.self) { day in
                            DayHeader(date: day)
                            ForEach(grouped[day] ?? []) { item in
                                switch item {
                                case .clip(let entry):
                                    ClipCard(entry: entry)
                                case .transfer(let transfer):
                                    TransferCard(item: transfer)
                                }
                            }
                        }
                    }
                }
                .padding(.horizontal)
                .padding(.bottom, 24)
            }
            .background(Theme.window.ignoresSafeArea())
            .navigationTitle("Aktywność")
            .toolbar {
                ToolbarItem(placement: .navigationBarTrailing) { ConnectionPill() }
            }
            .refreshable { await store.connect() }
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
    }

    private var actions: some View {
        HStack(spacing: 10) {
            Menu {
                Button { showPhotos = true } label: { Label("Zdjęcia i filmy", systemImage: "photo.on.rectangle") }
                Button { showFiles = true } label: { Label("Pliki", systemImage: "doc") }
                Button { tab = .clipboard } label: { Label("Schowek", systemImage: "doc.on.clipboard") }
            } label: {
                Label("Wyślij na PC", systemImage: "arrow.up.circle.fill")
                    .font(.subheadline.weight(.semibold))
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 12)
                    .foregroundStyle(.white)
                    .background(Theme.accent, in: RoundedRectangle(cornerRadius: Theme.radius, style: .continuous))
            }
            .disabled(store.transfer != nil)

            Button {
                tab = .camera
            } label: {
                Label("Kamera", systemImage: "video.fill")
                    .font(.subheadline.weight(.semibold))
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 12)
                    .foregroundStyle(Theme.accentText)
                    .background(Theme.accentSoft, in: RoundedRectangle(cornerRadius: Theme.radius, style: .continuous))
            }
            .buttonStyle(.plain)
        }
        .padding(.top, 4)
    }

    // MARK: - Oś czasu

    private var timeline: [TimelineItem] {
        let clips = activity.clips.map(TimelineItem.clip)
        let transfers = activity.transfers.map(TimelineItem.transfer)
        return (clips + transfers).sorted { $0.date > $1.date }.prefix(80).map { $0 }
    }

    private var grouped: [Date: [TimelineItem]] {
        Dictionary(grouping: timeline) { Calendar.current.startOfDay(for: $0.date) }
    }

    private var days: [Date] { grouped.keys.sorted(by: >) }

    /// Pliki z PC, których nie ma w historii (np. starsza wersja na PC) – pokazujemy osobno.
    private var waitingOnlyInInbox: [OutboxEntry] {
        let known = Set(activity.transfers.compactMap(\.outboxId))
        return store.inbox.filter { !known.contains($0.id) }
    }
}

enum TimelineItem: Identifiable {
    case clip(ClipEntry)
    case transfer(TransferItem)

    var id: String {
        switch self {
        case .clip(let c): return "c" + c.id
        case .transfer(let t): return "t" + t.id
        }
    }

    var date: Date {
        switch self {
        case .clip(let c): return c.at
        case .transfer(let t): return t.at
        }
    }
}

extension DayHeader {
    /// Nagłówek z własnym tekstem.
    struct Custom: View {
        let text: String

        var body: some View {
            Text(text.uppercased())
                .font(.caption.weight(.semibold))
                .foregroundStyle(Theme.inkMuted)
                .tracking(0.6)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.top, 8)
        }
    }
}

private struct EmptyActivity: View {
    var body: some View {
        VStack(spacing: 12) {
            IconTile(systemName: "bolt.horizontal.circle", size: 56)
            Text("Jeszcze nic się nie działo").font(.headline)
            Text("Skopiuj coś na komputerze albo iPhonie, wyślij zdjęcie – wszystko pojawi się tutaj.")
                .font(.subheadline)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 40)
        .padding(.horizontal)
    }
}

// MARK: - Karty

/// Wpis schowka: tekst albo obraz, skąd i kiedy, Kopiuj / Przypnij / więcej.
struct ClipCard: View {
    let entry: ClipEntry
    @ObservedObject private var activity = ActivityStore.shared

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Image(systemName: entry.source == "phone" ? "iphone" : "laptopcomputer")
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(Theme.accentText)
                Text(entry.source == "phone" ? "Schowek z iPhone'a" : "Schowek z komputera")
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(Theme.inkMuted)
                if entry.pinned {
                    Image(systemName: "pin.fill").font(.caption2).foregroundStyle(Theme.accentText)
                }
                Spacer()
                Text(TimeText.short(entry.at)).font(.caption).foregroundStyle(Theme.inkMuted)
            }

            if entry.isImage {
                ClipImage(entry: entry)
            } else {
                Text(entry.text)
                    .font(.subheadline)
                    .lineLimit(4)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }

            HStack(spacing: 8) {
                Button {
                    Task { await activity.copyToPhone(entry) }
                } label: {
                    Label("Kopiuj", systemImage: "doc.on.doc")
                }
                .buttonStyle(.borderedProminent)

                Button {
                    Task { await activity.togglePin(entry) }
                } label: {
                    Label(entry.pinned ? "Odepnij" : "Przypnij", systemImage: entry.pinned ? "pin.slash" : "pin")
                }
                .buttonStyle(.bordered)

                Spacer()
                ClipMenu(entry: entry)
            }
            .controlSize(.small)
            .buttonBorderShape(.capsule)
        }
        .padding(14)
        .background(Theme.surface, in: RoundedRectangle(cornerRadius: Theme.radius, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: Theme.radius, style: .continuous).strokeBorder(Theme.line, lineWidth: 1))
        .contentShape(Rectangle())
        .contextMenu { ClipMenu.Items(entry: entry) }
    }
}

/// „…” przy wpisie schowka.
struct ClipMenu: View {
    let entry: ClipEntry

    var body: some View {
        Menu {
            Items(entry: entry)
        } label: {
            Image(systemName: "ellipsis")
                .font(.body.weight(.semibold))
                .frame(width: 32, height: 28)
                .contentShape(Rectangle())
        }
    }

    struct Items: View {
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
}

/// Plik w historii: miniatura, nazwa, kierunek, rozmiar; z PC i jeszcze nieodebrany – Pobierz / Odrzuć.
struct TransferCard: View {
    let item: TransferItem
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var activity = ActivityStore.shared

    private var entry: OutboxEntry? {
        guard item.waiting, let id = item.outboxId else { return nil }
        return store.inbox.first { $0.id == id } ?? OutboxEntry(id: id, name: item.name, size: item.size)
    }

    var body: some View {
        HStack(spacing: 12) {
            FileThumb(item: item)
            VStack(alignment: .leading, spacing: 3) {
                Text(item.name)
                    .font(.subheadline.weight(.medium))
                    .lineLimit(1)
                    .truncationMode(.middle)
                Text(detail)
                    .font(.caption)
                    .foregroundStyle(entry != nil ? Theme.warning : Theme.inkMuted)
                    .lineLimit(1)
            }
            Spacer(minLength: 8)
            if let entry {
                if store.downloadingID == entry.id {
                    ProgressView()
                } else {
                    Button("Pobierz") {
                        Task {
                            await store.download(entry)
                            await activity.refresh()
                        }
                    }
                    .buttonStyle(.borderedProminent)
                    .buttonBorderShape(.capsule)
                    .controlSize(.small)
                    .disabled(store.downloadingID != nil)

                    Button {
                        Task {
                            await store.dismiss(entry)
                            await activity.refresh()
                        }
                    } label: {
                        Image(systemName: "xmark")
                            .font(.caption.weight(.bold))
                            .foregroundStyle(.secondary)
                            .frame(width: 28, height: 28)
                            .background(Color(.tertiarySystemFill), in: Circle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel("Odrzuć")
                }
            }
        }
        .padding(12)
        .background(Theme.surface, in: RoundedRectangle(cornerRadius: Theme.radius, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: Theme.radius, style: .continuous).strokeBorder(Theme.line, lineWidth: 1))
    }

    private var detail: String {
        let size = ByteCountFormatter.string(fromByteCount: item.size, countStyle: .file)
        let direction = item.direction == "in" ? "Na PC" : "Z PC"
        var status = ""
        if entry != nil { status = " · czeka na odbiór" }
        else if item.direction == "out" && item.dismissed { status = " · odrzucony" }
        else if item.direction == "out" && item.delivered { status = " · odebrany" }
        else if !item.exists { status = " · usunięty z PC" }
        return "\(direction) · \(size) · \(TimeText.short(item.at))\(status)"
    }
}

/// Plik z PC, którego nie ma w historii (starsza wersja Tandem na PC).
struct InboxCard: View {
    let entry: OutboxEntry
    @EnvironmentObject private var store: PairingStore

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: icon)
                .font(.title3)
                .foregroundStyle(Theme.accentText)
                .frame(width: 44, height: 44)
                .background(Theme.accentSoft, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            VStack(alignment: .leading, spacing: 2) {
                Text(entry.name).font(.subheadline.weight(.medium)).lineLimit(1).truncationMode(.middle)
                Text(ByteCountFormatter.string(fromByteCount: entry.size, countStyle: .file))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Spacer(minLength: 8)
            if store.downloadingID == entry.id {
                ProgressView()
            } else {
                Button("Pobierz") { Task { await store.download(entry) } }
                    .buttonStyle(.borderedProminent)
                    .buttonBorderShape(.capsule)
                    .controlSize(.small)
                    .disabled(store.downloadingID != nil)
                Button {
                    Task { await store.dismiss(entry) }
                } label: {
                    Image(systemName: "xmark")
                        .font(.caption.weight(.bold))
                        .foregroundStyle(.secondary)
                        .frame(width: 28, height: 28)
                        .background(Color(.tertiarySystemFill), in: Circle())
                }
                .buttonStyle(.plain)
            }
        }
        .padding(12)
        .background(Theme.surface, in: RoundedRectangle(cornerRadius: Theme.radius, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: Theme.radius, style: .continuous).strokeBorder(Theme.line, lineWidth: 1))
    }

    private var icon: String {
        switch MediaKind(fileName: entry.name) {
        case .photo?: return "photo"
        case .video?: return "film"
        case nil: return "doc"
        }
    }
}

/// Miniatura pliku z PC (zdjęcia i filmy), inaczej ikona.
struct FileThumb: View {
    let item: TransferItem
    @ObservedObject private var activity = ActivityStore.shared

    var body: some View {
        ZStack {
            RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Theme.accentSoft)
            if let image = activity.thumb(for: item) {
                Image(uiImage: image)
                    .resizable()
                    .scaledToFill()
                    .frame(width: 44, height: 44)
                    .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
            } else {
                Image(systemName: icon)
                    .font(.title3)
                    .foregroundStyle(Theme.accentText)
            }
            Image(systemName: item.direction == "in" ? "arrow.up.circle.fill" : "arrow.down.circle.fill")
                .font(.system(size: 14, weight: .bold))
                .foregroundStyle(.white, Theme.accent)
                .offset(x: 18, y: 18)
        }
        .frame(width: 44, height: 44)
        .task { await activity.loadThumb(item) }
    }

    private var icon: String {
        switch MediaKind(fileName: item.name) {
        case .photo?: return "photo"
        case .video?: return "film"
        case nil: return "doc"
        }
    }
}
