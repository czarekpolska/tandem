import SwiftUI
import UIKit
import UserNotifications

/// Na które strony wolno obrócić aplikację. Zwykle tylko pion (w Info.plist też); Ekran PC pozwala na poziom.
@MainActor
enum OrientationLock {
    static private(set) var mask: UIInterfaceOrientationMask = .portrait

    static func set(_ mask: UIInterfaceOrientationMask) {
        self.mask = mask
        for scene in UIApplication.shared.connectedScenes.compactMap({ $0 as? UIWindowScene }) {
            for window in scene.windows {
                var controller = window.rootViewController
                while let current = controller {
                    current.setNeedsUpdateOfSupportedInterfaceOrientations()
                    controller = current.presentedViewController
                }
            }
            scene.requestGeometryUpdate(.iOS(interfaceOrientations: mask)) { _ in }
        }
    }
}

final class AppDelegate: NSObject, UIApplicationDelegate {
    func application(_ application: UIApplication, supportedInterfaceOrientationsFor window: UIWindow?) -> UIInterfaceOrientationMask {
        OrientationLock.mask
    }
}

@main
struct TandemApp: App {
    @UIApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @StateObject private var store = PairingStore()

    init() {
        AppSettings.registerDefaults()
        // Musi być ustawione przed końcem startu – inaczej stuknięcie w powiadomienie przy zamkniętej aplikacji przepadnie.
        UNUserNotificationCenter.current().delegate = NoteRouter.shared
    }

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(store)
                .tint(Theme.accent)
                // Kod QR zeskanowany zwykłym Aparatem otwiera link tandem://pair?...
                .onOpenURL { url in
                    store.pair(with: url)
                }
        }
    }
}
