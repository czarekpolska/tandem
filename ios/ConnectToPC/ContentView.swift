import SwiftUI

struct ContentView: View {
    @EnvironmentObject private var store: PairingStore
    @Environment(\.scenePhase) private var scenePhase
    @State private var showScanner = false

    var body: some View {
        NavigationStack {
            Group {
                if let pairing = store.pairing {
                    PairedView(pairing: pairing)
                } else {
                    NotPairedView(showScanner: $showScanner)
                }
            }
            .navigationTitle("ConnectToPC")
        }
        .sheet(isPresented: $showScanner) {
            ScannerSheet { code in
                showScanner = false
                if let url = URL(string: code) {
                    store.pair(with: url)
                }
            }
        }
        // Za każdym razem, gdy wracasz do aplikacji, sprawdzamy połączenie z PC.
        .onChange(of: scenePhase) { phase in
            if phase == .active { Task { await store.connect() } }
        }
    }
}

private struct NotPairedView: View {
    @EnvironmentObject private var store: PairingStore
    @Binding var showScanner: Bool

    var body: some View {
        VStack(spacing: 20) {
            Spacer()
            Image(systemName: "desktopcomputer.and.arrow.down")
                .font(.system(size: 64))
                .foregroundStyle(.tint)
            Text("Połącz z komputerem")
                .font(.title2.bold())
            Text("Uruchom ConnectToPC na Windowsie i zeskanuj kod QR, który pokaże się na ekranie.")
                .multilineTextAlignment(.center)
                .foregroundStyle(.secondary)
                .padding(.horizontal)
            Button {
                showScanner = true
            } label: {
                Label("Skanuj kod QR", systemImage: "qrcode.viewfinder")
                    .frame(maxWidth: .infinity)
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.large)
            .padding(.horizontal, 32)

            if case .failed(let message) = store.status {
                Text(message).font(.footnote).foregroundStyle(.red)
            }
            Spacer()
        }
        .padding()
    }
}

private struct PairedView: View {
    @EnvironmentObject private var store: PairingStore
    let pairing: Pairing

    var body: some View {
        List {
            Section {
                HStack(spacing: 14) {
                    Image(systemName: "desktopcomputer")
                        .font(.title)
                        .foregroundStyle(.tint)
                    VStack(alignment: .leading, spacing: 4) {
                        Text(pairing.pcName).font(.headline)
                        StatusLine(status: store.status)
                    }
                }
                .padding(.vertical, 6)
            }

            Section {
                Button {
                    Task { await store.connect() }
                } label: {
                    Label("Połącz ponownie", systemImage: "arrow.clockwise")
                }
                .disabled(store.status == .connecting)
            }

            Section {
                Button(role: .destructive) {
                    store.unpair()
                } label: {
                    Label("Rozłącz ten komputer", systemImage: "xmark.circle")
                }
            } footer: {
                Text("Przesyłanie plików i wspólny schowek pojawią się tutaj w następnej wersji.")
            }
        }
        .refreshable { await store.connect() }
        .task { await store.connect() }
    }
}

private struct StatusLine: View {
    let status: PairingStore.Status

    var body: some View {
        switch status {
        case .idle:
            Text("Nie połączono").font(.subheadline).foregroundStyle(.secondary)
        case .connecting:
            HStack(spacing: 6) {
                ProgressView().controlSize(.small)
                Text("Łączenie…").font(.subheadline).foregroundStyle(.secondary)
            }
        case .connected:
            Label("Połączono", systemImage: "checkmark.circle.fill")
                .font(.subheadline).foregroundStyle(.green)
        case .failed(let message):
            Text(message).font(.footnote).foregroundStyle(.red)
        }
    }
}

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
