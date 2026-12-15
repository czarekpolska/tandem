import SwiftUI
import UIKit

/// Zakładka „Ustawienia” (zębatka): komputer, schowek, dostęp dla PC, skróty, rozłączanie.
struct SettingsView: View {
    let pairing: Pairing
    @EnvironmentObject private var store: PairingStore
    @AppStorage(AppSettings.autoReadPhoneClipboard) private var autoRead = true
    @AppStorage(AppSettings.autoCopyFromPC) private var autoCopy = true
    @State private var showUnpairConfirm = false
    @ObservedObject private var computer = ComputerStore.shared

    var body: some View {
        NavigationStack {
            List {
                Section {
                    HStack(spacing: 14) {
                        IconTile(systemName: "desktopcomputer", size: 48)
                        VStack(alignment: .leading, spacing: 4) {
                            Text(pairing.pcName).font(.headline).lineLimit(1)
                            StatusLine(status: store.status)
                        }
                        Spacer(minLength: 0)
                        Button {
                            Task { await store.connect() }
                        } label: {
                            Image(systemName: "arrow.clockwise")
                                .font(.body.weight(.semibold))
                                .frame(width: 34, height: 34)
                                .background(Color(.tertiarySystemFill), in: Circle())
                        }
                        .buttonStyle(.plain)
                        .disabled(store.status == .connecting)
                    }
                    .padding(.vertical, 4)
                    HStack {
                        Label("Adres", systemImage: "wifi")
                        Spacer()
                        HiddenText(text: Self.address(of: pairing))
                    }
                    if let info = computer.info {
                        InfoRow(icon: "app.badge", title: "Tandem na PC", value: info.version)
                        InfoRow(icon: "clock", title: "Komputer działa", value: DurationText.uptime(info.uptimeSeconds))
                    }
                    LockPCRow()
                } header: {
                    Text("Komputer")
                }

                Section {
                    ScreenMirrorRow(screen: computer.info?.screen)
                } header: {
                    Text("Ekran iPhone'a na PC")
                } footer: {
                    Text("Obraz trafia do okna „Ekran iPhone'a” na PC. W Discordzie: Udostępnij ekran → Aplikacje → „Ekran iPhone'a”.")
                }

                Section {
                    Toggle(isOn: $autoCopy) {
                        Label("Automatycznie kopiuj z PC", systemImage: "arrow.down.doc.on.clipboard")
                    }
                    Toggle(isOn: $autoRead) {
                        Label("Czytaj schowek iPhone'a przy otwarciu", systemImage: "arrow.up.doc.on.clipboard")
                    }
                    Button {
                        LinkPermissions.openSettings()
                    } label: {
                        Label("Wklejanie bez pytania…", systemImage: "hand.raised")
                    }
                } header: {
                    Text("Schowek")
                } footer: {
                    Text("Każdy wpis z historii skopiujesz też ręcznie w zakładce Schowek. Żeby iPhone nie pytał za każdym razem o wklejanie: Ustawienia → Tandem → **Wklej z innych aplikacji** → **Zezwalaj**.")
                }

                Section {
                    PhoneAccessCard()
                        .listRowInsets(EdgeInsets())
                        .listRowBackground(Color.clear)
                    PCAccessInfo()
                } header: {
                    Text("Galeria i kontakty na PC")
                }

                Section {
                    NavigationLink {
                        BackTapGuideView()
                    } label: {
                        Label("Wysyłaj stuknięciem w tył", systemImage: "hand.tap")
                    }
                    NavigationLink {
                        ShareGuideView()
                    } label: {
                        Label("Wysyłaj z menu Udostępnij", systemImage: "square.and.arrow.up")
                    }
                } header: {
                    Text("Skróty")
                }

                Section {
                    Button(role: .destructive) {
                        showUnpairConfirm = true
                    } label: {
                        Label("Rozłącz komputer", systemImage: "xmark.circle")
                    }
                } footer: {
                    SettingsFooter(version: Self.version)
                        .padding(.top, 8)
                }
            }
            .listStyle(.insetGrouped)
            .scrollContentBackground(.hidden)
            .background(Theme.window.ignoresSafeArea())
            .navigationTitle("Ustawienia")
            .task { await computer.refresh(store.pairing) }
            .confirmationDialog("Rozłączyć \(pairing.pcName)?", isPresented: $showUnpairConfirm, titleVisibility: .visible) {
                Button("Rozłącz", role: .destructive) { store.unpair() }
            } message: {
                Text("Aby połączyć ponownie, zeskanujesz kod QR z komputera.")
            }
        }
    }

    /// Adres, pod którym iPhone łączy się z PC (ostatnio działający albo pierwszy z kodu QR).
    private static func address(of pairing: Pairing) -> String {
        let ip = pairing.lastGoodIP ?? pairing.ips.first ?? "?"
        return "\(ip):\(pairing.port)"
    }

    private static var version: String {
        let info = Bundle.main.infoDictionary
        let short = info?["CFBundleShortVersionString"] as? String ?? "?"
        let build = info?["CFBundleVersion"] as? String ?? "?"
        return "\(short) (\(build))"
    }
}

/// Tekst zasłonięty rozmyciem (np. adres IP – na wypadek nagrywania ekranu).
/// Stuknięcie odkrywa go na 10 s, drugie stuknięcie zasłania od razu.
struct HiddenText: View {
    let text: String
    @State private var shown = false
    @State private var hideTask: Task<Void, Never>?

    var body: some View {
        HStack(spacing: 8) {
            Text(text)
                .font(.body.monospacedDigit())
                .foregroundStyle(.secondary)
                .blur(radius: shown ? 0 : 6)
                .accessibilityHidden(!shown)
            Image(systemName: shown ? "eye.slash" : "eye")
                .font(.footnote.weight(.semibold))
                .foregroundStyle(Theme.accentText)
        }
        .contentShape(Rectangle())
        .onTapGesture { toggle() }
        .accessibilityElement(children: .combine)
        .accessibilityLabel(shown ? text : "Adres zasłonięty")
        .accessibilityHint(shown ? "Stuknij, aby zasłonić" : "Stuknij, aby pokazać")
        .accessibilityAddTraits(.isButton)
        .onDisappear { hideTask?.cancel(); shown = false }
    }

    @MainActor private func toggle() {
        UIImpactFeedbackGenerator(style: .light).impactOccurred()
        withAnimation(.easeOut(duration: 0.2)) { shown.toggle() }
        hideTask?.cancel()
        guard shown else { return }
        hideTask = Task { @MainActor in
            try? await Task.sleep(nanoseconds: 10_000_000_000)
            guard !Task.isCancelled else { return }
            withAnimation(.easeOut(duration: 0.2)) { shown = false }
        }
    }
}

/// „Zablokuj komputer” w Ustawieniach (z potwierdzeniem).
private struct LockPCRow: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var computer = ComputerStore.shared
    @State private var confirm = false

    var body: some View {
        Button {
            confirm = true
        } label: {
            Label("Zablokuj komputer", systemImage: "lock.fill")
        }
        .confirmationDialog("Zablokować komputer?", isPresented: $confirm, titleVisibility: .visible) {
            Button("Zablokuj", role: .destructive) { Task { await computer.lock(store.pairing) } }
        }
    }
}
