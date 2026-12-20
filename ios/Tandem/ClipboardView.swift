import SwiftUI
import UIKit
import UniformTypeIdentifiers

/// Zakładka „Schowek”: wspólna historia z PC. Stuknięcie = skopiuj na iPhonie,
/// przesunięcie = przypnij / usuń, przytrzymanie = wklej na PC, udostępnij.
struct ClipboardView: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var activity = ActivityStore.shared
    @State private var query = ""
    @AppStorage(AppSettings.autoReadPhoneClipboard) private var autoRead = true
    @AppStorage(AppSettings.autoCopyFromPC) private var autoCopy = true

    var body: some View {
        NavigationStack {
            List {
                Section {
                    sendRow
                } footer: {
                    Text(footer)
                }

                if !pinned.isEmpty {
                    Section("Przypięte") {
                        ForEach(pinned) { entry in row(entry) }
                    }
                }

                Section(pinned.isEmpty ? "Historia" : "Pozostałe") {
                    if others.isEmpty {
                        Text(query.isEmpty ? "Historia jest pusta. Skopiuj coś na PC albo na iPhonie." : "Nic nie pasuje.")
                            .font(.subheadline)
                            .foregroundStyle(.secondary)
                    }
                    ForEach(others) { entry in row(entry) }
                }
            }
            .listStyle(.insetGrouped)
            .tabBarSpace()
            .scrollContentBackground(.hidden)
            .background(Theme.window.ignoresSafeArea())
            .navigationTitle("Schowek")
            .toolbar {
                ToolbarItem(placement: .navigationBarTrailing) { ConnectionPill() }
            }
            .searchable(text: $query, prompt: "Szukaj w historii")
            .refreshable { await store.connect() }
        }
    }

    /// Systemowy przycisk „Wklej” – iOS nie pyta wtedy o zgodę. Tekst albo obraz od razu do schowka PC.
    private var sendRow: some View {
        HStack(spacing: 12) {
            IconTile(systemName: "arrow.up.doc.on.clipboard")
            VStack(alignment: .leading, spacing: 2) {
                Text("Wklej na PC").font(.subheadline.weight(.semibold))
                Text("To, co masz teraz skopiowane na iPhonie")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Spacer(minLength: 8)
            if activity.busy {
                ProgressView()
            } else {
                PasteButton(supportedContentTypes: [.image, .plainText, .text, .url]) { providers in
                    handlePaste(providers)
                }
                .labelStyle(.iconOnly)
                .buttonBorderShape(.capsule)
            }
        }
        .padding(.vertical, 2)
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

    private func handlePaste(_ providers: [NSItemProvider]) {
        guard let provider = providers.first else { return }
        if provider.canLoadObject(ofClass: UIImage.self) {
            _ = provider.loadObject(ofClass: UIImage.self) { object, _ in
                guard let image = object as? UIImage else { return }
                Task { @MainActor in await ActivityStore.shared.sendToPC(image: image) }
            }
        } else if provider.canLoadObject(ofClass: NSString.self) {
            _ = provider.loadObject(ofClass: NSString.self) { object, _ in
                guard let text = object as? String else { return }
                Task { @MainActor in await ActivityStore.shared.sendToPC(text: text) }
            }
        } else if provider.canLoadObject(ofClass: URL.self) {
            _ = provider.loadObject(ofClass: URL.self) { url, _ in
                guard let url else { return }
                Task { @MainActor in await ActivityStore.shared.sendToPC(text: url.absoluteString) }
            }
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
            .tint(Theme.accent)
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
            .tint(Theme.success)
        }
        .contextMenu { ClipMenu.Items(entry: entry) }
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
        HStack(alignment: .top, spacing: 12) {
            Image(systemName: entry.source == "phone" ? "iphone" : "laptopcomputer")
                .font(.body)
                .foregroundStyle(Theme.accentText)
                .frame(width: 24)
                .padding(.top, 2)
            VStack(alignment: .leading, spacing: 4) {
                if entry.isImage {
                    ClipImage(entry: entry, height: 100)
                } else {
                    Text(entry.text)
                        .font(.subheadline)
                        .lineLimit(3)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
                Text((entry.source == "phone" ? "Z iPhone'a" : "Z komputera") + " · " + TimeText.relative(entry.at))
                    .font(.caption)
                    .foregroundStyle(Theme.inkMuted)
            }
            if entry.pinned {
                Image(systemName: "pin.fill")
                    .font(.caption)
                    .foregroundStyle(Theme.accentText)
            }
        }
        .padding(.vertical, 4)
        .contentShape(Rectangle())
    }
}
