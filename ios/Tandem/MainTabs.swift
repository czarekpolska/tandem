import SwiftUI

enum AppTab: Hashable {
    case activity, clipboard, files, camera, settings
}

/// Główny ekran po sparowaniu: cztery zakładki i ustawienia.
/// Własny szklany pasek (`GlassTabBar`): nazwa tylko przy aktywnej zakładce, zębatka osobno po prawej.
/// Liquid Glass na iOS 26, materiał na starszych.
struct MainTabs: View {
    let pairing: Pairing
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var link = LinkClient.shared
    @ObservedObject private var activity = ActivityStore.shared
    @State private var tab: AppTab = .activity
    @ObservedObject private var barVisibility = TabBarVisibility.shared
    @ObservedObject private var pcScreen = PCScreenPresenter.shared
    /// Komputer poprosił o kamerę, gdy na wierzchu był Ekran PC. Aparat nie może ruszyć niewidoczny pod spodem.
    @State private var cameraWaiting = false

    var body: some View {
        tabs
            // PC potrzebuje obrazu (Zoom/Teams albo podgląd w oknie Tandem) – sami przechodzimy do Kamery.
            .onChange(of: link.cameraRequests) { _ in
                if pcScreen.open { cameraWaiting = true } else { tab = .camera }
            }
            .fullScreenCover(isPresented: $pcScreen.open) { PCScreenView(pairing: store.pairing ?? pairing, store: store) }
            .onChange(of: pcScreen.open) { open in
                guard !open, cameraWaiting else { return }
                cameraWaiting = false
                tab = .camera
            }
            // PC wrócił (np. po aktualizacji Tandem): świeża wersja i stan w Ustawieniach, bez restartu aplikacji.
            .onChange(of: link.connected) { connected in
                guard connected else { return }
                Task {
                    if !store.isConnected || activity.newestWaiting != nil { await store.connect() }
                    await ComputerStore.shared.refresh(store.pairing)
                }
            }
            // Na PC zmieniła się historia (ktoś coś skopiował, przyszedł plik) – odświeżamy na bieżąco.
            .onChange(of: link.historyEvents) { _ in
                guard !BackgroundKeeper.shared.running else { return } // w tle robi to BackgroundKeeper
                Task {
                    await activity.refresh()
                    await store.fetchClipboard(automatic: true)
                    await store.refreshInbox()
                }
            }
    }

    /// Systemowy TabView (trzyma stan zakładek) z ukrytym paskiem + własny szklany pasek na dole.
    private var tabs: some View {
        TabView(selection: $tab) {
            ActivityView()
                .toolbar(.hidden, for: .tabBar)
                .tag(AppTab.activity)
            ClipboardView()
                .toolbar(.hidden, for: .tabBar)
                .tag(AppTab.clipboard)
            FilesView()
                .toolbar(.hidden, for: .tabBar)
                .tag(AppTab.files)
            cameraTab
                .toolbar(.hidden, for: .tabBar)
                .tag(AppTab.camera)
            SettingsView(pairing: pairing)
                .toolbar(.hidden, for: .tabBar)
                .tag(AppTab.settings)
        }
        .safeAreaInset(edge: .bottom, spacing: 0) {
            if !barVisibility.hidden {
                GlassTabBar(tab: $tab)
                    // Najpierw cała szerokość ekranu: pasek jest węższy i przyciemnienie kończyło się razem z nim, widocznym pudełkiem.
                    .frame(maxWidth: .infinity)
                    .background { TabBarShade().opacity(tab == .camera ? 0 : 1) }
                    .transition(.move(edge: .bottom).combined(with: .opacity))
            }
        }
        .animation(.easeInOut(duration: 0.3), value: barVisibility.hidden)
    }

    private var cameraTab: some View {
        NavigationStack {
            CameraView(pairing: pairing)
        }
    }
}

/// Pod szklanym paskiem treść łagodnie znika, żeby napisy z listy nie mieszały się z ikonami. Od brzegu do brzegu i do samego dołu ekranu.
private struct TabBarShade: View {
    var body: some View {
        LinearGradient(stops: [
            .init(color: Theme.window.opacity(0), location: 0),
            .init(color: Theme.window.opacity(0.35), location: 0.2),
            .init(color: Theme.window.opacity(0.8), location: 0.45),
            .init(color: Theme.window.opacity(0.96), location: 0.75),
            .init(color: Theme.window, location: 1),
        ], startPoint: .top, endPoint: .bottom)
            .padding(.top, -34)
            .ignoresSafeArea(edges: .bottom)
            .allowsHitTesting(false)
    }
}

// MARK: - Wspólne kawałki zakładek

extension View {
    /// Wolne miejsce na dole listy, żeby ostatnie wiersze dało się przewinąć nad szklany pasek zakładek
    /// (safeAreaInset na TabView nie dociera do środka zakładek). Dawać wprost na List / ScrollView.
    func tabBarSpace() -> some View {
        safeAreaInset(edge: .bottom, spacing: 0) {
            Color.clear
                .frame(height: GlassTabBar.height + 8)
                .allowsHitTesting(false)
        }
    }
}

/// Nagłówki dni: „Dziś”, „Wczoraj”, „12 grudnia”.
enum DayHeader {
    static func title(for date: Date) -> String {
        let calendar = Calendar.current
        if calendar.isDateInToday(date) { return "Dziś" }
        if calendar.isDateInYesterday(date) { return "Wczoraj" }
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "pl_PL")
        formatter.setLocalizedDateFormatFromTemplate(calendar.isDate(date, equalTo: Date(), toGranularity: .year) ? "d MMMM" : "d MMMM yyyy")
        return formatter.string(from: date)
    }
}

enum TimeText {
    static func short(_ date: Date) -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "pl_PL")
        formatter.dateFormat = "HH:mm"
        return formatter.string(from: date)
    }

    static func relative(_ date: Date) -> String {
        let seconds = Date().timeIntervalSince(date)
        if seconds < 60 { return "teraz" }
        if Calendar.current.isDateInToday(date) { return short(date) }
        return DayHeader.title(for: date) + ", " + short(date)
    }
}

/// Miniatura obrazu ze schowka (ładowana leniwie z PC, potem z pamięci podręcznej).
struct ClipImage: View {
    let entry: ClipEntry
    var height: CGFloat = 120
    /// Zmniejszona poza głównym wątkiem – cały zrzut ekranu rysowany w liście przycinał przewijanie.
    @State private var small: UIImage?

    var body: some View {
        ZStack(alignment: .leading) {
            if let small {
                Image(uiImage: small)
                    .resizable()
                    .scaledToFit()
                    .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                    .transition(.opacity)
            } else {
                RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Theme.control)
                    .overlay(Image(systemName: "photo").font(.title2).foregroundStyle(Theme.inkMuted))
            }
        }
        // Stała wysokość: wiersz nie zmienia rozmiaru, gdy obraz się wczyta.
        .frame(maxWidth: .infinity, alignment: .leading)
        .frame(height: height)
        .task(id: entry.id) {
            guard small == nil, let image = await ActivityStore.shared.waitForImage(entry), image.size.width > 0, image.size.height > 0 else { return }
            let scale = min(1, height * 3 / image.size.height, 1100 / image.size.width)
            let size = CGSize(width: image.size.width * scale, height: image.size.height * scale)
            let ready = await image.byPreparingThumbnail(ofSize: size) ?? image
            withAnimation(.easeOut(duration: 0.2)) { small = ready }
        }
    }
}
