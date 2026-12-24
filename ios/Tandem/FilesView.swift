import PhotosUI
import SwiftUI

/// Zakładka „Pliki”: wysyłanie na PC, pliki czekające z PC i historia przesyłania.
struct FilesView: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var activity = ActivityStore.shared
    @State private var photoItems: [PhotosPickerItem] = []
    @State private var showFiles = false
    @State private var limit = 30

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 10) {
                    PageTitle(text: "Pliki")
                    sendButtons

                    if let transfer = store.transfer {
                        TransferProgressView(transfer: transfer)
                    }

                    waitingSection
                    historySection

                    SectionTitle(text: "Szybciej").padding(.top, 8)
                    RowCard {
                        NavigationLink { ShareGuideView() } label: {
                            LookRow(icon: "square.and.arrow.up", title: "Menu Udostępnij",
                                    subtitle: "Na PC prosto ze Zdjęć, Safari i Plików") { RowArrow() }
                        }
                        .buttonStyle(.plain)
                    }
                    CardNote(text: "Z PC na iPhone'a: kliknij plik prawym przyciskiem → **Wyślij do** → **iPhone (Tandem)**.")
                }
                .padding(.horizontal, 16)
                .padding(.top, 14)
                .padding(.bottom, 24)
            }
            .statusBarShade()
            .tabBarSpace()
            .background(Theme.window.ignoresSafeArea())
            .toolbar(.hidden, for: .navigationBar)
            .refreshable { await store.connect() }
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

    private var sendButtons: some View {
        HStack(spacing: 10) {
            PhotosPicker(selection: $photoItems, matching: .any(of: [.images, .videos])) {
                SendTile(icon: "photo", title: "Zdjęcia", primary: true)
            }
            .buttonStyle(PressStyle())
            Button { showFiles = true } label: {
                SendTile(icon: "folder", title: "Pliki", primary: false)
            }
            .buttonStyle(PressStyle())
        }
        .disabled(store.transfer != nil)
    }

    @ViewBuilder
    private var waitingSection: some View {
        let waiting = activity.transfers.filter(\.waiting)
        let inboxOnly = store.inbox.filter { entry in !activity.transfers.contains { $0.outboxId == entry.id } }
        if !waiting.isEmpty || !inboxOnly.isEmpty {
            SectionTitle(text: "Czeka na odbiór").padding(.top, 8)
            RowCard {
                ForEach(inboxOnly) { entry in
                    if entry.id != inboxOnly.first?.id { RowDivider() }
                    InboxRow(entry: entry)
                }
                ForEach(waiting) { item in
                    if !inboxOnly.isEmpty || item.id != waiting.first?.id { RowDivider() }
                    TransferRow(item: item)
                }
            }
        }
    }

    @ViewBuilder
    private var historySection: some View {
        let history = activity.transfers.filter { !$0.waiting }
        SectionTitle(text: "Historia").padding(.top, 8)
        if history.isEmpty {
            RowCard {
                Text("Tu pojawią się pliki wysłane w obie strony.")
                    .font(.subheadline)
                    .foregroundStyle(Theme.inkMuted)
                    .padding(16)
            }
        } else {
            RowCard {
                LazyVStack(spacing: 0) {
                    ForEach(history.prefix(limit)) { item in
                        if item.id != history.first?.id { RowDivider() }
                        TransferRow(item: item)
                    }
                }
            }
            if history.count > limit {
                Button("Pokaż więcej") { limit += 30 }
                    .buttonStyle(WideStyle())
            }
        }
    }
}

private struct SendTile: View {
    let icon: String
    let title: String
    let primary: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            Image(systemName: icon).font(.system(size: 24, weight: .medium))
            Spacer(minLength: 0)
            Text(title).font(.headline)
            Text("Wyślij na komputer")
                .font(.footnote)
                .opacity(primary ? 0.8 : 0.7)
        }
        .foregroundStyle(primary ? Theme.onAccent : Theme.ink)
        .padding(16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .frame(height: 124)
        .background(primary ? Theme.accent : Theme.surface, in: RoundedRectangle(cornerRadius: 24, style: .continuous))
        .contentShape(Rectangle())
    }
}
