import AppIntents
import UIKit

/// Akcja "Wyślij na PC" w aplikacji Skróty.
/// Działa w tle, bez otwierania Tandem - idealna pod stuknięcie w tył telefonu.
struct SendToPCIntent: AppIntent {
    static var title: LocalizedStringResource = "Wyślij na PC"
    static var description = IntentDescription(
        "Wysyła tekst do schowka komputera z Tandem. Bez tekstu wysyła zawartość schowka iPhone'a."
    )
    static var openAppWhenRun: Bool = false

    @Parameter(title: "Tekst", description: "Zostaw puste, aby wysłać schowek iPhone'a.")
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
        "Schowek jest pusty – nie ma czego wysłać."
    }
}
