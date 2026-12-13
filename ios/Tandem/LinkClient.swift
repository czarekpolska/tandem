import Contacts
import Foundation
import Photos
import UIKit

/// Stałe połączenie z Tandem na PC (WebSocket /api/link), gdy aplikacja jest otwarta.
/// Komputer pyta – telefon odpowiada: galeria (lista, miniatury, pobieranie oryginałów) i kontakty.
///
/// PC → telefon: {"id":7,"cmd":"photos.list","offset":0,"limit":120,"filter":"all"|"videos"|"favorites"}
///               {"id":8,"cmd":"photos.thumbs","ids":[…],"size":224}
///               {"id":9,"cmd":"photos.export","ids":[…]}
///               {"id":10,"cmd":"contacts.list"}
///               {"id":11,"cmd":"camera.open"} – otwórz ekran Kamery (PC potrzebuje obrazu)
/// telefon → PC: {"id":7,"ok":true,"result":{…}} | {"id":7,"ok":false,"code":"photos-denied","error":"…"}
///               {"type":"progress","id":9,"done":1,"total":3}
///               binarnie: [1 B typ=2][4 B id LE][4 B indeks LE][JPEG] – miniatury
/// (musi zgadzać się z PhoneLink.cs na PC)
final class LinkClient: ObservableObject {
    static let shared = LinkClient()

    @Published private(set) var connected = false
    /// Rośnie, gdy PC prosi o otwarcie ekranu Kamery (aplikacja na PC chce obrazu albo włączono podgląd).
    @Published private(set) var cameraRequests = 0

    private let queue = DispatchQueue(label: "tandem.link")
    private let work = DispatchQueue(label: "tandem.link.work", qos: .userInitiated)
    private lazy var urlSession = URLSession(configuration: .default)

    // queue
    private var pairing: Pairing?
    private var socket: URLSessionWebSocketTask?
    private var socketIP: String?
    private var ipIndex = 0
    private var running = false
    private var isConnected = false
    private var retryDelay: TimeInterval = 1

    // work – lista zdjęć zapamiętana między porcjami (offset/limit)
    private var fetchFilter: String?
    private var fetchResult: PHFetchResult<PHAsset>?
    private let imageManager = PHCachingImageManager()

    private init() {}

    // MARK: - Połączenie

    /// Aplikacja na pierwszym planie i sparowana: łącz się (i wracaj po zerwaniu).
    func start(_ pairing: Pairing?) {
        queue.async {
            guard let pairing else {
                self.stopLocked()
                return
            }
            let changed = self.pairing?.token != pairing.token || self.pairing?.ips != pairing.ips
            self.pairing = pairing
            if changed { self.ipIndex = 0 }
            if self.running && !changed && self.socket != nil { return }
            if changed { self.closeSocket() }
            self.running = true
            self.retryDelay = 1
            if self.socket == nil { self.connect() }
        }
    }

    /// Aplikacja w tle albo rozparowana.
    func stop() {
        queue.async { self.stopLocked() }
    }

    private func stopLocked() {
        running = false
        closeSocket()
    }

    private func closeSocket() {
        socket?.cancel(with: .goingAway, reason: nil)
        socket = nil
        setConnected(false)
    }

    private func setConnected(_ value: Bool) {
        guard value != isConnected else { return }
        isConnected = value
        DispatchQueue.main.async { self.connected = value }
    }

    private func connect() {
        guard running, let pairing else { return }
        let ips = pairing.candidateIPs
        guard !ips.isEmpty else { return }
        let ip = ips[ipIndex % ips.count]
        guard let url = URL(string: "ws://\(ip):\(pairing.port)/api/link") else { return }
        var request = URLRequest(url: url)
        request.setValue(pairing.token, forHTTPHeaderField: PCClient.tokenHeader)
        request.timeoutInterval = 4
        let task = urlSession.webSocketTask(with: request)
        task.maximumMessageSize = 1 << 20
        socket = task
        socketIP = ip
        task.resume()
        // Pierwsza wiadomość potwierdza połączenie (iOS nie daje zdarzenia "otwarte" bez delegata).
        task.sendPing { [weak self] error in
            guard let self else { return }
            self.queue.async {
                guard task === self.socket else { return }
                if error == nil {
                    self.retryDelay = 1
                    self.setConnected(true)
                }
            }
        }
        receive(on: task)
    }

