import PhotosUI
import SwiftUI
import UniformTypeIdentifiers

struct ContentView: View {
    @EnvironmentObject private var store: PairingStore
    @Environment(\.scenePhase) private var scenePhase
    @State private var showScanner = false

    var body: some View {
        NavigationStack {
            Group {
                if let pairing = store.pairing {
                    HomeView(pairing: pairing)
                } else {
                    NotPairedView(showScanner: $showScanner)
                }
            }
        }
        .overlay(alignment: .top) {
            if let banner = store.banner {
                BannerView(banner: banner)
                    .padding(.horizontal)
                    .padding(.top, 4)
                    .transition(.move(edge: .top).combined(with: .opacity))
            }
        }
        .animation(.spring(response: 0.4, dampingFraction: 0.85), value: store.banner)
        .sheet(isPresented: $showScanner) {
            ScannerSheet { code in
                showScanner = false
                if let url = URL(string: code) {
                    store.pair(with: url)
                }
            }
        }
        // Za każdym razem, gdy wracasz do aplikacji: połączenie + świeży schowek z PC.
        .onChange(of: scenePhase) { phase in
            if phase == .active {
                Task { await store.connect() }
                LinkClient.shared.start(store.pairing)
            } else if phase == .background {
                LinkClient.shared.stop()
            }
        }
        .onChange(of: store.pairing) { pairing in
            LinkClient.shared.start(pairing)
        }
        .onAppear { LinkClient.shared.start(store.pairing) }
    }
}

// MARK: - Galeria i kontakty na PC

/// Zgody, których potrzebuje okno Tandem na PC (Galeria, Kontakty).
private struct PhoneAccessCard: View {
    @ObservedObject private var link = LinkClient.shared
    @Environment(\.scenePhase) private var scenePhase
    @State private var photos = LinkPermissions.photosGranted
    @State private var contacts = LinkPermissions.contactsGranted

