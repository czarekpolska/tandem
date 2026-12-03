import Foundation
import UIKit

@MainActor
final class PairingStore: ObservableObject {
    enum Status: Equatable {
        case idle
        case connecting
        case connected(pcName: String)
        case failed(String)
    }

    @Published private(set) var pairing: Pairing?
    @Published private(set) var status: Status = .idle

    private let defaultsKey = "pairing"

    init() {
        if let data = UserDefaults.standard.data(forKey: defaultsKey),
           let saved = try? JSONDecoder().decode(Pairing.self, from: data) {
            pairing = saved
        }
    }

    /// Link z kodu QR. Zwraca false, jeśli to nie jest nasz kod.
    @discardableResult
    func pair(with url: URL) -> Bool {
        guard let newPairing = Pairing(url: url) else {
            status = .failed("To nie jest kod QR z ConnectToPC.")
            return false
        }
        pairing = newPairing
        save()
        Task { await connect() }
        return true
    }

    func unpair() {
        pairing = nil
        status = .idle
        UserDefaults.standard.removeObject(forKey: defaultsKey)
    }

    func connect() async {
        guard let current = pairing else { return }
        if case .connecting = status { return }
        status = .connecting
        do {
            let (ip, response) = try await PCClient.hello(current, deviceName: UIDevice.current.name)
            pairing?.lastGoodIP = ip
            pairing?.pcName = response.pcName
            save()
            status = .connected(pcName: response.pcName)
        } catch {
            status = .failed(error.localizedDescription)
        }
    }

    private func save() {
        guard let pairing, let data = try? JSONEncoder().encode(pairing) else { return }
        UserDefaults.standard.set(data, forKey: defaultsKey)
    }
}
