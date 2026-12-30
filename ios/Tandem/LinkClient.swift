import AVFoundation
import Contacts
import Foundation
import Network
import Photos
import UIKit

/// Stałe połączenie z Tandem na PC (WebSocket /api/link), gdy aplikacja jest otwarta.
/// Komputer pyta – telefon odpowiada: galeria (lista, miniatury, pobieranie oryginałów) i kontakty.
///
/// PC → telefon: {"id":7,"cmd":"photos.list","offset":0,"limit":120,"filter":"all"|"photos"|"videos"|"live"|"favorites",
///                "sort":"newest"|"oldest","album":"<id>"?}
///               {"id":8,"cmd":"photos.thumbs","ids":[…],"size":224}
///               {"id":9,"cmd":"photos.export","ids":[…],"target":"folder"|"cache","live":"motion"|"separate"|"still"}
///               {"cmd":"photos.albums"} · {"cmd":"photos.import","items":[{id,name,size,pairId,role,stillTime}]}
///               {"id":10,"cmd":"photos.index","offset":0,"limit":5000,"filter":…,"sort":…,"album":…?}
///                   → {"total","offset","ids":[…],"t":[unix s],"f":[1=film|2=Live|4=ulubione],"d":[s filmu]} – lekki spis całej galerii
///               {"id":12,"cmd":"photos.preview","ids":["…"],"size":2048} → binarnie duży JPEG (indeks 0) + {"width","height"}
///               {"cmd":"contacts.list"} · {"cmd":"contacts.thumbs","ids":[…]} · {"cmd":"contacts.photo","ids":["…"]} (pełne zdjęcie)
///               {"cmd":"phone.call"|"phone.sms","number":"…"} · {"cmd":"phone.torch","on":true} (latarka na ekranie blokady w oknie na PC)
///               {"cmd":"clipboard.set","text":"…"|"entryId":"…"} · {"id":11,"cmd":"camera.open"}
///               {"event":"ping"} – bez odpowiedzi: podtrzymanie połączenia (co 5 s, w tle co minutę)
///               {"event":"bluetooth","on":true} – bez odpowiedzi: PC odbiera przez Bluetooth (ikonka w aplikacji)
///               {"event":"unpaired"} – bez odpowiedzi: na PC rozłączono ten telefon, wracamy do ekranu parowania
///               {"event":"history"} – bez odpowiedzi: zmieniła się historia schowka/plików na PC
/// telefon → PC: {"id":7,"ok":true,"result":{…}} | {"id":7,"ok":false,"code":"photos-denied","error":"…"}
///               {"type":"progress","id":9,"done":1,"total":3}
///               {"type":"state","background":true,"battery":41,"charging":false} – w tle PC ma rzadziej wysyłać "ping"; bateria do telefonu w oknie na PC
///               binarnie: [1 B typ=2][4 B id LE][4 B indeks LE][JPEG] – miniatury
/// (musi zgadzać się z PhoneLink.cs na PC)
final class LinkClient: ObservableObject {
    static let shared = LinkClient()

    @Published private(set) var connected = false
    /// Rośnie, gdy PC prosi o otwarcie ekranu Kamery (aplikacja na PC chce obrazu albo włączono podgląd).
    @Published private(set) var cameraRequests = 0
    /// Rośnie, gdy na PC zmieniła się historia schowka albo plików (odśwież Aktywność).
    @Published private(set) var historyEvents = 0

    private let queue = DispatchQueue(label: "tandem.link")
    private let work = DispatchQueue(label: "tandem.link.work", qos: .userInitiated)
    private lazy var urlSession = TLSPin.session(.default)

    // queue
    private var pairing: Pairing?
    private var socket: URLSessionWebSocketTask?
    private var socketIP: String?
    private var ipIndex = 0
    private var running = false
    private var isConnected = false
    private var retryDelay: TimeInterval = 1
    /// Działanie w tle: aparatu nie włączymy, a PC szukamy rzadziej (bateria).
    private var inBackground = false
    private var cameraMissed = false
    private var battery: Int?
    private var charging = false
    /// Ostatnia wiadomość z PC i to, czy ten PC wysyła "ping" (od 0.10.1) – wtedy długa cisza = martwe połączenie.
    private var lastHeard = Date()
    private var pcPings = false
    private var retry: DispatchWorkItem?
    private let network = NWPathMonitor()
    private var onWiFi = true