    var body: some View {
        Card {
            HStack(spacing: 12) {
                IconTile(systemName: "photo.on.rectangle.angled")
                VStack(alignment: .leading, spacing: 2) {
                    Text("Galeria i kontakty na PC").font(.headline)
                    HStack(spacing: 6) {
                        Circle().fill(link.connected ? Theme.success : Theme.inkMuted.opacity(0.6)).frame(width: 8, height: 8)
                        Text(link.connected ? "Komputer może przeglądać" : "Czeka na połączenie")
                            .font(.subheadline).foregroundStyle(.secondary)
                    }
                }
                Spacer(minLength: 0)
            }
            Divider()
            row(icon: "photo", title: "Zdjęcia i filmy", granted: photos, asked: LinkPermissions.photosAsked) {
                await LinkPermissions.requestPhotos()
            }
            row(icon: "person.crop.circle", title: "Kontakty", granted: contacts, asked: LinkPermissions.contactsAsked) {
                await LinkPermissions.requestContacts()
            }
            Text("Otwórz Tandem na komputerze → **Galeria** albo **Kontakty**. Działa, gdy ta aplikacja jest otwarta.")
                .font(.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .onChange(of: scenePhase) { phase in
            if phase == .active { refresh() }
        }
    }

    private func refresh() {
        photos = LinkPermissions.photosGranted
        contacts = LinkPermissions.contactsGranted
    }

    @ViewBuilder
    private func row(icon: String, title: String, granted: Bool, asked: Bool, request: @escaping () async -> Void) -> some View {
        HStack(spacing: 12) {
            Image(systemName: icon)
                .font(.body)
                .foregroundStyle(Theme.inkMuted)
                .frame(width: 24)
            Text(title).font(.subheadline.weight(.medium))
            Spacer()
            if granted {
                Label("Dostęp", systemImage: "checkmark")
                    .font(.footnote.weight(.semibold))
                    .foregroundStyle(Theme.success)
            } else {
                Button(asked ? "Ustawienia" : "Zezwól") {
                    if asked {
                        LinkPermissions.openSettings()
                    } else {
                        Task {
                            await request()
                            refresh()
                        }
                    }
                }
                .buttonStyle(.bordered)
                .buttonBorderShape(.capsule)
                .controlSize(.small)
            }
        }
    }
}

// MARK: - Ekran główny

private struct HomeView: View {
    @EnvironmentObject private var store: PairingStore
    let pairing: Pairing
    @State private var showUnpairConfirm = false
    @State private var showCamera = false
    @ObservedObject private var link = LinkClient.shared

    var body: some View {
        ScrollView {
            VStack(spacing: 16) {
                ComputerCard(pairing: pairing)
                ClipboardCard()
                FilesCard()
                PhoneAccessCard()
                Button {
                    showCamera = true
                } label: {
                    GuideRow(icon: "video.fill",
                             title: "Kamera dla PC",
                             subtitle: "iPhone jako kamerka w Zoomie, Teams i Discordzie")
                }
                .buttonStyle(.plain)
                NavigationLink {
                    BackTapGuideView()
                } label: {
                    GuideRow(icon: "hand.tap.fill",
                             title: "Wysyłaj stuknięciem",
                             subtitle: "Stuknij 2× w tył iPhone'a, a schowek poleci na PC")
                }
                .buttonStyle(.plain)
                NavigationLink {
                    ShareGuideView()
                } label: {
                    GuideRow(icon: "square.and.arrow.up.fill",
                             title: "Wysyłaj z menu Udostępnij",
                             subtitle: "Zdjęcia i pliki na PC prosto ze Zdjęć, Safari i Plików")
                }
                .buttonStyle(.plain)
            }
            .padding()
        }
        .background(Theme.window.ignoresSafeArea())
        .navigationTitle("Tandem")
        .toolbar {
            ToolbarItem(placement: .navigationBarTrailing) {
                Menu {
                    Button(role: .destructive) {
                        showUnpairConfirm = true
                    } label: {
                        Label("Rozłącz komputer", systemImage: "xmark.circle")
                    }
                } label: {
                    Image(systemName: "ellipsis.circle")
                }
            }
        }
        .confirmationDialog("Rozłączyć \(pairing.pcName)?",
                            isPresented: $showUnpairConfirm,
                            titleVisibility: .visible) {
            Button("Rozłącz", role: .destructive) { store.unpair() }
        } message: {
            Text("Aby połączyć ponownie, zeskanujesz kod QR z komputera.")
        }
        .navigationDestination(isPresented: $showCamera) {
            CameraView(pairing: pairing)
        }
        // PC potrzebuje obrazu (Zoom/Teams albo podgląd w oknie Tandem) – sam otwieramy Kamerę.
        .onChange(of: link.cameraRequests) { _ in
            showCamera = true
        }
        .refreshable { await store.connect() }
        .task { await store.connect() }
    }
}

/// Karta: powierzchnia z cienką ramką (jak karty w aplikacji na PC).
private struct Card<Content: View>: View {
    @ViewBuilder var content: Content

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            content
        }
        .padding(16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Theme.surface, in: RoundedRectangle(cornerRadius: Theme.radius, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: Theme.radius, style: .continuous).strokeBorder(Theme.line, lineWidth: 1))
    }
}

/// Ikona na miękkim tle akcentu – jednobarwna, jak na PC (gradient tylko w logo).
private struct IconTile: View {
    let systemName: String
    var size: CGFloat = 40

    var body: some View {
        Image(systemName: systemName)
            .font(.system(size: size * 0.42, weight: .semibold))
            .foregroundStyle(Theme.accentText)
            .frame(width: size, height: size)
            .background(Theme.accentSoft, in: RoundedRectangle(cornerRadius: size * 0.22, style: .continuous))
    }
}

/// Logo Tandem: dwa splecione pierścienie na gradiencie.
private struct TandemMark: View {
    var size: CGFloat = 96

    var body: some View {
        ZStack {
            RoundedRectangle(cornerRadius: size * 0.26, style: .continuous)
                .fill(Theme.markGradient)
            HStack(spacing: -size * 0.12) {
                Circle().strokeBorder(Color.white, lineWidth: size * 0.075)
                Circle().strokeBorder(Color.white.opacity(0.85), lineWidth: size * 0.075)
            }
            .frame(width: size * 0.62, height: size * 0.36)
        }
        .frame(width: size, height: size)
    }
}

private struct ComputerCard: View {
    @EnvironmentObject private var store: PairingStore
    let pairing: Pairing

    var body: some View {
        Card {
            HStack(spacing: 14) {
                IconTile(systemName: "desktopcomputer", size: 52)
                VStack(alignment: .leading, spacing: 4) {
                    Text(pairing.pcName)
                        .font(.title3.bold())
                        .lineLimit(1)
                    StatusLine(status: store.status)
                }
                Spacer(minLength: 0)
                Button {
                    Task { await store.connect() }
                } label: {
                    Image(systemName: "arrow.clockwise")
                        .font(.body.weight(.semibold))
                        .frame(width: 36, height: 36)
                        .background(Color(.tertiarySystemFill), in: Circle())
                }
                .disabled(store.status == .connecting)
            }
        }
    }
}

