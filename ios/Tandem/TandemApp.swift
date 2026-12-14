import SwiftUI

@main
struct TandemApp: App {
    @StateObject private var store = PairingStore()

    init() {
        AppSettings.registerDefaults()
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
