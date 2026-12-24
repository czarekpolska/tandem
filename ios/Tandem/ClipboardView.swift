import SwiftUI
import UIKit
import UniformTypeIdentifiers

/// Zakładka „Schowek”: wspólna historia z PC. Stuknięcie = skopiuj na iPhonie,
/// przesunięcie = przypnij / usuń, przytrzymanie = wklej na PC, udostępnij.
struct ClipboardView: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var activity = ActivityStore.shared
    @State private var query = ""
    @FocusState private var searching: Bool
    @AppStorage(AppSettings.autoReadPhoneClipboard) private var autoRead = true
    @AppStorage(AppSettings.autoCopyFromPC) private var autoCopy = true

    var body: some View {
        List {
            Section {
                VStack(alignment: .leading, spacing: 10) {
                    PageTitle(text: "Schowek") {
                        if activity.busy {
                            ProgressView()
                        } else {
                            // Systemowy przycisk – iOS nie pyta wtedy o zgodę. Od razu do schowka PC.
                            PasteControl()
                                .frame(width: 112, height: 44)
                                .accessibilityLabel("Wklej na PC")
                        }
                    }
                    Text("„Wklej” wysyła na PC to, co masz skopiowane na iPhonie.")
                        .font(.footnote)
                        .foregroundStyle(Theme.inkMuted)
                        .padding(.horizontal, 4)
                    search
                }
                .listRowInsets(EdgeInsets())
                .listRowBackground(Color.clear)
                .listRowSeparator(.hidden)
            }

            if !pinned.isEmpty {
                Section {
                    ForEach(pinned) { entry in row(entry) }
                } header: { header("Przypięte") }
            }

            Section {
                if others.isEmpty {
                    Text(query.isEmpty ? "Historia jest pusta. Skopiuj coś na PC albo na iPhonie." : "Nic nie pasuje.")
                        .font(.subheadline)
                        .foregroundStyle(Theme.inkMuted)
                        .listRowBackground(Theme.surface)
                }
                ForEach(others) { entry in row(entry) }
            } header: {
                header("Historia")
            } footer: {
                Text(footer).foregroundStyle(Theme.inkMuted)
            }
        }
        .listStyle(.insetGrouped)
        .scrollDismissesKeyboard(.immediately)
        .statusBarShade()
        .tabBarSpace()
        .scrollContentBackground(.hidden)
        .background(Theme.window.ignoresSafeArea())
        .refreshable { await store.connect() }
        // Przy pisaniu pasek zakładek nie stoi nad klawiaturą.
        .onChange(of: searching) { TabBarVisibility.shared.hidden = $0 }
        .onDisappear { TabBarVisibility.shared.hidden = false }
    }

    private var search: some View {
        HStack(spacing: 10) {
            Image(systemName: "magnifyingglass").foregroundStyle(Theme.inkMuted)
            TextField("Szukaj w historii", text: $query)
                .focused($searching)
                .submitLabel(.search)
                .autocorrectionDisabled()
            if !query.isEmpty {
                Button {
                    query = ""
                    searching = false
                } label: {
                    Image(systemName: "xmark.circle.fill")
                        .foregroundStyle(Theme.inkMuted)
                        .frame(width: 32, height: 44)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel("Wyczyść")
            }
        }
        .padding(.leading, 16)
        .padding(.trailing, 10)
        .frame(height: 46)
        .background(Theme.surface, in: Capsule())
    }

    private func header(_ text: String) -> some View {
        Text(text)
            .font(.title3.weight(.bold))
            .foregroundStyle(Theme.ink)
            .textCase(nil)
            .listRowInsets(EdgeInsets(top: 14, leading: 4, bottom: 8, trailing: 4))
    }

    private var footer: String {
        switch (autoRead, autoCopy) {
        case (true, true):
            return "Automatycznie: to, co skopiujesz na iPhonie, trafia do historii przy otwarciu Tandem, a nowości z PC od razu do schowka iPhone'a."
        case (true, false):
            return "Schowek iPhone'a trafia do historii przy otwarciu Tandem. Z PC kopiujesz ręcznie – stuknij wpis."
        case (false, true):
            return "Nowości z PC od razu trafiają do schowka iPhone'a. Na PC wysyłasz przyciskiem „Wklej”."
        case (false, false):
            return "Wszystko ręcznie: stuknij wpis, żeby skopiować, albo „Wklej”, żeby wysłać na PC. Zmienisz to w Ustawieniach."
        }
    }

    // MARK: - Lista

    private var filtered: [ClipEntry] {
        let q = query.trimmingCharacters(in: .whitespaces)
        guard !q.isEmpty else { return activity.clips }
        return activity.clips.filter { !$0.isImage && $0.text.localizedCaseInsensitiveContains(q) }
    }

    private var pinned: [ClipEntry] { filtered.filter(\.pinned) }
    private var others: [ClipEntry] { filtered.filter { !$0.pinned } }

    private func row(_ entry: ClipEntry) -> some View {
        Button {
            Task { await activity.copyToPhone(entry) }
        } label: {
            ClipRow(entry: entry)
        }
        .buttonStyle(.plain)
        .swipeActions(edge: .leading) {
            Button {
                Task { await activity.togglePin(entry) }
            } label: {
                Label(entry.pinned ? "Odepnij" : "Przypnij", systemImage: entry.pinned ? "pin.slash" : "pin")
            }
            .tint(Color(hex: 0xC77700))
        }
        .swipeActions(edge: .trailing) {
            Button(role: .destructive) {
                Task { await activity.delete(entry) }
            } label: {
                Label("Usuń", systemImage: "trash")
            }
            Button {
                Task { await activity.applyOnPC(entry) }
            } label: {
                Label("Na PC", systemImage: "desktopcomputer")
            }
            .tint(Theme.toggleOn)
        }
        .listRowBackground(Theme.surface)
        .listRowInsets(EdgeInsets(top: 6, leading: 14, bottom: 6, trailing: 14))
        .contextMenu { ClipMenuItems(entry: entry) }
        // Przytrzymaj i przesuń: obrazek albo tekst do innej aplikacji (drugim palcem przejdź do niej i puść).
        .onDrag { ClipDrag.provider(for: entry) }
    }
}

