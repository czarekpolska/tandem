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
    @ObservedObject private var updates = UpdateChecker.shared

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
                    UpdatesSection(updates: updates, pcVersion: computer.info?.version,
                                   pcKnownUpdate: computer.info?.updateAvailable)
                } header: {
                    Text("Aktualizacje")
                } footer: {
                    Text("Połączenie z komputerem jest szyfrowane – iPhone łączy się tylko z PC, którego certyfikat poznał z kodu QR.")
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
            .task {
                await computer.refresh(store.pairing)
                await updates.check()
            }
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
    @ObservedObject private var updates = UpdateChecker.shared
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

/// Wiersze „Aktualizacje”: wersja na iPhonie i na PC, z informacją, co zrobić, gdy jest nowsza.
private struct UpdatesSection: View {
    @ObservedObject var updates: UpdateChecker
    let pcVersion: String?
    let pcKnownUpdate: String?
    @State private var result: CheckResult?

    enum CheckResult {
        case upToDate, found, failed

        var text: String {
            switch self {
            case .upToDate: return "Masz najnowszą wersję (\(UpdateChecker.currentVersion))"
            case .found: return "Jest nowa wersja – szczegóły wyżej"
            case .failed: return "Nie udało się sprawdzić – brak internetu?"
            }
        }

        var icon: String {
            switch self {
            case .upToDate: return "checkmark.circle.fill"
            case .found: return "arrow.down.circle.fill"
            case .failed: return "wifi.exclamationmark"
            }
        }
    }

    var body: some View {
        if let phone = updates.phoneUpdate {
            VStack(alignment: .leading, spacing: 6) {
                Label("Jest Tandem \(phone.version) na iPhone'a", systemImage: "arrow.down.app.fill")
                    .font(.subheadline.weight(.semibold))
                    .foregroundStyle(Theme.accentText)
                Text("Pobierz Tandem.ipa na komputer i zainstaluj przez Sideloadly – ustawienia i parowanie zostają.")
                    .font(.caption).foregroundStyle(.secondary)
                Link(destination: UpdateChecker.ipaURL) {
                    Label("Link do Tandem.ipa", systemImage: "link")
                        .font(.subheadline)
                }
            }
            .padding(.vertical, 4)
        } else {
            InfoRow(icon: "iphone", title: "Tandem na iPhonie", value: UpdateChecker.currentVersion)
        }

        if let pc = updates.pcUpdate(installed: pcVersion)?.version ?? pcKnownUpdate {
            VStack(alignment: .leading, spacing: 4) {
                Label("Jest Tandem \(pc) na PC", systemImage: "arrow.down.circle.fill")
                    .font(.subheadline.weight(.semibold))
                    .foregroundStyle(Theme.accentText)
                Text("Na komputerze: Tandem → Ustawienia → O programie → **Aktualizuj**.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            .padding(.vertical, 4)
        }

        Button {
            Task {
                await updates.check(force: true)
                result = updates.failed ? .failed
                    : (updates.phoneUpdate == nil && updates.pcUpdate(installed: pcVersion) == nil ? .upToDate : .found)
                UINotificationFeedbackGenerator().notificationOccurred(result == .failed ? .error : .success)
            }
        } label: {
            HStack {
                Label("Sprawdź aktualizacje", systemImage: "arrow.triangle.2.circlepath")
                Spacer()
                if updates.checking { ProgressView() }
            }
        }
        .disabled(updates.checking)

        if let result, !updates.checking {
            Label(result.text, systemImage: result.icon)
                .font(.subheadline)
                .foregroundStyle(result == .failed ? Theme.danger : Theme.success)
                .transition(.opacity)
        }
    }
}
