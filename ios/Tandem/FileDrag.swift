import Foundation
import SwiftUI
import UIKit
import UniformTypeIdentifiers

/// Przeciąganie pliku z historii (zdjęcie, film, dokument) do innej aplikacji. Plik leży na PC, więc pobieranie zaczyna się
/// już przy podniesieniu karty – zanim użytkownik przejdzie do drugiej aplikacji, zwykle jest gotowy.
@MainActor
enum FileDrag {
    private static var downloads: [String: Task<URL, Error>] = [:]
    private static var cleaned = false
    /// Większe pliki pobieramy dopiero po upuszczeniu – samo przytrzymanie karty nie ma ściągać całego filmu.
    private static let eagerLimit: Int64 = 100_000_000

    private static var folder: URL {
        FileManager.default.temporaryDirectory.appendingPathComponent("drag", isDirectory: true)
    }

    static func provider(for item: TransferItem) -> NSItemProvider {
        let provider = NSItemProvider()
        guard item.exists else { return provider }
        let ext = (item.name as NSString).pathExtension
        let type = UTType(filenameExtension: ext) ?? .data
        provider.suggestedName = (item.name as NSString).deletingPathExtension
        if item.size <= eagerLimit { _ = download(item) }
        provider.registerFileRepresentation(forTypeIdentifier: type.identifier, fileOptions: [], visibility: .all) { done in
            Task { @MainActor in
                do {
                    done(try await download(item).value, false, nil)
                } catch {
                    ActivityStore.shared.store?.showError(error)
                    done(nil, false, error)
                }
            }
            return nil
        }
        return provider
    }

    private static func download(_ item: TransferItem) -> Task<URL, Error> {
        if let running = downloads[item.id] { return running }
        if !cleaned {
            cleaned = true
            try? FileManager.default.removeItem(at: folder) // kopie z poprzedniego uruchomienia
        }
        let task = Task { () throws -> URL in
            let background = UIApplication.shared.beginBackgroundTask(withName: "Tandem drag")
            defer { UIApplication.shared.endBackgroundTask(background) }
            do {
                guard let pairing = ActivityStore.shared.store?.pairing else { throw PCClientError.needsRepair }
                let ip = try await PCClient.ping(pairing)
                return try await PCClient.downloadTransfer(item, ip: ip, pairing: pairing,
                                                           to: folder.appendingPathComponent(item.id, isDirectory: true))
            } catch {
                downloads[item.id] = nil // następne przeciągnięcie spróbuje od nowa
                throw error
            }
        }
        downloads[item.id] = task
        return task
    }
}
