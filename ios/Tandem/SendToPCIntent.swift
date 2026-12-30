import AppIntents
import UIKit

/// Akcja "Wyślij na PC" w aplikacji Skróty.
/// Działa w tle, bez otwierania Tandem - idealna pod stuknięcie w tył telefonu.
struct SendToPCIntent: AppIntent {
    static var title: LocalizedStringResource = "Wyślij na PC"
    static var description = IntentDescription(
        "Wysyła tekst do schowka komputera z Tandem. Wstaw zmienną „Schowek”, żeby wysłać schowek iPhone'a."
    )
    static var openAppWhenRun: Bool = false

    // iOS nie pozwala czytać schowka aplikacji działającej w tle, więc schowek musi podać Skrót
    // (zmienna "Schowek" albo czynność "Pobierz schowek" tuż przed - wtedy podłączy się sama).
    @Parameter(
        title: "Tekst",
        description: "Wybierz zmienną „Schowek”, żeby wysłać schowek iPhone'a.",
        inputConnectionBehavior: .connectToPreviousIntentResult
    )
    var text: String?

    static var parameterSummary: some ParameterSummary {
        Summary("Wyślij \(\.$text) na PC")
    }

    func perform() async throws -> some IntentResult & ProvidesDialog {
        guard var pairing = Pairing.loadSaved() else { throw PCClientError.notPaired }

        var candidate = text
        if candidate == nil || candidate?.isEmpty == true {
            candidate = await MainActor.run { UIPasteboard.general.string }
        }
        guard let message = candidate, !message.isEmpty else { throw SendToPCError.emptyClipboard }

        let ip: String
        do {
            ip = try await PCClient.sendClipboard(pairing, text: message, force: true).ip
        } catch where PCClientError.isOffline(error) {
            await MainActor.run { ActivityStore.shared.keepForLater(text: message) }
            return .result(dialog: IntentDialog(stringLiteral: "Zapisane. Trafi na \(pairing.pcName), gdy się połączy"))
        }
        pairing.lastGoodIP = ip
        pairing.save()

        return .result(dialog: IntentDialog(stringLiteral: "Wysłano na \(pairing.pcName) ✓"))
    }
}

/// Akcja "Wyślij plik na PC" - z menu Udostępnij (przez Skrót z "Pokaż w arkuszu udostępniania").
struct SendFilesToPCIntent: AppIntent {
    static var title: LocalizedStringResource = "Wyślij plik na PC"
    static var description = IntentDescription(
        "Wysyła zdjęcia i pliki do folderu Tandem na komputerze. Ustaw „Pliki” na „Dane wejściowe skrótu”, żeby działało z menu Udostępnij."
    )
    static var openAppWhenRun: Bool = false

    @Parameter(title: "Pliki", inputConnectionBehavior: .connectToPreviousIntentResult)
    var files: [IntentFile]

    static var parameterSummary: some ParameterSummary {
        Summary("Wyślij \(\.$files) na PC")
    }

    func perform() async throws -> some IntentResult & ProvidesDialog {
        guard var pairing = Pairing.loadSaved() else { throw PCClientError.notPaired }
        guard !files.isEmpty else { throw TransferError.noFiles }

        let ip = try await PCClient.ping(pairing)
        pairing.lastGoodIP = ip
        pairing.save()

        let names = files.map { $0.filename.isEmpty ? "plik" : $0.filename }
        let size = files.reduce(Int64(0)) { sum, file in
            sum + Int64(file.fileURL.flatMap { try? $0.resourceValues(forKeys: [.fileSizeKey]).fileSize } ?? 0)
        }
        let ticket = try await PCClient.askToReceive(names: names, size: size, ip: ip, pairing: pairing)

        for file in files {
            let name = file.filename.isEmpty ? "plik" : file.filename
            if let url = file.fileURL {
                let scoped = url.startAccessingSecurityScopedResource()
                defer { if scoped { url.stopAccessingSecurityScopedResource() } }
                try await PCClient.upload(fileURL: url, name: name, ip: ip, pairing: pairing, ticket: ticket)
            } else {
                // Skróty podały same dane - zapisujemy je na chwilę do pliku i wysyłamy.
                let folder = FileManager.default.temporaryDirectory
                    .appendingPathComponent("intent/\(UUID().uuidString)", isDirectory: true)
                try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
                defer { try? FileManager.default.removeItem(at: folder) }
                let temp = folder.appendingPathComponent(name)
                try file.data.write(to: temp)
                try await PCClient.upload(fileURL: temp, name: name, ip: ip, pairing: pairing, ticket: ticket)
            }
        }

        let what = files.count == 1 ? (files[0].filename.isEmpty ? "1 plik" : files[0].filename) : plikow(files.count)
        return .result(dialog: IntentDialog(stringLiteral: "Wysłano na \(pairing.pcName): \(what) ✓"))
    }
}

enum SendToPCError: LocalizedError {
    case emptyClipboard

    var errorDescription: String? {
        "Brak tekstu do wysłania. Stuknij pole „Tekst” i wybierz zmienną „Schowek”."
    }
}
