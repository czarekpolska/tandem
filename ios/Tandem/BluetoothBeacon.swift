import CoreBluetooth
import CryptoKit
import Foundation

/// EKSPERYMENT „Powiadomienia iPhone'a na PC” – strona iPhone'a.
///
/// Powiadomienia innych aplikacji oddaje nie Tandem, tylko sam iOS: usługa ANCS przez Bluetooth Low Energy, dla sparowanych
/// urządzeń. Komputer musi się jednak do iPhone'a podłączyć, a iPhone sam się w eterze nie zgłasza. Robi to więc Tandem:
/// ogłasza usługę, którą rozpozna tylko sparowany PC, a jej szyfrowane pole zmusza oba urządzenia do sparowania.
/// Tandem nie widzi treści powiadomień – lecą prosto z iOS do komputera.
final class BluetoothBeacon: NSObject, ObservableObject {
    static let shared = BluetoothBeacon()

    enum Status: Equatable {
        case off, waiting, connected, bluetoothOff, denied, failed
    }

    @Published private(set) var status: Status = .off
    /// Komputer powiedział przez Wi-Fi albo kabel, że odbiera z tego iPhone'a przez Bluetooth (od 0.15.2).
    /// Sam iPhone tego nie wie: powiadomienia i muzykę oddaje iOS, a nie Tandem.
    @Published private(set) var pcReceives = false

    /// Stan do pokazania.
    var shown: Status { pcReceives ? .connected : status }

    func pcReported(_ receives: Bool) {
        if pcReceives != receives { pcReceives = receives }
    }

    /// Wszystko poniżej tylko na wątku głównym (tam też CoreBluetooth oddaje wywołania).
    private var manager: CBPeripheralManager?
    private var serviceID: CBUUID?
    private var characteristic: CBMutableCharacteristic?
    private var subscribers = Set<UUID>()

    private static let characteristicID = CBUUID(string: "7A4D0002-5C1B-4E0E-9B52-54414E44454D")
    private static let hello = Data("tandem1".utf8)

    private override init() { super.init() }

    /// Identyfikator usługi wyliczony z klucza parowania: PC szuka dokładnie tego, a obcy nie wie, czyj to iPhone.
    /// Musi zgadzać się z PC (SHA-256 z „tandem-ble:” + token, pierwsze 16 bajtów).
    static func serviceID(token: String) -> CBUUID {
        CBUUID(data: Data(SHA256.hash(data: Data("tandem-ble:\(token)".utf8)).prefix(16)))
    }

    /// Włącza albo wyłącza zgodnie z ustawieniem. Można wołać wielokrotnie.
    @MainActor
    func refresh(_ pairing: Pairing?) {
        guard UserDefaults.standard.bool(forKey: AppSettings.phoneNotifications), let pairing else {
            stop()
            return
        }
        let id = Self.serviceID(token: pairing.token)
        if manager != nil, id == serviceID { return }
        stop()
        serviceID = id
        // Pierwsze utworzenie pokazuje pytanie iOS o zgodę na Bluetooth.
        manager = CBPeripheralManager(delegate: self, queue: .main)
    }

    private func stop() {
        manager?.stopAdvertising()
        manager?.removeAllServices()
        manager?.delegate = nil
        manager = nil
        serviceID = nil
        characteristic = nil
        subscribers.removeAll()
        if status != .off { status = .off }
    }
}

extension BluetoothBeacon: CBPeripheralManagerDelegate {
    func peripheralManagerDidUpdateState(_ peripheral: CBPeripheralManager) {
        subscribers.removeAll()
        switch peripheral.state {
        case .poweredOn:
            guard let serviceID else { return }
            let characteristic = CBMutableCharacteristic(
                type: Self.characteristicID,
                properties: [.read, .notifyEncryptionRequired],
                value: nil,
                permissions: [.readEncryptionRequired])
            let service = CBMutableService(type: serviceID, primary: true)
            service.characteristics = [characteristic]
            self.characteristic = characteristic
            peripheral.removeAllServices()
            peripheral.add(service)
        case .poweredOff:
            status = .bluetoothOff
        case .unauthorized:
            status = .denied
        case .unsupported:
            status = .failed
        default:
            break // .resetting / .unknown – zaraz przyjdzie następny stan
        }
    }

    func peripheralManager(_ peripheral: CBPeripheralManager, didAdd service: CBService, error: Error?) {
        guard error == nil, let serviceID else {
            status = .failed
            return
        }
        peripheral.startAdvertising([
            CBAdvertisementDataServiceUUIDsKey: [serviceID],
            CBAdvertisementDataLocalNameKey: "Tandem",
        ])
    }

    func peripheralManagerDidStartAdvertising(_ peripheral: CBPeripheralManager, error: Error?) {
        status = error == nil ? (subscribers.isEmpty ? .waiting : .connected) : .failed
    }

    func peripheralManager(_ peripheral: CBPeripheralManager, didReceiveRead request: CBATTRequest) {
        guard request.characteristic.uuid == Self.characteristicID else {
            peripheral.respond(to: request, withResult: .attributeNotFound)
            return
        }
        guard request.offset <= Self.hello.count else {
            peripheral.respond(to: request, withResult: .invalidOffset)
            return
        }
        request.value = Self.hello.subdata(in: request.offset..<Self.hello.count)
        peripheral.respond(to: request, withResult: .success)
    }

    /// PC zapisuje się na powiadomienia o zmianach – tak wiemy, że jest połączony.
    func peripheralManager(_ peripheral: CBPeripheralManager, central: CBCentral, didSubscribeTo characteristic: CBCharacteristic) {
        subscribers.insert(central.identifier)
        status = .connected
    }

    func peripheralManager(_ peripheral: CBPeripheralManager, central: CBCentral, didUnsubscribeFrom characteristic: CBCharacteristic) {
        subscribers.remove(central.identifier)
        if subscribers.isEmpty { status = .waiting }
    }
}