    private func receive(on task: URLSessionWebSocketTask) {
        task.receive { [weak self] result in
            guard let self else { return }
            self.queue.async {
                guard task === self.socket else { return }
                switch result {
                case .success(let message):
                    self.setConnected(true)
                    if case .string(let text) = message { self.handle(text) }
                    self.receive(on: task)
                case .failure:
                    self.socket = nil
                    self.setConnected(false)
                    self.scheduleReconnect()
                }
            }
        }
    }

    private func scheduleReconnect() {
        guard running else { return }
        ipIndex += 1 // następnym razem inny adres komputera
        let delay = retryDelay
        retryDelay = min(retryDelay * 2, 10)
        queue.asyncAfter(deadline: .now() + delay) {
            guard self.running, self.socket == nil else { return }
            self.connect()
        }
    }

    // MARK: - Wysyłanie

    private func send(_ object: [String: Any], on task: URLSessionWebSocketTask) {
        guard let data = try? JSONSerialization.data(withJSONObject: object),
              let text = String(data: data, encoding: .utf8) else { return }
        task.send(.string(text)) { _ in }
    }

    private func reply(_ id: Int, _ result: Any, on task: URLSessionWebSocketTask) {
        send(["id": id, "ok": true, "result": result], on: task)
    }

    private func fail(_ id: Int, code: String, _ message: String, on task: URLSessionWebSocketTask) {
        send(["id": id, "ok": false, "code": code, "error": message], on: task)
    }

    private func sendBinary(id: Int, index: Int, payload: Data, on task: URLSessionWebSocketTask) {
        var data = Data([2])
        withUnsafeBytes(of: Int32(id).littleEndian) { data.append(contentsOf: $0) }
        withUnsafeBytes(of: Int32(index).littleEndian) { data.append(contentsOf: $0) }
        data.append(payload)
        task.send(.data(data)) { _ in }
    }

    // MARK: - Polecenia

    private func handle(_ text: String) {
        guard let task = socket,
              let data = text.data(using: .utf8),
              let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let id = (json["id"] as? NSNumber)?.intValue,
              let cmd = json["cmd"] as? String else { return }
        let ip = socketIP
        let pairing = self.pairing

        switch cmd {
        case "photos.list":
            withPhotos(id, task) { self.listPhotos(id, json, task) }
        case "photos.thumbs":
            withPhotos(id, task) { self.sendThumbs(id, json, task) }
        case "photos.export":
            guard let ip, let pairing else { return }
            withPhotos(id, task) { self.exportPhotos(id, json, ip: ip, pairing: pairing, task) }
        case "contacts.list":
            listContacts(id, task)
        case "camera.open":
            DispatchQueue.main.async { self.cameraRequests += 1 }
            reply(id, [:] as [String: Any], on: task)
        default:
            fail(id, code: "unknown", "Ta wersja Tandem na iPhonie nie zna polecenia \(cmd). Zaktualizuj aplikację.", on: task)
        }
    }

    // MARK: Zdjęcia

    /// Sprawdza (i w razie potrzeby pyta o) dostęp do zdjęć, potem wykonuje pracę w tle.
    private func withPhotos(_ id: Int, _ task: URLSessionWebSocketTask, _ body: @escaping () -> Void) {
        let run = { (status: PHAuthorizationStatus) in
            switch status {
            case .authorized, .limited:
                self.work.async(execute: body)
            default:
                self.fail(id, code: "photos-denied",
                          "Tandem nie ma dostępu do zdjęć. Na iPhonie: Ustawienia → Tandem → Zdjęcia.", on: task)
            }
        }
        let status = PHPhotoLibrary.authorizationStatus(for: .readWrite)
        if status == .notDetermined {
            PHPhotoLibrary.requestAuthorization(for: .readWrite) { run($0) }
        } else {
            run(status)
        }
    }

    private func fetch(filter: String, reset: Bool) -> PHFetchResult<PHAsset> {
        if !reset, filter == fetchFilter, let fetchResult { return fetchResult }
        let options = PHFetchOptions()
        options.sortDescriptors = [NSSortDescriptor(key: "creationDate", ascending: false)]
        switch filter {
        case "videos":
            options.predicate = NSPredicate(format: "mediaType == %d", PHAssetMediaType.video.rawValue)
        case "favorites":
            options.predicate = NSPredicate(format: "favorite == YES AND (mediaType == %d OR mediaType == %d)",
                                            PHAssetMediaType.image.rawValue, PHAssetMediaType.video.rawValue)
        default:
            options.predicate = NSPredicate(format: "mediaType == %d OR mediaType == %d",
                                            PHAssetMediaType.image.rawValue, PHAssetMediaType.video.rawValue)
        }
        let result = PHAsset.fetchAssets(with: options)
        fetchFilter = filter
        fetchResult = result
        return result
    }

