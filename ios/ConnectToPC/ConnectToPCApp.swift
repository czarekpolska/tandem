import SwiftUI

@main
struct ConnectToPCApp: App {
    @StateObject private var store = PairingStore()

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(store)
                // Kod QR zeskanowany zwykłym Aparatem otwiera link connecttopc://pair?...
                .onOpenURL { url in
                    store.pair(with: url)
                }
        }
    }
}