/// Przeciąganie wpisu schowka do innej aplikacji (zdjęcie jako obraz, tekst jako tekst).
enum ClipDrag {
    @MainActor
    static func provider(for entry: ClipEntry) -> NSItemProvider {
        if entry.isImage, let image = ActivityStore.shared.image(for: entry) {
            return NSItemProvider(object: image)
        }
        if entry.isImage {
            // Obraz jeszcze się wczytuje – aplikacja dostanie go po upuszczeniu, gdy tylko dotrze z PC.
            let provider = NSItemProvider()
            let loading = Task { @MainActor in await ActivityStore.shared.waitForImage(entry) }
            provider.registerObject(ofClass: UIImage.self, visibility: .all) { done in
                Task { @MainActor in
                    let image = await loading.value
                    done(image, image == nil ? URLError(.cannotLoadFromNetwork) : nil)
                }
                return nil
            }
            return provider
        }
        // Sam tekst, bez nazwy pliku: NSItemProvider(object: NSString) + URL część aplikacji (np. Messenger)
        // brała jako załącznik .txt. Rejestrujemy wyłącznie dane tekstowe – aplikacja wkleja je jak tekst.
        let text = entry.text
        let provider = NSItemProvider()
        provider.suggestedName = nil
        provider.registerDataRepresentation(forTypeIdentifier: UTType.utf8PlainText.identifier, visibility: .all) { done in
            done(Data(text.utf8), nil)
            return nil
        }
        if let url = URL(string: text.trimmingCharacters(in: .whitespacesAndNewlines)),
           url.scheme?.hasPrefix("http") == true, !text.contains(" ") {
            provider.registerObject(url as NSURL, visibility: .all) // sam link – aplikacje pokażą podgląd strony
        }
        return provider
    }
}

private struct ClipRow: View {
    let entry: ClipEntry

    var body: some View {
        HStack(spacing: 14) {
            IconTile(systemName: icon, size: 34)
            VStack(alignment: .leading, spacing: 3) {
                if entry.isImage {
                    ClipImage(entry: entry, height: 100)
                } else {
                    Text(entry.text.trimmingCharacters(in: .whitespacesAndNewlines))
                        .font(.callout)
                        .foregroundStyle(Theme.ink)
                        .lineLimit(3)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
                Text((entry.source == "phone" ? "Z iPhone'a" : "Z komputera") + ", " + TimeText.relative(entry.at))
                    .font(.footnote)
                    .foregroundStyle(Theme.inkMuted)
            }
            Image(systemName: "doc.on.doc")
                .font(.subheadline)
                .foregroundStyle(Theme.inkMuted)
                .accessibilityHidden(true)
        }
        .padding(.vertical, 5)
        .contentShape(Rectangle())
    }

    private var icon: String {
        if entry.pinned { return "pin" }
        return entry.source == "phone" ? "iphone" : "desktopcomputer"
    }
}
