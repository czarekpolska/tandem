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

        let ip = try await PCClient.sendClipboard(pairing, text: message)
        pairing.lastGoodIP = ip
        pairing.save()

        return .result(dialog: IntentDialog(stringLiteral: "Wysłano na \(pairing.pcName) ✓"))
    }
}

enum SendToPCError: LocalizedError {
    case emptyClipboard

    var errorDescription: String? {
        "Brak tekstu do wysłania. Stuknij pole „Tekst” i wybierz zmienną „Schowek”."
    }
}
