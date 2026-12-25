import CoreTransferable
import Foundation
import Photos
import PhotosUI
import SwiftUI
import UIKit
import UniformTypeIdentifiers

/// Zdjęcie/film z galerii skopiowane do folderu tymczasowego (z oryginalną nazwą pliku).
struct PickedMedia: Transferable {
    let url: URL

    static var transferRepresentation: some TransferRepresentation {
        FileRepresentation(contentType: .movie) { media in
            SentTransferredFile(media.url)
        } importing: { received in
            try PickedMedia(copying: received.file)
        }
        FileRepresentation(contentType: .image) { media in
            SentTransferredFile(media.url)
        } importing: { received in
            try PickedMedia(copying: received.file)
        }
    }

    init(url: URL) {
        self.url = url
    }

    init(copying source: URL) throws {
        let folder = FileManager.default.temporaryDirectory
            .appendingPathComponent("outgoing/\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let destination = folder.appendingPathComponent(source.lastPathComponent)
        try FileManager.default.copyItem(at: source, to: destination)
        self.url = destination
    }
}

enum MediaKind {
    case photo
    case video

    init?(fileName: String) {
        let ext = (fileName as NSString).pathExtension
        guard let type = UTType(filenameExtension: ext) else { return nil }
        if type.conforms(to: .movie) {
            self = .video
        } else if type.conforms(to: .image) {
            self = .photo
        } else {
            return nil
        }
    }
}

extension PairingStore {
    // MARK: - iPhone -> PC

    /// Zdjęcia i filmy z PhotosPicker.
    func uploadPhotos(_ items: [PhotosPickerItem]) async {
        guard pairing != nil, transfer == nil, !items.isEmpty else { return }
        transfer = Transfer(title: "Przygotowywanie…", subtitle: plikow(items.count), progress: nil)

        var urls: [URL] = []
        for item in items {
            if let media = try? await item.loadTransferable(type: PickedMedia.self) {
                urls.append(media.url)
            }
        }
        transfer = nil

        guard !urls.isEmpty else {
            show("exclamationmark.triangle.fill", "Nie udało się wczytać wybranych zdjęć", isError: true)
            return
        }
        await uploadFiles(urls, securityScoped: false)
    }

    /// Pliki z dysku telefonu. securityScoped = true dla plików z aplikacji Pliki (fileImporter).
    func uploadFiles(_ urls: [URL], securityScoped: Bool) async {
        guard let current = pairing, transfer == nil, !urls.isEmpty else { return }

        // Kilkadziesiąt sekund zapasu, gdyby użytkownik wyszedł z aplikacji w trakcie.
        let backgroundTask = UIApplication.shared.beginBackgroundTask(withName: "Tandem upload")
        defer {
            UIApplication.shared.endBackgroundTask(backgroundTask)
            transfer = nil
            if !securityScoped {
                for url in urls { try? FileManager.default.removeItem(at: url.deletingLastPathComponent()) }
            }
        }

        transfer = Transfer(title: "Łączenie z PC…", subtitle: "", progress: nil)
        do {
            let ip = try await PCClient.ping(current)
            remember(ip: ip)

            var size: Int64 = 0
            for url in urls {
                let scoped = securityScoped && url.startAccessingSecurityScopedResource()
                size += Int64((try? url.resourceValues(forKeys: [.fileSizeKey]))?.fileSize ?? 0)
                if scoped { url.stopAccessingSecurityScopedResource() }
            }
            // Napis o zgodzie pokazujemy dopiero, gdy komputer nie odpowiada od razu, czyli naprawdę pyta.
            let waiting = Task { @MainActor in
                try? await Task.sleep(nanoseconds: 600_000_000)
                guard !Task.isCancelled else { return }
                self.transfer = Transfer(title: "Czekam na zgodę", subtitle: "Kliknij „Przyjmij” na komputerze", progress: nil)
            }
            defer { waiting.cancel() }
            let ticket = try await PCClient.askToReceive(names: urls.map(\.lastPathComponent), size: size, ip: ip, pairing: current)
            waiting.cancel()

            for (index, url) in urls.enumerated() {
                let scoped = securityScoped && url.startAccessingSecurityScopedResource()
                defer { if scoped { url.stopAccessingSecurityScopedResource() } }

                transfer = Transfer(
                    title: urls.count > 1 ? "Wysyłanie \(index + 1) z \(urls.count)" : "Wysyłanie na PC",
                    subtitle: url.lastPathComponent,
                    progress: 0
                )
                try await PCClient.upload(fileURL: url, name: url.lastPathComponent, ip: ip, pairing: current, ticket: ticket) { [weak self] value in
                    Task { @MainActor in self?.transfer?.progress = value }
                }
            }

            UINotificationFeedbackGenerator().notificationOccurred(.success)
            let what = urls.count == 1 ? urls[0].lastPathComponent : plikow(urls.count)
            show("checkmark.circle.fill", "Wysłano na PC: \(what)")
        } catch {
            showError(error)
        }
    }