    private static let iso = ISO8601DateFormatter()

    private func listPhotos(_ id: Int, _ json: [String: Any], _ task: URLSessionWebSocketTask) {
        let offset = max(0, (json["offset"] as? NSNumber)?.intValue ?? 0)
        let limit = min(500, max(1, (json["limit"] as? NSNumber)?.intValue ?? 120))
        let filter = json["filter"] as? String ?? "all"
        let result = fetch(filter: filter, reset: offset == 0)

        var items: [[String: Any]] = []
        if offset < result.count {
            let end = min(result.count, offset + limit)
            result.enumerateObjects(at: IndexSet(integersIn: offset..<end), options: []) { asset, _, _ in
                var item: [String: Any] = [
                    "id": asset.localIdentifier,
                    "kind": asset.mediaType == .video ? "video" : "photo",
                    "width": asset.pixelWidth,
                    "height": asset.pixelHeight,
                    "duration": asset.duration,
                    "favorite": asset.isFavorite,
                ]
                if let date = asset.creationDate { item["date"] = Self.iso.string(from: date) }
                items.append(item)
            }
        }
        reply(id, ["total": result.count, "items": items], on: task)
    }

    private func assets(for ids: [String]) -> [PHAsset?] {
        let found = PHAsset.fetchAssets(withLocalIdentifiers: ids, options: nil)
        var byID: [String: PHAsset] = [:]
        found.enumerateObjects { asset, _, _ in byID[asset.localIdentifier] = asset }
        return ids.map { byID[$0] }
    }

    private func sendThumbs(_ id: Int, _ json: [String: Any], _ task: URLSessionWebSocketTask) {
        let ids = json["ids"] as? [String] ?? []
        let side = CGFloat(min(512, max(64, (json["size"] as? NSNumber)?.intValue ?? 224)))
        let options = PHImageRequestOptions()
        options.deliveryMode = .highQualityFormat
        options.resizeMode = .fast
        options.isNetworkAccessAllowed = true // zdjęcia tylko w iCloud: pobierze małą wersję
        options.isSynchronous = false

        let group = DispatchGroup()
        for (index, asset) in assets(for: ids).enumerated() {
            guard let asset else { continue }
            group.enter()
            imageManager.requestImage(for: asset, targetSize: CGSize(width: side, height: side),
                                      contentMode: .aspectFill, options: options) { image, _ in
                // Odpowiedź przychodzi na wątku głównym – kodowanie JPEG poza nim.
                self.work.async {
                    if let jpeg = image?.jpegData(compressionQuality: 0.72) {
                        self.sendBinary(id: id, index: index, payload: jpeg, on: task)
                    }
                    group.leave()
                }
            }
        }
        group.notify(queue: work) {
            self.reply(id, ["count": ids.count], on: task)
        }
    }

    /// Oryginały (z edycjami) wysyłane zwykłym /api/files – trafiają do folderu odbioru i historii na PC.
    private func exportPhotos(_ id: Int, _ json: [String: Any], ip: String, pairing: Pairing, _ task: URLSessionWebSocketTask) {
        let ids = json["ids"] as? [String] ?? []
        let list = assets(for: ids).compactMap { $0 }
        Task {
            var files: [String] = []
            var lastError: Error?
            for (index, asset) in list.enumerated() {
                do {
                    let (url, name) = try await LinkClient.writeOriginal(asset)
                    defer { try? FileManager.default.removeItem(at: url.deletingLastPathComponent()) }
                    let saved = try await PCClient.upload(fileURL: url, name: name, ip: ip, pairing: pairing, quiet: true)
                    files.append(saved ?? name)
                } catch {
                    lastError = error
                }
                self.send(["type": "progress", "id": id, "done": index + 1, "total": list.count], on: task)
            }
            if files.isEmpty, let lastError {
                self.fail(id, code: "failed", "Nie udało się pobrać: \(lastError.localizedDescription)", on: task)
            } else {
                self.reply(id, ["files": files], on: task)
            }
        }
    }