private struct StatusLine: View {
    let status: PairingStore.Status

    var body: some View {
        switch status {
        case .idle:
            dot(.gray, "Nie połączono")
        case .connecting:
            HStack(spacing: 6) {
                ProgressView().controlSize(.mini)
                Text("Łączenie…").font(.subheadline).foregroundStyle(.secondary)
            }
        case .connected:
            dot(Theme.success, "Połączono")
        case .failed(let message):
            Text(message)
                .font(.footnote)
                .foregroundStyle(Theme.danger)
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private func dot(_ color: Color, _ text: String) -> some View {
        HStack(spacing: 6) {
            Circle().fill(color).frame(width: 8, height: 8)
            Text(text).font(.subheadline).foregroundStyle(.secondary)
        }
    }
}

private struct ClipboardCard: View {
    @EnvironmentObject private var store: PairingStore

    var body: some View {
        Card {
            HStack(spacing: 12) {
                IconTile(systemName: "doc.on.clipboard")
                VStack(alignment: .leading, spacing: 2) {
                    Text("Schowek").font(.headline)
                    Text("Kopiuj na jednym, wklejaj na drugim")
                        .font(.subheadline).foregroundStyle(.secondary)
                }
                Spacer(minLength: 0)
                if store.clipboardBusy { ProgressView() }
            }

            Divider()

            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text("iPhone → PC").font(.subheadline.weight(.semibold))
                    Text("Wyślij to, co masz skopiowane")
                        .font(.caption).foregroundStyle(.secondary)
                }
                Spacer()
                // Systemowy przycisk "Wklej" - iOS nie pyta wtedy o zgodę na wklejanie.
                PasteButton(payloadType: String.self) { strings in
                    let text = strings.joined(separator: "\n")
                    Task { await store.sendToPC(text: text) }
                }
                .buttonBorderShape(.capsule)
                .labelStyle(.titleAndIcon)
                .disabled(store.clipboardBusy)
            }

            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text("PC → iPhone").font(.subheadline.weight(.semibold))
                    Text("Pobierz to, co skopiowałeś na PC")
                        .font(.caption).foregroundStyle(.secondary)
                }
                Spacer()
                Button {
                    Task { await store.fetchClipboard(automatic: false) }
                } label: {
                    Label("Pobierz", systemImage: "arrow.down")
                }
                .buttonStyle(.borderedProminent)
                .buttonBorderShape(.capsule)
                .disabled(store.clipboardBusy)
            }

            if let last = store.lastClipboardText {
                Text(last)
                    .font(.footnote)
                    .foregroundStyle(.secondary)
                    .lineLimit(3)
                    .padding(10)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(Theme.control, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            }
        }
    }
}

private struct FilesCard: View {
    @EnvironmentObject private var store: PairingStore
    @State private var photoItems: [PhotosPickerItem] = []
    @State private var showFileImporter = false

    var body: some View {
        Card {
            HStack(spacing: 12) {
                IconTile(systemName: "folder.fill")
                VStack(alignment: .leading, spacing: 2) {
                    Text("Pliki").font(.headline)
                    Text("Zdjęcia i dokumenty w obie strony")
                        .font(.subheadline).foregroundStyle(.secondary)
                }
                Spacer(minLength: 0)
            }

            Divider()

            Text("iPhone → PC").font(.subheadline.weight(.semibold))
            HStack(spacing: 10) {
                PhotosPicker(selection: $photoItems, matching: .any(of: [.images, .videos])) {
                    Label("Zdjęcia", systemImage: "photo.on.rectangle")
                        .frame(maxWidth: .infinity)
                }
                Button {
                    showFileImporter = true
                } label: {
                    Label("Pliki", systemImage: "doc")
                        .frame(maxWidth: .infinity)
                }
            }
            .buttonStyle(.bordered)
            .buttonBorderShape(.capsule)
            .controlSize(.large)
            .disabled(store.transfer != nil)

            if let transfer = store.transfer {
                TransferProgressView(transfer: transfer)
            }

            Divider()

            Text("PC → iPhone").font(.subheadline.weight(.semibold))
            if store.inbox.isEmpty {
                Text("Na komputerze kliknij plik prawym przyciskiem → **Wyślij do** → **iPhone (Tandem)**. Pojawi się tutaj.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            } else {
                ForEach(store.inbox) { entry in
                    InboxRow(entry: entry)
                }
            }
        }
        .onChange(of: photoItems) { items in
            guard !items.isEmpty else { return }
            photoItems = []
            Task { await store.uploadPhotos(items) }
        }
        .fileImporter(isPresented: $showFileImporter,
                      allowedContentTypes: [.item],
                      allowsMultipleSelection: true) { result in
            if case .success(let urls) = result, !urls.isEmpty {
                Task { await store.uploadFiles(urls, securityScoped: true) }
            }
        }
    }
}

private struct TransferProgressView: View {
    let transfer: PairingStore.Transfer

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text(transfer.title).font(.footnote.weight(.semibold))
                Spacer()
                if let progress = transfer.progress {
                    Text("\(Int(progress * 100))%")
                        .font(.footnote.monospacedDigit())
                        .foregroundStyle(.secondary)
                }
            }
            if let progress = transfer.progress {
                ProgressView(value: progress)
            } else {
                ProgressView().frame(maxWidth: .infinity, alignment: .leading)
            }
            if !transfer.subtitle.isEmpty {
                Text(transfer.subtitle)
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }
        }
        .padding(12)
        .background(Theme.control, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
    }
}

