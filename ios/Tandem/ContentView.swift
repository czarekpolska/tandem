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
                NotPairedView(showScanner: $showScanner)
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
                ThemeController.shared.refresh()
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
        .overlay { HintOverlay() }
        .onAppear { ThemeController.shared.start() }
    }
}

// MARK: - Wspólne elementy

/// Ikona na szarym tle, jak w oknie na PC (kolorowe jest tylko logo).
struct IconTile: View {
    let systemName: String
    var size: CGFloat = 40

    var body: some View {
        Image(systemName: systemName)
            .font(.system(size: size * 0.45, weight: .medium))
            .foregroundStyle(Theme.accentText)
            .frame(width: size, height: size)
            .background(Theme.accentSoft, in: RoundedRectangle(cornerRadius: size * 0.28, style: .continuous))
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

struct TransferProgressView: View {
    let transfer: PairingStore.Transfer

    var body: some View {
        RowCard {
            VStack(alignment: .leading, spacing: 10) {
                HStack(spacing: 12) {
                    IconTile(systemName: "arrow.up", size: 40)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(transfer.title).font(.callout).lineLimit(1)
                        if !transfer.subtitle.isEmpty {
                            Text(transfer.subtitle)
                                .font(.footnote)
                                .foregroundStyle(Theme.inkMuted)
                                .lineLimit(1)
                        }
                    }
                    Spacer(minLength: 8)
                    if let progress = transfer.progress {
                        Text("\(Int(progress * 100))%")
                            .font(.subheadline.weight(.semibold).monospacedDigit())
                    } else {
                        ProgressView()
                    }
                }
                if let progress = transfer.progress {
                    ProgressView(value: min(max(progress, 0), 1)).tint(Theme.success)
                }
            }
            .padding(14)
        }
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
        .scrollContentBackground(.hidden)
        .background(Theme.window.ignoresSafeArea())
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
        .scrollContentBackground(.hidden)
        .background(Theme.window.ignoresSafeArea())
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
                .foregroundStyle(Theme.onAccent)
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
        ScrollView {
            VStack(spacing: 0) {
                MonitorView {
                    Image(systemName: "qrcode")
                        .resizable()
                        .scaledToFit()
                        .foregroundStyle(Color(hex: 0x111111))
                        .padding(16)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                        .background(Color.white)
                }
                .accessibilityHidden(true)

                VStack(spacing: 8) {
                    if store.endedBy != nil {
                        Label("Rozłączono", systemImage: "wifi.slash")
                            .font(.footnote.weight(.semibold))
                            .foregroundStyle(Theme.warning)
                            .padding(.horizontal, 12)
                            .frame(height: 30)
                            .background(Theme.surface, in: Capsule())
                    }
                    Text(title)
                        .font(.title.weight(.bold))
                        .accessibilityAddTraits(.isHeader)
                    Text(explanation)
                        .font(.callout)
                        .foregroundStyle(Theme.inkMuted)
                }
                .multilineTextAlignment(.center)
                .foregroundStyle(Theme.ink)
                .padding(.horizontal, 28)
                .padding(.top, 6)

                RowCard {
                    PairStep(number: 1, text: "Otwórz Tandem na komputerze")
                    RowDivider()
                    PairStep(number: 2, text: "Pokaże się kod QR")
                    RowDivider()
                    PairStep(number: 3, text: "Zeskanuj go tym iPhonem")
                }
                .padding(.horizontal, 16)
                .padding(.top, 26)

                if case .failed(let message) = store.status {
                    Text(message)
                        .font(.footnote)
                        .foregroundStyle(Theme.danger)
                        .multilineTextAlignment(.center)
                        .padding(.horizontal, 28)
                        .padding(.top, 14)
                }
            }
            .padding(.top, 32)
            .padding(.bottom, 24)
        }
        .safeAreaInset(edge: .bottom) {
            VStack(spacing: 12) {
                Button { showScanner = true } label: { Label("Skanuj kod QR", systemImage: "qrcode.viewfinder") }
                    .buttonStyle(PillStyle(height: 54, wide: true))
                Text("To samo Wi-Fi albo kabel i Hotspot osobisty")
                    .font(.footnote)
                    .foregroundStyle(Theme.inkMuted)
            }
            .padding(.horizontal, 16)
            .padding(.vertical, 12)
            .background(Theme.window)
        }
        .background(Theme.window.ignoresSafeArea())
    }

    private var title: String {
        if store.endedBy != nil { return "Komputer zakończył połączenie" }
        return store.needsRepair ? "Sparuj ponownie" : "Połącz iPhone'a z\u{00A0}komputerem"
    }

    private var explanation: String {
        if let name = store.endedBy { return "\(name) rozłączył tego iPhone'a. Zeskanuj nowy kod QR z komputera, żeby połączyć je znowu." }
        return store.needsRepair
            ? "Tandem szyfruje teraz połączenie z komputerem. Zaktualizuj Tandem na PC (Ustawienia → O programie → Aktualizuj) i zeskanuj nowy kod QR."
            : "Zeskanuj kod raz. Potem łączą się same."
    }
}

/// Krok z numerem w szarym kółku (parowanie, klonowanie ekranu).
struct PairStep: View {
    let number: Int
    let text: LocalizedStringKey

    var body: some View {
        HStack(spacing: 14) {
            Text("\(number)")
                .font(.subheadline.weight(.semibold))
                .frame(width: 34, height: 34)
                .background(Theme.accentSoft, in: Circle())
            Text(text).font(.callout)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 0)
        }
        .foregroundStyle(Theme.ink)
        .padding(.horizontal, 14)
        .padding(.vertical, 11)
        .frame(minHeight: 56)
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
                    .buttonStyle(SmallPillStyle(primary: true))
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