    private static func writeOriginal(_ asset: PHAsset) async throws -> (URL, String) {
        let resources = PHAssetResource.assetResources(for: asset)
        let preferred: [PHAssetResourceType] = asset.mediaType == .video
            ? [.fullSizeVideo, .video]
            : [.fullSizePhoto, .photo]
        guard let resource = preferred.lazy.compactMap({ type in resources.first { $0.type == type } }).first
                ?? resources.first else {
            throw CocoaError(.fileNoSuchFile)
        }
        // Edytowane zdjęcie ma nazwę "FullSizeRender" – bierzemy nazwę oryginału z tym samym rozszerzeniem.
        var name = resource.originalFilename
        if let original = resources.first(where: { $0.type == .photo || $0.type == .video })?.originalFilename,
           original != name {
            let ext = (name as NSString).pathExtension
            name = ((original as NSString).deletingPathExtension as NSString).appendingPathExtension(ext) ?? original
        }

        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("export/\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let url = folder.appendingPathComponent(name)
        let options = PHAssetResourceRequestOptions()
        options.isNetworkAccessAllowed = true
        try await PHAssetResourceManager.default().writeData(for: resource, toFile: url, options: options)
        return (url, name)
    }

    // MARK: Kontakty

    private func listContacts(_ id: Int, _ task: URLSessionWebSocketTask) {
        let store = CNContactStore()
        let run = {
            self.work.async {
                let status = CNContactStore.authorizationStatus(for: .contacts)
                guard status != .denied, status != .restricted, status != .notDetermined else {
                    self.fail(id, code: "contacts-denied",
                              "Tandem nie ma dostępu do kontaktów. Na iPhonie: Ustawienia → Tandem → Kontakty.", on: task)
                    return
                }
                let keys: [CNKeyDescriptor] = [
                    CNContactFormatter.descriptorForRequiredKeys(for: .fullName),
                    CNContactOrganizationNameKey as CNKeyDescriptor,
                    CNContactPhoneNumbersKey as CNKeyDescriptor,
                    CNContactEmailAddressesKey as CNKeyDescriptor,
                ]
                let request = CNContactFetchRequest(keysToFetch: keys)
                request.sortOrder = .userDefault
                var items: [[String: Any]] = []
                do {
                    try store.enumerateContacts(with: request) { contact, _ in
                        func label(_ raw: String?) -> String {
                            guard let raw else { return "" }
                            return CNLabeledValue<NSString>.localizedString(forLabel: raw)
                        }
                        items.append([
                            "id": contact.identifier,
                            "name": CNContactFormatter.string(from: contact, style: .fullName) ?? "",
                            "org": contact.organizationName,
                            "phones": contact.phoneNumbers.map { ["label": label($0.label), "value": $0.value.stringValue] },
                            "emails": contact.emailAddresses.map { ["label": label($0.label), "value": $0.value as String] },
                        ])
                    }
                    self.reply(id, ["items": items], on: task)
                } catch {
                    self.fail(id, code: "failed", error.localizedDescription, on: task)
                }
            }
        }
        if CNContactStore.authorizationStatus(for: .contacts) == .notDetermined {
            store.requestAccess(for: .contacts) { _, _ in run() }
        } else {
            run()
        }
    }
}

// MARK: - Zgody (ekran główny)

enum LinkPermissions {
    static var photosGranted: Bool {
        let s = PHPhotoLibrary.authorizationStatus(for: .readWrite)
        return s == .authorized || s == .limited
    }

    static var contactsGranted: Bool {
        let s = CNContactStore.authorizationStatus(for: .contacts)
        return s != .denied && s != .restricted && s != .notDetermined
    }

    static var photosAsked: Bool { PHPhotoLibrary.authorizationStatus(for: .readWrite) != .notDetermined }
    static var contactsAsked: Bool { CNContactStore.authorizationStatus(for: .contacts) != .notDetermined }

    static func requestPhotos() async {
        _ = await PHPhotoLibrary.requestAuthorization(for: .readWrite)
    }

    static func requestContacts() async {
        _ = try? await CNContactStore().requestAccess(for: .contacts)
    }

    static func openSettings() {
        if let url = URL(string: UIApplication.openSettingsURLString) {
            UIApplication.shared.open(url)
        }
    }
}