private struct InboxRow: View {
    @EnvironmentObject private var store: PairingStore
    let entry: OutboxEntry

    private var icon: String {
        switch MediaKind(fileName: entry.name) {
        case .photo?: return "photo"
        case .video?: return "film"
        case nil: return "doc"
        }
    }

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: icon)
                .font(.title3)
                .foregroundStyle(.tint)
                .frame(width: 32)
            VStack(alignment: .leading, spacing: 2) {
                Text(entry.name)
                    .font(.subheadline.weight(.medium))
                    .lineLimit(1)
                    .truncationMode(.middle)
                Text(ByteCountFormatter.string(fromByteCount: entry.size, countStyle: .file))
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Spacer(minLength: 8)
            if store.downloadingID == entry.id {
                ProgressView()
            } else {
                Button {
                    Task { await store.download(entry) }
                } label: {
                    Text("Pobierz")
                }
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
        .padding(.vertical, 4)
    }
}

private struct GuideRow: View {
    let icon: String
    let title: String
    let subtitle: String

    var body: some View {
        Card {
            HStack(spacing: 12) {
                IconTile(systemName: icon)
                VStack(alignment: .leading, spacing: 2) {
                    Text(title).font(.headline)
                    Text(subtitle)
                        .font(.subheadline).foregroundStyle(.secondary)
                }
                Spacer(minLength: 0)
                Image(systemName: "chevron.right")
                    .font(.footnote.weight(.semibold))
                    .foregroundStyle(.tertiary)
            }
        }
        .contentShape(Rectangle())
    }
}

// MARK: - Instrukcja: stuknięcie w tył

private struct BackTapGuideView: View {
    var body: some View {
        List {
            Section {
                Step(number: 1, text: "Otwórz aplikację **Skróty** i stuknij **+**.")
                Step(number: 2, text: "Stuknij **Dodaj czynność**, wyszukaj **Tandem** i wybierz **Wyślij na PC**.")
                Step(number: 3, text: "Stuknij pole **Tekst**, przesuń pasek nad klawiaturą i wybierz zmienną **Schowek**. Akcja ma wyglądać tak: „Wyślij **Schowek** na PC”.")
                Step(number: 4, text: "Nazwij skrót np. **Schowek na PC** i stuknij **Gotowe**.")
                if let url = URL(string: "shortcuts://") {
                    Link(destination: url) {
                        Label("Otwórz Skróty", systemImage: "square.2.layers.3d")
                    }
                }
            } header: {
                Text("1. Utwórz skrót")
            }

            Section {
                Step(number: 5, text: "Otwórz **Ustawienia → Dostępność → Dotyk → Stuknięcie w tył**.")
                Step(number: 6, text: "Wybierz **Stuknij dwukrotnie** i zaznacz skrót **Schowek na PC**.")
            } header: {
                Text("2. Podepnij pod stuknięcie")
            }

            Section {
                Step(number: 7, text: "Przy pierwszym użyciu Skróty zapytają o dostęp do schowka – wybierz **Zawsze zezwalaj**.")
            } header: {
                Text("3. Pierwsze użycie")
            } footer: {
                Text("Tandem na PC musi być włączony, a oba urządzenia w tej samej sieci Wi-Fi.")
            }
        }
        .navigationTitle("Stuknięcie w tył")
        .navigationBarTitleDisplayMode(.inline)
    }
}

// MARK: - Instrukcja: menu Udostępnij

