import SwiftUI

struct ContentView: View {
    @EnvironmentObject private var store: PairingStore
    @Environment(\.scenePhase) private var scenePhase
    @State private var showScanner = false

    var body: some View {
        Group {
            if let pairing = store.pairing {
                MainTabs(pairing: pairing)
            } else {
                NavigationStack {
                    NotPairedView(showScanner: $showScanner)
                }
            }
        }
        .overlay(alignment: .top) {
            if let banner = store.banner {
                BannerView(banner: banner) { Task { await store.fetchClipboard(automatic: false) } }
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
        // Za każdym razem, gdy wracasz do aplikacji: połączenie, schowek iPhone'a do historii, świeże dane z PC.
        .onChange(of: scenePhase) { phase in
            if phase == .active {
                BackgroundKeeper.shared.leave()
                LinkClient.shared.setBackground(false)
                Task { await store.connect() }
                LinkClient.shared.start(store.pairing)
                CableMonitor.shared.start(store.pairing)
                BluetoothBeacon.shared.refresh(store.pairing)
            } else if phase == .inactive {
                BackgroundKeeper.shared.prepare()
            } else if phase == .background {
                if BackgroundKeeper.shared.enter(store) {
                    LinkClient.shared.setBackground(true)
                    CableMonitor.shared.start(store.pairing, slow: true)
                } else {
                    LinkClient.shared.stop()
                    CableMonitor.shared.stop()
                }
            }
        }
        .onChange(of: store.pairing) { pairing in
            LinkClient.shared.start(pairing)
            CableMonitor.shared.start(pairing, slow: BackgroundKeeper.shared.running)
            BluetoothBeacon.shared.refresh(pairing)
        }
        .onAppear {
            LinkClient.shared.start(store.pairing)
            CableMonitor.shared.start(store.pairing)
            BluetoothBeacon.shared.refresh(store.pairing)
        }
        .task { await store.connect() }
    }
}

// MARK: - Galeria i kontakty na PC

/// Zgody, których potrzebuje okno Tandem na PC (Galeria, Kontakty).
struct PhoneAccessCard: View {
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

// MARK: - Wspólne elementy

/// Karta: powierzchnia z cienką ramką (jak karty w aplikacji na PC).
struct Card<Content: View>: View {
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
struct IconTile: View {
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
struct TandemMark: View {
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

struct StatusLine: View {
    let status: PairingStore.Status
    @ObservedObject private var cable = CableMonitor.shared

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
            dot(Theme.success, cable.overCable ? "Połączono kablem" : "Połączono")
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

struct TransferProgressView: View {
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

struct GuideRow: View {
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

struct BackTapGuideView: View {
    var body: some View {
        List {
            Section {
                ShortcutAnimation(kind: .backTap)
                    .listRowBackground(Color.clear)
            } footer: {
                Text("Dwa stuknięcia w tył iPhone'a – to, co masz skopiowane, ląduje w schowku PC.")
            }
            Section {
                Step(number: 1, text: "Otwórz aplikację **Skróty** i stuknij **+**.")
                Step(number: 2, text: "Stuknij **Dodaj czynność**, wyszukaj **Tandem** i wybierz **Wyślij na PC**.")
                Step(number: 3, text: "Stuknij pole **Tekst**, przesuń pasek nad klawiaturą i wybierz zmienną **Schowek**. Akcja ma wyglądać tak: „Wyślij **Schowek** na PC”.")
                Step(number: 4, text: "Stuknij **✓** na klawiaturze i wróć strzałką – skrót zapisze się jako **Wyślij na PC**.")
                ShortcutVideo(name: "shortcut_clipboard")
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
                Step(number: 6, text: "Wybierz **Dwukrotne stuknięcie**, przewiń do **Skróty** i zaznacz **Wyślij na PC**.")
                ShortcutVideo(name: "back_tap")
            } header: {
                Text("2. Podepnij pod stuknięcie")
            }

            Section {
                Step(number: 7, text: "Przy pierwszym użyciu Skróty zapytają o dostęp do schowka – wybierz **Zawsze zezwalaj**.")
            } header: {
                Text("3. Pierwsze użycie")
            } footer: {
                Text("Tandem na PC musi być włączony, a oba urządzenia w tej samej sieci Wi-Fi. Bez Wi-Fi: podłącz iPhone'a kablem i włącz Hotspot osobisty.")
            }
        }
        .tabBarSpace()
        .navigationTitle("Stuknięcie w tył")
        .navigationBarTitleDisplayMode(.inline)
    }
}

// MARK: - Instrukcja: menu Udostępnij

struct ShareGuideView: View {
    var body: some View {
        List {
            Section {
                ShortcutAnimation(kind: .share)
                    .listRowBackground(Color.clear)
            } footer: {
                Text("Udostępnij → „Wyślij plik na PC” – zdjęcie albo plik ląduje w folderze Tandem na komputerze.")
            }
            Section {
                Step(number: 1, text: "Otwórz **Skróty**, stuknij **+**, potem **Dodaj czynność**.")
                Step(number: 2, text: "Wyszukaj **Tandem** i wybierz **Wyślij plik na PC**.")
                Step(number: 3, text: "Stuknij pole **Pliki** i wybierz **Dane wejściowe skrótu**.")
                Step(number: 4, text: "Stuknij **ⓘ** na dole i włącz **W arkuszu udostępniania**, potem **✓**.")
                Step(number: 5, text: "Wróć strzałką – skrót zapisze się jako **Wyślij plik na PC**.")
                ShortcutVideo(name: "shortcut_share")
                if let url = URL(string: "shortcuts://") {
                    Link(destination: url) {
                        Label("Otwórz Skróty", systemImage: "square.2.layers.3d")
                    }
                }
            } header: {
                Text("1. Utwórz skrót (raz)")
            }

            Section {
                Step(number: 6, text: "W Zdjęciach, Plikach albo Safari stuknij **Udostępnij**.")
                Step(number: 7, text: "Przewiń listę czynności i wybierz **Wyślij plik na PC**. Plik ląduje w folderze Tandem na komputerze.")
                ShortcutImage(name: "share_use", label: "Arkusz Udostępnij – na dole listy czynności „Wyślij plik na PC”")
            } header: {
                Text("2. Używaj")
            } footer: {
                Text("iOS daje Skrótom około 30 sekund. Duże filmy lepiej wysyłać przyciskiem „Zdjęcia” w aplikacji – wtedy nie ma limitu.")
            }
        }
        .tabBarSpace()
        .navigationTitle("Menu Udostępnij")
        .navigationBarTitleDisplayMode(.inline)
    }
}

/// Numerowany krok instrukcji.
struct Step: View {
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
                Text(store.needsRepair ? "Sparuj ponownie" : "Witaj w Tandem")
                    .font(.largeTitle.bold())
                Text(store.needsRepair
                     ? "Tandem szyfruje teraz połączenie z komputerem. Zaktualizuj Tandem na PC (Ustawienia → O programie → Aktualizuj) i zeskanuj nowy kod QR."
                     : "Uruchom Tandem na komputerze i zeskanuj kod QR, który pokaże się na ekranie.")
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
    let copyFromPC: () -> Void

    var body: some View {
        HStack(spacing: 10) {
            Image(systemName: banner.icon)
                .font(.body.weight(.semibold))
                .foregroundStyle(banner.isError ? Theme.danger : Theme.accentText)
            Text(banner.text)
                .font(.subheadline.weight(.medium))
                .lineLimit(2)
            Spacer(minLength: 0)
            if banner.offersPCClipboard {
                Button("Kopiuj", action: copyFromPC)
                    .font(.subheadline.weight(.semibold))
                    .buttonStyle(.borderedProminent)
                    .buttonBorderShape(.capsule)
            }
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