    // work – lista zdjęć zapamiętana między porcjami (offset/limit)
    private var fetchKey: String?
    private var fetchResult: PHFetchResult<PHAsset>?
    private let imageManager = PHCachingImageManager()

    private init() {
        NotificationCenter.default.addObserver(forName: CableMonitor.routeChanged, object: nil, queue: nil) { [weak self] _ in
            self?.routeChanged()
        }
        // Powrót do Wi-Fi: łączymy się od razu, dzięki czemu w tle można próbować rzadko.
        network.pathUpdateHandler = { [weak self] path in
            guard let self else { return }
            let wifi = path.status == .satisfied && (path.usesInterfaceType(.wifi) || path.usesInterfaceType(.wiredEthernet))
            let returned = wifi && !self.onWiFi
            self.onWiFi = wifi
            guard returned, self.running, self.socket == nil else { return }
            self.ipIndex = 0
            self.retryDelay = 1
            self.connect()
        }
        network.start(queue: queue)
        DispatchQueue.main.async {
            UIDevice.current.isBatteryMonitoringEnabled = true
            for name in [UIDevice.batteryLevelDidChangeNotification, UIDevice.batteryStateDidChangeNotification] {
                NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in self?.readBattery() }
            }
            self.readBattery()
        }
    }

    /// Wątek główny. W tle wysyłamy tylko podłączenie i odłączenie ładowarki – sam poziom PC zna z Bluetooth.
    private func readBattery() {
        let level = UIDevice.current.batteryLevel
        let percent = level >= 0 ? Int((level * 100).rounded()) : nil
        let plugged = [.charging, .full].contains(UIDevice.current.batteryState)
        queue.async {
            let plugChanged = plugged != self.charging
            guard plugChanged || percent != self.battery else { return }
            self.battery = percent
            self.charging = plugged
            if plugChanged || !self.inBackground { self.sendState() }
        }
    }

    // MARK: - Połączenie

    /// Kabel podłączony albo odłączony: łączymy się od nowa najlepszą drogą (chyba że już nią idziemy).
    private func routeChanged() {
        queue.async {
            guard self.running, let best = self.pairing?.candidateIPs.first else { return }
            if self.isConnected && self.socketIP == best { return }
            self.closeSocket()
            self.ipIndex = 0
            self.retryDelay = 1
            self.connect()
        }
    }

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

    /// Stuknięto powiadomienie „PC prosi o kamerę”.
    func openCamera() {
        DispatchQueue.main.async { self.cameraRequests += 1 }
    }

    /// Wejście w działanie w tle i powrót (BackgroundKeeper).
    func setBackground(_ value: Bool) {
        queue.async {
            guard value != self.inBackground else { return }
            self.inBackground = value
            self.sendState()
            if !value, self.running, self.socket == nil { // w tle przerwy są długie – po powrocie nie czekamy
                self.retryDelay = 1
                self.connect()
            }
            guard !value, self.cameraMissed else { return }
            // PC prosił w tle o kamerę. Łączymy się od nowa – jeśli nadal jej potrzebuje, poprosi jeszcze raz.
            self.cameraMissed = false
            guard self.running else { return }
            self.closeSocket()
            self.retryDelay = 1
            self.connect()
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

    private func sendState() {
        guard isConnected, let socket else { return }
        var state: [String: Any] = ["type": "state", "background": inBackground, "charging": charging]
        if let battery { state["battery"] = battery }
        send(state, on: socket)
    }

    /// Co minutę w tle: PC zniknął bez pożegnania (uśpiony, restart), więc sami zamykamy martwe połączenie i szukamy go od nowa.
    func checkAlive() {
        queue.async {
            guard self.running, self.socket != nil, self.pcPings, Date().timeIntervalSince(self.lastHeard) > 200 else { return }
            self.closeSocket()
            self.scheduleReconnect()
        }
    }

    private func setConnected(_ value: Bool) {
        guard value != isConnected else { return }
        isConnected = value
        if value { sendState() }
        DispatchQueue.main.async {
            self.connected = value
            if !value { BluetoothBeacon.shared.pcReported(false) } // nie wiadomo; po połączeniu PC powie od nowa
        }
    }

    private func connect() {
        guard running, let pairing else { return }
        retry?.cancel()
        retry = nil
        if inBackground, !onWiFi, !CableMonitor.hotspotActive {
            scheduleReconnect() // sama sieć komórkowa: PC na pewno nie ma, nie wybudzamy radia
            return
        }
        lastHeard = Date()
        pcPings = false
        let ips = pairing.candidateIPs
        guard !ips.isEmpty else { return }
        let ip = ips[ipIndex % ips.count]
        guard let url = pairing.url(ip: ip, path: "/api/link", websocket: true) else { return }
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
                    self.lastHeard = Date()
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
        retryDelay = min(retryDelay * 2, inBackground ? 120 : 10)
        retry?.cancel()
        let work = DispatchWorkItem { [weak self] in
            guard let self, self.running, self.socket == nil else { return }
            self.connect()
        }
        retry = work
        queue.asyncAfter(deadline: .now() + delay, execute: work)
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
              let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return }
        if let event = json["event"] as? String {
            if event == "ping" { pcPings = true }
            if event == "history" { DispatchQueue.main.async { self.historyEvents += 1 } }
            if event == "bluetooth" {
                let on = (json["on"] as? NSNumber)?.boolValue ?? false
                DispatchQueue.main.async { BluetoothBeacon.shared.pcReported(on) }
            }
            if event == "unpaired", let token = pairing?.token {
                Task { @MainActor in ActivityStore.shared.store?.unpairedByPC(token: token) }
            }
            return
        }
        guard let id = (json["id"] as? NSNumber)?.intValue,
              let cmd = json["cmd"] as? String else { return }
        let ip = socketIP
        let pairing = self.pairing

        switch cmd {
        case "photos.list":
            withPhotos(id, task) { self.listPhotos(id, json, task) }
        case "photos.thumbs":
            withPhotos(id, task) { self.sendThumbs(id, json, task) }
        case "photos.index":
            withPhotos(id, task) { self.indexPhotos(id, json, task) }
        case "photos.preview":
            withPhotos(id, task) { self.sendPreview(id, json, task) }
        case "photos.export":
            guard let ip, let pairing else { return }
            withPhotos(id, task) { self.exportPhotos(id, json, ip: ip, pairing: pairing, task) }
        case "photos.albums":
            withPhotos(id, task) { self.listAlbums(id, task) }
        case "photos.import":
            guard let pairing else { return }
            importPhotos(id, json, pairing: pairing, task)
        case "contacts.list":
            listContacts(id, task)
        case "contacts.thumbs":
            sendContactThumbs(id, json, task)
        case "contacts.photo":
            sendContactPhoto(id, json, task)
        case "phone.call", "phone.sms":
            openPhone(id, cmd: cmd, json, task)
        case "clipboard.set":
            let text = json["text"] as? String
            let entryID = json["entryId"] as? String
            Task { @MainActor in
                if BackgroundKeeper.inBackground {
                    let noted = await ActivityStore.shared.waitWithPaste(text: text, imageEntryID: entryID)
                    self.reply(id, ["pending": true, "noted": noted], on: task)
                    return
                }
                let ok = await ActivityStore.shared.setFromPC(text: text, imageEntryID: entryID)
                if ok {
                    self.reply(id, [:] as [String: Any], on: task)
                } else {
                    self.fail(id, code: "failed", "Nie udało się ustawić schowka na iPhonie.", on: task)
                }
            }
        case "camera.open" where inBackground:
            cameraMissed = true
            Task { @MainActor in BackgroundKeeper.shared.noteCamera() }
            fail(id, code: "background", "Otwórz Tandem na iPhonie – w tle iOS nie daje aparatu.", on: task)
        case "camera.open":
            DispatchQueue.main.async { self.cameraRequests += 1 }
            reply(id, [:] as [String: Any], on: task)
        case "phone.torch" where inBackground:
            fail(id, code: "background", "Otwórz Tandem na iPhonie – w tle iOS nie daje latarki.", on: task)
        case "phone.torch":
            let on = (json["on"] as? NSNumber)?.boolValue ?? false
            work.async {
                if Self.setTorch(on) {
                    self.reply(id, [:] as [String: Any], on: task)
                } else {
                    self.fail(id, code: "failed", "iPhone nie dał teraz włączyć latarki.", on: task)
                }
            }
        default:
            fail(id, code: "unknown", "Ta wersja Tandem na iPhonie nie zna polecenia \(cmd). Zaktualizuj aplikację.", on: task)
        }
    }

    // MARK: Latarka

    private static func setTorch(_ on: Bool) -> Bool {
        guard let device = AVCaptureDevice.default(for: .video), device.hasTorch, device.isTorchAvailable || !on,
              (try? device.lockForConfiguration()) != nil else { return false }
        defer { device.unlockForConfiguration() }
        guard device.isTorchModeSupported(on ? .on : .off) else { return false }
        device.torchMode = on ? .on : .off
        return true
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

    private static func predicate(for filter: String) -> NSPredicate {
        let image = PHAssetMediaType.image.rawValue, video = PHAssetMediaType.video.rawValue
        switch filter {
        case "videos":
            return NSPredicate(format: "mediaType == %d", video)
        case "photos":
            return NSPredicate(format: "mediaType == %d", image)
        case "live":
            return NSPredicate(format: "mediaType == %d AND (mediaSubtypes & %d) != 0", image, PHAssetMediaSubtype.photoLive.rawValue)
        case "favorites":
            return NSPredicate(format: "favorite == YES AND (mediaType == %d OR mediaType == %d)", image, video)
        default:
            return NSPredicate(format: "mediaType == %d OR mediaType == %d", image, video)
        }
    }

    private func fetch(filter: String, sort: String, album: String?, reset: Bool) -> PHFetchResult<PHAsset> {
        let key = "\(filter)|\(sort)|\(album ?? "")"
        if !reset, key == fetchKey, let fetchResult { return fetchResult }
        let options = PHFetchOptions()
        options.sortDescriptors = [NSSortDescriptor(key: "creationDate", ascending: sort == "oldest")]
        options.predicate = Self.predicate(for: filter)
        let result: PHFetchResult<PHAsset>
        if let album, let collection = PHAssetCollection.fetchAssetCollections(withLocalIdentifiers: [album], options: nil).firstObject {
            result = PHAsset.fetchAssets(in: collection, options: options)
        } else {
            result = PHAsset.fetchAssets(with: options)
        }
        fetchKey = key
        fetchResult = result
        return result
    }

    private static let iso = ISO8601DateFormatter()

    private func listPhotos(_ id: Int, _ json: [String: Any], _ task: URLSessionWebSocketTask) {
        let offset = max(0, (json["offset"] as? NSNumber)?.intValue ?? 0)
        let limit = min(500, max(1, (json["limit"] as? NSNumber)?.intValue ?? 120))
        let filter = json["filter"] as? String ?? "all"
        let sort = json["sort"] as? String ?? "newest"
        let album = json["album"] as? String
        let result = fetch(filter: filter, sort: sort, album: album, reset: offset == 0)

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
                    "live": asset.mediaSubtypes.contains(.photoLive),
                ]
                if let date = asset.creationDate { item["date"] = Self.iso.string(from: date) }
                items.append(item)
            }
        }
        reply(id, ["total": result.count, "items": items], on: task)
    }

    /// Lekki spis galerii (porcjami do 5000): PC od razu zna wszystkie zdjęcia i rysuje całą siatkę,
    /// a miniatury dociąga przy przewijaniu. Tablice zamiast obiektów – ~50 B na zdjęcie.
    private func indexPhotos(_ id: Int, _ json: [String: Any], _ task: URLSessionWebSocketTask) {
        let offset = max(0, (json["offset"] as? NSNumber)?.intValue ?? 0)
        let limit = min(5000, max(1, (json["limit"] as? NSNumber)?.intValue ?? 5000))
        let filter = json["filter"] as? String ?? "all"
        let sort = json["sort"] as? String ?? "newest"
        let album = json["album"] as? String
        let result = fetch(filter: filter, sort: sort, album: album, reset: offset == 0)

        var ids: [String] = [], times: [Int] = [], flags: [Int] = [], durations: [Int] = []
        if offset < result.count {
            let end = min(result.count, offset + limit)
            ids.reserveCapacity(end - offset)
            result.enumerateObjects(at: IndexSet(integersIn: offset..<end), options: []) { asset, _, _ in
                ids.append(asset.localIdentifier)
                times.append(Int(asset.creationDate?.timeIntervalSince1970 ?? 0))
                var f = 0
                if asset.mediaType == .video { f |= 1 }
                if asset.mediaSubtypes.contains(.photoLive) { f |= 2 }
                if asset.isFavorite { f |= 4 }
                flags.append(f)
                durations.append(Int(asset.duration.rounded()))
            }
        }
        reply(id, ["total": result.count, "offset": offset, "ids": ids, "t": times, "f": flags, "d": durations], on: task)
    }

    /// Duży podgląd jednego zdjęcia (domyślnie 2048 px, JPEG) – do przeglądarki zdjęć na PC.
    /// Filmy i Live Photo PC odtwarza z pliku pobranego przez photos.export (target "cache").
    private func sendPreview(_ id: Int, _ json: [String: Any], _ task: URLSessionWebSocketTask) {
        let ids = json["ids"] as? [String] ?? []
        let side = CGFloat(min(4096, max(256, (json["size"] as? NSNumber)?.intValue ?? 2048)))
        guard let assetID = ids.first, let asset = assets(for: [assetID]).first ?? nil else {
            fail(id, code: "not-found", "Nie ma takiego zdjęcia na iPhonie.", on: task)
            return
        }
        let options = PHImageRequestOptions()
        options.deliveryMode = .highQualityFormat
        options.resizeMode = .exact
        options.isNetworkAccessAllowed = true
        options.isSynchronous = false
        imageManager.requestImage(for: asset, targetSize: CGSize(width: side, height: side),
                                  contentMode: .aspectFit, options: options) { image, _ in
            self.work.async {
                guard let image, let jpeg = image.jpegData(compressionQuality: 0.85) else {
                    self.fail(id, code: "failed", "Nie udało się przygotować podglądu.", on: task)
                    return
                }
                self.sendBinary(id: id, index: 0, payload: jpeg, on: task)
                self.reply(id, ["width": asset.pixelWidth, "height": asset.pixelHeight], on: task)
            }
        }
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
        // Opportunistic: najpierw od razu mała wersja, która zawsze jest w telefonie (też dla zdjęć
        // trzymanych tylko w iCloud), potem – jeśli trzeba – lepsza. PC podmienia miniaturę na nowszą.
        let options = PHImageRequestOptions()
        options.deliveryMode = .opportunistic
        options.resizeMode = .fast
        options.isNetworkAccessAllowed = true // zdjęcia tylko w iCloud: dociągnie lepszą wersję
        options.isSynchronous = false

        let group = DispatchGroup()
        for (index, asset) in assets(for: ids).enumerated() {
            guard let asset else { continue }
            group.enter()
            imageManager.requestImage(for: asset, targetSize: CGSize(width: side, height: side),
                                      contentMode: .aspectFill, options: options) { image, info in
                let degraded = (info?[PHImageResultIsDegradedKey] as? Bool) ?? false
                // Odpowiedź przychodzi na wątku głównym – kodowanie JPEG poza nim.
                self.work.async {
                    if let jpeg = image?.jpegData(compressionQuality: 0.72) {
                        self.sendBinary(id: id, index: index, payload: jpeg, on: task)
                    }
                    if !degraded { group.leave() } // ostatnia odpowiedź dla tego zdjęcia
                }
            }
        }
        group.notify(queue: work) {
            self.reply(id, ["count": ids.count], on: task)
        }
    }

    // MARK: Albumy

    private static let smartAlbums: [(PHAssetCollectionSubtype, String)] = [
        (.smartAlbumFavorites, "favorites"),
        (.smartAlbumVideos, "videos"),
        (.smartAlbumSelfPortraits, "selfies"),
        (.smartAlbumLivePhotos, "live"),
        (.smartAlbumDepthEffect, "portrait"),
        (.smartAlbumPanoramas, "panoramas"),
        (.smartAlbumScreenshots, "screenshots"),
        (.smartAlbumSlomoVideos, "slomo"),
        (.smartAlbumTimelapses, "timelapses"),
        (.smartAlbumBursts, "bursts"),
        (.smartAlbumAnimated, "animated"),
        (.smartAlbumLongExposures, "longexposure"),
    ]

    private func listAlbums(_ id: Int, _ task: URLSessionWebSocketTask) {
        let options = PHFetchOptions()
        options.sortDescriptors = [NSSortDescriptor(key: "creationDate", ascending: false)]
        options.predicate = Self.predicate(for: "all")

        var items: [[String: Any]] = []
        func add(_ collection: PHAssetCollection, smart: Bool, kind: String?) {
            let assets = PHAsset.fetchAssets(in: collection, options: options)
            guard assets.count > 0 else { return }
            var item: [String: Any] = [
                "id": collection.localIdentifier,
                "name": collection.localizedTitle ?? "Album",
                "count": assets.count,
                "smart": smart,
            ]
            if let kind { item["kind"] = kind }
            if let cover = assets.firstObject { item["coverId"] = cover.localIdentifier }
            items.append(item)
        }
        for (subtype, kind) in Self.smartAlbums {
            if let collection = PHAssetCollection.fetchAssetCollections(with: .smartAlbum, subtype: subtype, options: nil).firstObject {
                add(collection, smart: true, kind: kind)
            }
        }
        let albums = PHAssetCollection.fetchAssetCollections(with: .album, subtype: .any, options: nil)
        albums.enumerateObjects { collection, _, _ in add(collection, smart: false, kind: nil) }
        reply(id, ["items": items], on: task)
    }

    // MARK: Pobieranie na PC

    /// Oryginały (z edycjami) wysyłane zwykłym /api/files – do folderu odbioru (z historią) albo pamięci podręcznej PC
    /// (przeciąganie z galerii). Live Photo: zdjęcie i film bez zmian, PC je łączy wg swojego ustawienia.
    private func exportPhotos(_ id: Int, _ json: [String: Any], ip: String, pairing: Pairing, _ task: URLSessionWebSocketTask) {
        let ids = json["ids"] as? [String] ?? []
        let store = (json["target"] as? String) == "cache" ? "cache" : nil
        // Starsza wersja na PC nie wysyła "live" – wtedy samo zdjęcie, jak dawniej.
        let liveMode = json["live"] as? String ?? "still"
        let list = assets(for: ids).compactMap { $0 }
        Task {
            var files: [String] = []
            var items: [[String: Any]] = []
            var lastError: Error?
            for (index, asset) in list.enumerated() {
                var item: [String: Any] = ["id": asset.localIdentifier]
                do {
                    if asset.mediaSubtypes.contains(.photoLive), liveMode != "still" {
                        let (stillURL, stillName) = try await LinkClient.writeResource(asset, preferred: [.fullSizePhoto, .photo])
                        defer { try? FileManager.default.removeItem(at: stillURL.deletingLastPathComponent()) }
                        let (videoURL, videoName) = try await LinkClient.writeResource(asset, preferred: [.fullSizePairedVideo, .pairedVideo])
                        defer { try? FileManager.default.removeItem(at: videoURL.deletingLastPathComponent()) }
                        let still = try await PCClient.upload(fileURL: stillURL, name: stillName, ip: ip, pairing: pairing,
                                                              quiet: true, store: store, raw: true) ?? stillName
                        let video = try await PCClient.upload(fileURL: videoURL, name: videoName, ip: ip, pairing: pairing,
                                                              quiet: true, store: store, raw: true) ?? videoName
                        item["files"] = [still, video]
                        item["liveStill"] = still
                        item["liveVideo"] = video
                        files += [still, video]
                    } else {
                        let (url, name) = try await LinkClient.writeOriginal(asset)
                        defer { try? FileManager.default.removeItem(at: url.deletingLastPathComponent()) }
                        let saved = try await PCClient.upload(fileURL: url, name: name, ip: ip, pairing: pairing,
                                                              quiet: true, store: store) ?? name
                        item["files"] = [saved]
                        files.append(saved)
                    }
                } catch {
                    lastError = error
                    item["files"] = [] as [String]
                    item["error"] = error.localizedDescription
                }
                items.append(item)
                self.send(["type": "progress", "id": id, "done": index + 1, "total": list.count], on: task)
            }
            if files.isEmpty, let lastError {
                self.fail(id, code: "failed", "Nie udało się pobrać: \(lastError.localizedDescription)", on: task)
            } else {
                self.reply(id, ["files": files, "items": items], on: task)
            }
        }
    }

    private static func writeOriginal(_ asset: PHAsset) async throws -> (URL, String) {
        let preferred: [PHAssetResourceType] = asset.mediaType == .video
            ? [.fullSizeVideo, .video]
            : [.fullSizePhoto, .photo]
        return try await writeResource(asset, preferred: preferred)
    }

    private static func writeResource(_ asset: PHAsset, preferred: [PHAssetResourceType]) async throws -> (URL, String) {
        let resources = PHAssetResource.assetResources(for: asset)
        guard let resource = preferred.lazy.compactMap({ type in resources.first { $0.type == type } }).first
                ?? (preferred.contains(.pairedVideo) ? nil : resources.first) else {
            throw CocoaError(.fileNoSuchFile)
        }
        // Edytowane zdjęcie ma nazwę "FullSizeRender" – bierzemy nazwę oryginału z tym samym rozszerzeniem.
        var name = resource.originalFilename
        let originalTypes: [PHAssetResourceType] = preferred.contains(.pairedVideo) ? [.pairedVideo] : [.photo, .video]
        if let original = resources.first(where: { originalTypes.contains($0.type) })?.originalFilename,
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

    // MARK: Z PC do Zdjęć

    /// Pliki z kolejki PC do aplikacji Zdjęcia. Pary (zdjęcie + film z jednego Motion Photo) jako Live Photo.
    private func importPhotos(_ id: Int, _ json: [String: Any], pairing: Pairing, _ task: URLSessionWebSocketTask) {
        let items = json["items"] as? [[String: Any]] ?? []
        Task {
            let status = await PHPhotoLibrary.requestAuthorization(for: .addOnly)
            guard status == .authorized || status == .limited else {
                self.fail(id, code: "photos-denied",
                          "Tandem nie może zapisywać w Zdjęciach. Na iPhonie: Ustawienia → Tandem → Zdjęcia.", on: task)
                return
            }
            let ip: String
            do { ip = try await PCClient.ping(pairing) } catch {
                self.fail(id, code: "offline", error.localizedDescription, on: task)
                return
            }

            // Pary razem, reszta pojedynczo (kolejność jak na PC).
            var groups: [[[String: Any]]] = []
            var pairIndex: [String: Int] = [:]
            for item in items {
                if let pair = item["pairId"] as? String, !pair.isEmpty {
                    if let index = pairIndex[pair] {
                        groups[index].append(item)
                    } else {
                        pairIndex[pair] = groups.count
                        groups.append([item])
                    }
                } else {
                    groups.append([item])
                }
            }

            var saved = 0, live = 0, done = 0
            var lastError: Error?
            for group in groups {
                var downloaded: [(role: String, url: URL)] = []
                do {
                    for item in group {
                        guard let outboxID = item["id"] as? String, let name = item["name"] as? String else { continue }
                        let size = (item["size"] as? NSNumber)?.int64Value ?? 0
                        let url = try await PCClient.download(OutboxEntry(id: outboxID, name: name, size: size), ip: ip, pairing: pairing)
                        downloaded.append((role: item["role"] as? String ?? "", url: url))
                        try? await PCClient.removeFromOutbox(pairing, id: outboxID)
                    }
                    if let still = downloaded.first(where: { $0.role == "still" }),
                       let video = downloaded.first(where: { $0.role == "video" }) {
                        let stillTime = (group.first?["stillTime"] as? NSNumber)?.doubleValue ?? 0
                        do {
                            try await LivePhotoSaver.save(still: still.url, video: video.url, stillTime: stillTime)
                            live += 1
                        } catch {
                            // Nie wyszło Live Photo – zapisujemy chociaż osobno.
                            try await LinkClient.saveToPhotos(still.url)
                            try await LinkClient.saveToPhotos(video.url)
                        }
                        saved += 1
                    } else {
                        for file in downloaded {
                            try await LinkClient.saveToPhotos(file.url)
                            saved += 1
                        }
                    }
                } catch {
                    lastError = error
                }
                for file in downloaded { try? FileManager.default.removeItem(at: file.url.deletingLastPathComponent()) }
                done += group.count
                self.send(["type": "progress", "id": id, "done": done, "total": items.count], on: task)
            }
            if saved == 0, let lastError {
                self.fail(id, code: "failed", "Nie udało się zapisać: \(lastError.localizedDescription)", on: task)
            } else {
                self.reply(id, ["saved": saved, "live": live], on: task)
                if saved > 0 {
                    let text = live > 0 ? "Z PC do Zdjęć: \(saved) (Live Photo: \(live))" : "Z PC do Zdjęć: \(saved)"
                    await MainActor.run { ActivityStore.shared.store?.show("checkmark.circle.fill", text) }
                }
            }
        }
    }

    private static func saveToPhotos(_ file: URL) async throws {
        let kind = MediaKind(fileName: file.lastPathComponent)
        try await PHPhotoLibrary.shared().performChanges {
            let request = PHAssetCreationRequest.forAsset()
            let options = PHAssetResourceCreationOptions()
            options.originalFilename = file.lastPathComponent
            request.addResource(with: kind == .video ? .video : .photo, fileURL: file, options: options)
        }
    }

    // MARK: Telefon

    /// Połączenie albo SMS z komputera: iOS pokazuje na iPhonie potwierdzenie.
    private func openPhone(_ id: Int, cmd: String, _ json: [String: Any], _ task: URLSessionWebSocketTask) {
        let raw = json["number"] as? String ?? ""
        let number = String(raw.filter { "0123456789+*#".contains($0) })
        guard !number.isEmpty, let url = URL(string: (cmd == "phone.call" ? "tel:" : "sms:") + number) else {
            fail(id, code: "bad-number", "Niepoprawny numer telefonu.", on: task)
            return
        }
        let name = (json["name"] as? String).flatMap { $0.isEmpty ? nil : $0 } ?? raw
        Task { @MainActor in
            if BackgroundKeeper.inBackground {
                if await BackgroundKeeper.askToOpen(url, title: (cmd == "phone.call" ? "Zadzwoń: " : "SMS: ") + name) {
                    self.reply(id, ["notified": true], on: task)
                } else {
                    self.fail(id, code: "background", "Otwórz Tandem na iPhonie albo włącz mu powiadomienia.", on: task)
                }
                return
            }
            UIApplication.shared.open(url, options: [:]) { ok in
                if ok {
                    self.reply(id, [:] as [String: Any], on: task)
                } else {
                    self.fail(id, code: "failed", "iPhone nie otworzył połączenia.", on: task)
                }
            }
        }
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
                    CNContactGivenNameKey as CNKeyDescriptor,
                    CNContactMiddleNameKey as CNKeyDescriptor,
                    CNContactFamilyNameKey as CNKeyDescriptor,
                    CNContactNicknameKey as CNKeyDescriptor,
                    CNContactJobTitleKey as CNKeyDescriptor,
                    CNContactOrganizationNameKey as CNKeyDescriptor,
                    CNContactPhoneNumbersKey as CNKeyDescriptor,
                    CNContactEmailAddressesKey as CNKeyDescriptor,
                    CNContactImageDataAvailableKey as CNKeyDescriptor,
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
                            "given": contact.givenName,
                            "middle": contact.middleName,
                            "family": contact.familyName,
                            "nickname": contact.nickname,
                            "jobTitle": contact.jobTitle,
                            "hasImage": contact.imageDataAvailable,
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

    /// Pełne zdjęcie jednego kontaktu (do dużego podglądu na PC), binarnie jak miniatury.
    private func sendContactPhoto(_ id: Int, _ json: [String: Any], _ task: URLSessionWebSocketTask) {
        let ids = json["ids"] as? [String] ?? []
        work.async {
            guard LinkPermissions.contactsGranted else {
                self.fail(id, code: "contacts-denied", "Tandem nie ma dostępu do kontaktów.", on: task)
                return
            }
            let keys = [CNContactImageDataKey as CNKeyDescriptor, CNContactThumbnailImageDataKey as CNKeyDescriptor]
            guard let contactID = ids.first,
                  let contact = try? CNContactStore().unifiedContact(withIdentifier: contactID, keysToFetch: keys),
                  let data = contact.imageData ?? contact.thumbnailImageData,
                  let image = UIImage(data: data),
                  let jpeg = image.jpegData(compressionQuality: 0.9) else {
                self.fail(id, code: "not-found", "Ten kontakt nie ma zdjęcia.", on: task)
                return
            }
            self.sendBinary(id: id, index: 0, payload: jpeg, on: task)
            self.reply(id, ["width": Int(image.size.width * image.scale), "height": Int(image.size.height * image.scale)], on: task)
        }
    }

    /// Zdjęcia kontaktów (miniatury), binarnie jak miniatury galerii.
    private func sendContactThumbs(_ id: Int, _ json: [String: Any], _ task: URLSessionWebSocketTask) {
        let ids = json["ids"] as? [String] ?? []
        work.async {
            guard LinkPermissions.contactsGranted else {
                self.fail(id, code: "contacts-denied", "Tandem nie ma dostępu do kontaktów.", on: task)
                return
            }
            let keys = [CNContactThumbnailImageDataKey as CNKeyDescriptor]
            let predicate = CNContact.predicateForContacts(withIdentifiers: ids)
            let found = (try? CNContactStore().unifiedContacts(matching: predicate, keysToFetch: keys)) ?? []
            var byID: [String: Data] = [:]
            for contact in found {
                if let data = contact.thumbnailImageData { byID[contact.identifier] = data }
            }
            for (index, contactID) in ids.enumerated() {
                guard let data = byID[contactID], let image = UIImage(data: data),
                      let jpeg = image.jpegData(compressionQuality: 0.8) else { continue }
                self.sendBinary(id: id, index: index, payload: jpeg, on: task)
            }
            self.reply(id, ["count": ids.count], on: task)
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