    // MARK: - PC -> iPhone

    func refreshInbox() async {
        guard let current = pairing else { return }
        do {
            let result = try await PCClient.outbox(current)
            remember(ip: result.ip)
            inbox = result.entries
        } catch {
            // Brak połączenia - status pokazuje już karta komputera.
        }
    }

    /// Pobiera plik z PC: zdjęcia i filmy do Zdjęć, reszta do Pliki → Na moim iPhonie → Tandem.
    func download(_ entry: OutboxEntry) async {
        guard let current = pairing, downloadingID == nil else { return }
        downloadingID = entry.id
        let backgroundTask = UIApplication.shared.beginBackgroundTask(withName: "Tandem download")
        defer {
            downloadingID = nil
            UIApplication.shared.endBackgroundTask(backgroundTask)
        }

        do {
            let ip = try await PCClient.ping(current)
            let temp = try await PCClient.download(entry, ip: ip, pairing: current)
            defer { try? FileManager.default.removeItem(at: temp.deletingLastPathComponent()) }

            let message: String
            if let kind = MediaKind(fileName: entry.name), await saveToPhotos(temp, kind: kind) {
                message = "Zapisano w Zdjęciach: \(entry.name)"
            } else {
                let saved = try saveToDocuments(temp, name: entry.name)
                message = "Zapisano w Plikach → Tandem: \(saved.lastPathComponent)"
            }

            try? await PCClient.removeFromOutbox(current, id: entry.id)
            inbox.removeAll { $0.id == entry.id }
            UINotificationFeedbackGenerator().notificationOccurred(.success)
            show("checkmark.circle.fill", message)
        } catch {
            showError(error)
        }
    }

    /// Usuwa plik z listy oczekujących (na PC oryginał zostaje nietknięty).
    func dismiss(_ entry: OutboxEntry) async {
        guard let current = pairing else { return }
        inbox.removeAll { $0.id == entry.id }
        try? await PCClient.removeFromOutbox(current, id: entry.id)
    }

    private func saveToPhotos(_ file: URL, kind: MediaKind) async -> Bool {
        let status = await PHPhotoLibrary.requestAuthorization(for: .addOnly)
        guard status == .authorized || status == .limited else { return false }
        do {
            try await PHPhotoLibrary.shared().performChanges {
                let request = PHAssetCreationRequest.forAsset()
                request.addResource(with: kind == .video ? .video : .photo, fileURL: file, options: nil)
            }
            return true
        } catch {
            return false
        }
    }

    /// Kopiuje do Documents/Z komputera (widoczne w aplikacji Pliki → Na moim iPhonie → Tandem).
    private func saveToDocuments(_ file: URL, name: String) throws -> URL {
        let documents = try FileManager.default.url(for: .documentDirectory, in: .userDomainMask,
                                                    appropriateFor: nil, create: true)
        let folder = documents.appendingPathComponent("Z komputera", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)

        let base = (name as NSString).deletingPathExtension
        let ext = (name as NSString).pathExtension
        var destination = folder.appendingPathComponent(name)
        var counter = 2
        while FileManager.default.fileExists(atPath: destination.path) {
            let candidate = ext.isEmpty ? "\(base) (\(counter))" : "\(base) (\(counter)).\(ext)"
            destination = folder.appendingPathComponent(candidate)
            counter += 1
        }
        try FileManager.default.copyItem(at: file, to: destination)
        return destination
    }
}
