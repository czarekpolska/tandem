import SwiftUI

/// Zakładka „Ustawienia” (zębatka): komputer, schowek, dostęp dla PC, skróty, rozłączanie.
struct SettingsView: View {
    let pairing: Pairing
    @EnvironmentObject private var store: PairingStore
    @AppStorage(AppSettings.autoReadPhoneClipboard) private var autoRead = true
    @AppStorage(AppSettings.autoCopyFromPC) private var autoCopy = true
    @State private var showUnpairConfirm = false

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
                } header: {
                    Text("Komputer")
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
                    Text("Tandem \(Self.version)")
                }
            }
            .listStyle(.insetGrouped)
            .scrollContentBackground(.hidden)
            .background(Theme.window.ignoresSafeArea())
            .navigationTitle("Ustawienia")
            .confirmationDialog("Rozłączyć \(pairing.pcName)?", isPresented: $showUnpairConfirm, titleVisibility: .visible) {
                Button("Rozłącz", role: .destructive) { store.unpair() }
            } message: {
                Text("Aby połączyć ponownie, zeskanujesz kod QR z komputera.")
            }
        }
    }

    private static var version: String {
        let info = Bundle.main.infoDictionary
        let short = info?["CFBundleShortVersionString"] as? String ?? "?"
        let build = info?["CFBundleVersion"] as? String ?? "?"
        return "\(short) (\(build))"
    }
}
