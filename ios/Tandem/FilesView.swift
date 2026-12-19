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
                LazyVStack(alignment: .leading, spacing: 12) {
                    sendCard

                    if let transfer = store.transfer {
                        TransferProgressView(transfer: transfer)
                    }

                    let waiting = activity.transfers.filter(\.waiting)
                    let inboxOnly = store.inbox.filter { entry in !activity.transfers.contains { $0.outboxId == entry.id } }
                    if !waiting.isEmpty || !inboxOnly.isEmpty {
                        DayHeader.Custom(text: "Z komputera – czeka na odbiór")
                        ForEach(inboxOnly) { InboxCard(entry: $0) }
                        ForEach(waiting) { TransferCard(item: $0) }
                    }

                    let history = activity.transfers.filter { !$0.waiting }
                    DayHeader.Custom(text: "Historia")
                    if history.isEmpty {
                        Text("Tu pojawią się pliki wysłane w obie strony.")
                            .font(.subheadline)
                            .foregroundStyle(.secondary)
                            .padding(.vertical, 8)
                    } else {
                        ForEach(history.prefix(limit)) { TransferCard(item: $0) }
                        if history.count > limit {
                            Button("Pokaż więcej") { limit += 30 }
                                .frame(maxWidth: .infinity)
                                .padding(.vertical, 6)
                        }
                    }

                    DayHeader.Custom(text: "Skróty")
                    NavigationLink {
                        ShareGuideView()
                    } label: {
                        GuideRow(icon: "square.and.arrow.up.fill",
                                 title: "Wysyłaj z menu Udostępnij",
                                 subtitle: "Zdjęcia i pliki na PC prosto ze Zdjęć, Safari i Plików")
                    }
                    .buttonStyle(.plain)
                }
                .padding(.horizontal)
                .padding(.bottom, 24)
            }
            .tabBarSpace()
            .background(Theme.window.ignoresSafeArea())
            .navigationTitle("Pliki")
            .toolbar {
                ToolbarItem(placement: .navigationBarTrailing) { ConnectionPill() }
            }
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

    private var sendCard: some View {
        Card {
            HStack(spacing: 12) {
                IconTile(systemName: "arrow.up.circle")
                VStack(alignment: .leading, spacing: 2) {
                    Text("Wyślij na PC").font(.headline)
                    Text("Trafią do folderu Tandem na komputerze")
                        .font(.subheadline).foregroundStyle(.secondary)
                }
            }
            HStack(spacing: 10) {
                PhotosPicker(selection: $photoItems, matching: .any(of: [.images, .videos])) {
                    Label("Zdjęcia", systemImage: "photo.on.rectangle")
                        .frame(maxWidth: .infinity)
                }
                Button {
                    showFiles = true
                } label: {
                    Label("Pliki", systemImage: "doc")
                        .frame(maxWidth: .infinity)
                }
            }
            .buttonStyle(.bordered)
            .buttonBorderShape(.capsule)
            .controlSize(.large)
            .disabled(store.transfer != nil)

            Text("Z PC na iPhone'a: kliknij plik prawym przyciskiem → **Wyślij do** → **iPhone (Tandem)**. Zdjęcia do aplikacji Zdjęcia wyślesz z okna **Galeria** na PC.")
                .font(.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(.top, 4)
    }
}
