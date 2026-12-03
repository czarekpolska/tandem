import SwiftUI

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
            if phase == .active { Task { await store.connect() } }
        }
    }
}

// MARK: - Ekran główny

private struct HomeView: View {
    @EnvironmentObject private var store: PairingStore
    let pairing: Pairing
    @State private var showUnpairConfirm = false

    var body: some View {
        ScrollView {
            VStack(spacing: 16) {
                ComputerCard(pairing: pairing)
                ClipboardCard()
                FilesCard()
                NavigationLink {
                    BackTapGuideView()
                } label: {
                    BackTapRow()
                }
                .buttonStyle(.plain)
            }
            .padding()
        }
        .background(Color(.systemGroupedBackground).ignoresSafeArea())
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
        .refreshable { await store.connect() }
        .task { await store.connect() }
    }
}

/// Biała karta z zaokrąglonymi rogami.
private struct Card<Content: View>: View {
    @ViewBuilder var content: Content

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            content
        }
        .padding(18)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color(.secondarySystemGroupedBackground),
                    in: RoundedRectangle(cornerRadius: 22, style: .continuous))
    }
}

/// Ikona w kolorowym, zaokrąglonym kwadracie.
private struct IconTile: View {
    let systemName: String
    let colors: [Color]
    var size: CGFloat = 40

    var body: some View {
        Image(systemName: systemName)
            .font(.system(size: size * 0.45, weight: .semibold))
            .foregroundStyle(.white)
            .frame(width: size, height: size)
            .background(
                LinearGradient(colors: colors, startPoint: .topLeading, endPoint: .bottomTrailing),
                in: RoundedRectangle(cornerRadius: size * 0.28, style: .continuous)
            )
    }
}

private struct ComputerCard: View {
    @EnvironmentObject private var store: PairingStore
    let pairing: Pairing

    var body: some View {
        Card {
            HStack(spacing: 14) {
                IconTile(systemName: "desktopcomputer", colors: [.indigo, .purple], size: 52)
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
            dot(.green, "Połączono")
        case .failed(let message):
            Text(message)
                .font(.footnote)
                .foregroundStyle(.red)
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
                IconTile(systemName: "doc.on.clipboard", colors: [.blue, .cyan])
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
                    .background(Color(.tertiarySystemFill),
                                in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            }
        }
    }
}

private struct FilesCard: View {
    var body: some View {
        Card {
            HStack(spacing: 12) {
                IconTile(systemName: "folder.fill", colors: [.orange, .pink])
                VStack(alignment: .leading, spacing: 2) {
                    Text("Pliki").font(.headline)
                    Text("Zdjęcia i dokumenty w obie strony")
                        .font(.subheadline).foregroundStyle(.secondary)
                }
                Spacer(minLength: 0)
                Text("Wkrótce")
                    .font(.caption.weight(.semibold))
                    .padding(.horizontal, 10)
                    .padding(.vertical, 4)
                    .background(Color(.tertiarySystemFill), in: Capsule())
            }
        }
        .opacity(0.7)
    }
}

private struct BackTapRow: View {
    var body: some View {
        Card {
            HStack(spacing: 12) {
                IconTile(systemName: "hand.tap.fill", colors: [.green, .mint])
                VStack(alignment: .leading, spacing: 2) {
                    Text("Wysyłaj stuknięciem").font(.headline)
                    Text("Stuknij 2× w tył iPhone'a, a schowek poleci na PC")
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
                Step(number: 3, text: "Pole „Tekst” zostaw puste – wtedy wysyła się schowek.")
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
                Step(number: 7, text: "Przy pierwszym użyciu iOS zapyta o wklejanie – wybierz **Zezwól**.")
                Text("Żeby nie pytał za każdym razem: **Ustawienia → Tandem → Wklejanie z innych aplikacji → Zezwalaj**.")
                    .font(.subheadline)
            } header: {
                Text("3. Pierwsze użycie")
            } footer: {
                Text("Jeśli wysyłanie w tle nie działa, dodaj w skrócie przed „Wyślij na PC” czynność **Pobierz schowek** i wstaw ją w pole „Tekst”. Tandem na PC musi być włączony, a oba urządzenia w tej samej sieci Wi-Fi.")
            }
        }
        .navigationTitle("Stuknięcie w tył")
        .navigationBarTitleDisplayMode(.inline)
    }

    private struct Step: View {
        let number: Int
        let text: LocalizedStringKey

        var body: some View {
            HStack(alignment: .top, spacing: 12) {
                Text("\(number)")
                    .font(.footnote.bold())
                    .foregroundStyle(.white)
                    .frame(width: 24, height: 24)
                    .background(Color.indigo, in: Circle())
                Text(text)
                    .font(.subheadline)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(.vertical, 2)
        }
    }
}

// MARK: - Bez parowania

private struct NotPairedView: View {
    @EnvironmentObject private var store: PairingStore
    @Binding var showScanner: Bool

    var body: some View {
        VStack(spacing: 22) {
            Spacer()
            IconTile(systemName: "link", colors: [.indigo, .purple], size: 96)
                .shadow(color: .indigo.opacity(0.35), radius: 20, y: 10)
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
                Text(message).font(.footnote).foregroundStyle(.red)
            }
            Spacer()
            Spacer()
        }
        .padding()
    }
}

// MARK: - Pasek z komunikatem

private struct BannerView: View {
    let banner: PairingStore.Banner

    var body: some View {
        HStack(spacing: 10) {
            Image(systemName: banner.icon)
                .font(.body.weight(.semibold))
                .foregroundStyle(banner.isError ? Color.red : Color.accentColor)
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
