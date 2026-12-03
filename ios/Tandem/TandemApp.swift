import SwiftUI

@main
struct TandemApp: App {
    @StateObject private var store = PairingStore()

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(store)
                .tint(.indigo)
                // Kod QR zeskanowany zwykłym Aparatem otwiera link tandem://pair?...
                .onOpenURL { url in
                    store.pair(with: url)
                }
        }
    }
}
