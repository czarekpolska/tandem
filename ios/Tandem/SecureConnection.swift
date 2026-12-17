import CryptoKit
import Foundation
import Security

/// Szyfrowane połączenie z PC (HTTPS i WSS w sieci lokalnej).
///
/// Komputer ma własny certyfikat (nie od żadnej firmy), więc zwykłe sprawdzanie przez iOS by go odrzuciło.
/// Zamiast tego „przypinamy” go: odcisk SHA-256 certyfikatu przyszedł w kodzie QR przy parowaniu, a połączenie
/// przechodzi tylko wtedy, gdy serwer pokaże certyfikat o dokładnie tym odcisku. Ktoś, kto podszywa się pod PC
/// w tej samej sieci, nie ma klucza do tego certyfikatu – połączenie zostanie zerwane, zanim pójdzie token czy dane.
final class TLSPin: NSObject, URLSessionDelegate, URLSessionTaskDelegate {
    static let shared = TLSPin()

    private let lock = NSLock()
    private var allowed = Set<String>()

    /// Dopuszcza certyfikat o tym odcisku (z kodu QR obecnego albo właśnie skanowanego komputera).
    static func allow(_ fingerprint: String) {
        shared.lock.lock()
        shared.allowed.insert(fingerprint)
        shared.lock.unlock()
    }

    private static func isAllowed(_ fingerprint: String) -> Bool {
        shared.lock.lock()
        defer { shared.lock.unlock() }
        return shared.allowed.contains(fingerprint)
    }

    /// Sesja, której każde połączenie przechodzi przez sprawdzanie odcisku.
    static func session(_ configuration: URLSessionConfiguration) -> URLSession {
        URLSession(configuration: configuration, delegate: shared, delegateQueue: nil)
    }

    func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let (disposition, credential) = Self.evaluate(challenge)
        completionHandler(disposition, credential)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let (disposition, credential) = Self.evaluate(challenge)
        completionHandler(disposition, credential)
    }

    static func evaluate(_ challenge: URLAuthenticationChallenge) -> (URLSession.AuthChallengeDisposition, URLCredential?) {
        guard challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              let trust = challenge.protectionSpace.serverTrust
        else { return (.performDefaultHandling, nil) }

        guard let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate],
              let leaf = chain.first
        else { return (.cancelAuthenticationChallenge, nil) }

        let der = SecCertificateCopyData(leaf) as Data
        guard isAllowed(fingerprint(of: der)) else { return (.cancelAuthenticationChallenge, nil) }
        return (.useCredential, URLCredential(trust: trust))
    }

    /// SHA-256 certyfikatu (DER), base64url bez „=” – ten sam zapis co na PC (TlsIdentity.Fingerprint).
    static func fingerprint(of der: Data) -> String {
        Data(SHA256.hash(data: der)).base64EncodedString()
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "=", with: "")
    }
}

extension Pairing {
    /// Adres usługi na PC – zawsze szyfrowany (https / wss). nil = parowanie bez odcisku (stara wersja) – trzeba sparować ponownie.
    func url(ip: String, path: String, websocket: Bool = false) -> URL? {
        guard let fingerprint, !fingerprint.isEmpty else { return nil }
        TLSPin.allow(fingerprint)
        return URL(string: "\(websocket ? "wss" : "https")://\(ip):\(port)\(path)")
    }
}
