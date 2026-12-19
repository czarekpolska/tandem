import SwiftUI
import UserNotifications

@main
struct TandemApp: App {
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