private struct ShareGuideView: View {
    var body: some View {
        List {
            Section {
                Step(number: 1, text: "Otwórz **Skróty**, stuknij **+**, potem **Dodaj czynność**.")
                Step(number: 2, text: "Wyszukaj **Tandem** i wybierz **Wyślij plik na PC**.")
                Step(number: 3, text: "Stuknij pole **Pliki** i wybierz **Dane wejściowe skrótu**.")
                Step(number: 4, text: "Jeśli na górze pojawi się „Otrzymuj … z arkusza udostępniania”, stuknij typy i zaznacz **Obrazy**, **Multimedia** i **Pliki**.")
                Step(number: 5, text: "Stuknij **ⓘ** na dole i włącz **Pokaż w arkuszu udostępniania**.")
                Step(number: 6, text: "Nazwij skrót np. **Tandem – na PC** i stuknij **Gotowe**.")
                if let url = URL(string: "shortcuts://") {
                    Link(destination: url) {
                        Label("Otwórz Skróty", systemImage: "square.2.layers.3d")
                    }
                }
            } header: {
                Text("1. Utwórz skrót (raz)")
            }

            Section {
                Step(number: 7, text: "W Zdjęciach, Plikach albo Safari stuknij **Udostępnij**.")
                Step(number: 8, text: "Przewiń listę i wybierz **Tandem – na PC**. Plik ląduje w folderze Tandem na komputerze.")
            } header: {
                Text("2. Używaj")
            } footer: {
                Text("iOS daje Skrótom około 30 sekund. Duże filmy lepiej wysyłać przyciskiem „Zdjęcia” w aplikacji – wtedy nie ma limitu.")
            }
        }
        .navigationTitle("Menu Udostępnij")
        .navigationBarTitleDisplayMode(.inline)
    }
}

/// Numerowany krok instrukcji.
private struct Step: View {
    let number: Int
    let text: LocalizedStringKey

    var body: some View {
        HStack(alignment: .top, spacing: 12) {
            Text("\(number)")
                .font(.footnote.bold())
                .foregroundStyle(.white)
                .frame(width: 24, height: 24)
                .background(Theme.accent, in: Circle())
            Text(text)
                .font(.subheadline)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(.vertical, 2)
    }
}

// MARK: - Bez parowania

private struct NotPairedView: View {
    @EnvironmentObject private var store: PairingStore
    @Binding var showScanner: Bool

    var body: some View {
        VStack(spacing: 22) {
            Spacer()
            TandemMark(size: 96)
                .shadow(color: Theme.accent.opacity(0.3), radius: 20, y: 10)
            VStack(spacing: 8) {
                Text("Witaj w Tandem")
                    .font(.largeTitle.bold())
                Text("Uruchom Tandem na komputerze i zeskanuj kod QR, który pokaże się na ekranie.")
                    .multilineTextAlignment(.center)
                    .foregroundStyle(.secondary)
                    .padding(.horizontal)
            }
            Button {
                showScanner = true
            } label: {
                Label("Skanuj kod QR", systemImage: "qrcode.viewfinder")
                    .font(.headline)
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 6)
            }
            .buttonStyle(.borderedProminent)
            .buttonBorderShape(.capsule)
            .controlSize(.large)
            .padding(.horizontal, 32)

            if case .failed(let message) = store.status {
                Text(message).font(.footnote).foregroundStyle(Theme.danger)
            }
            Spacer()
            Spacer()
        }
        .padding()
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(Theme.window.ignoresSafeArea())
    }
}

// MARK: - Pasek z komunikatem

private struct BannerView: View {
    let banner: PairingStore.Banner

    var body: some View {
        HStack(spacing: 10) {
            Image(systemName: banner.icon)
                .font(.body.weight(.semibold))
                .foregroundStyle(banner.isError ? Theme.danger : Theme.accentText)
            Text(banner.text)
                .font(.subheadline.weight(.medium))
                .lineLimit(2)
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 12)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 18, style: .continuous))
        .shadow(color: .black.opacity(0.12), radius: 12, y: 4)
    }
}

// MARK: - Skaner

private struct ScannerSheet: View {
    @Environment(\.dismiss) private var dismiss
    let onCode: (String) -> Void

    var body: some View {
        NavigationStack {
            QRScannerView(onCode: onCode)
                .ignoresSafeArea(edges: .bottom)
                .navigationTitle("Zeskanuj kod z PC")
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    ToolbarItem(placement: .cancellationAction) {
                        Button("Anuluj") { dismiss() }
                    }
                }
        }
    }
}
