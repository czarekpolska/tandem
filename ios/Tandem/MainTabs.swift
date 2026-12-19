import SwiftUI

enum AppTab: Hashable {
    case activity, clipboard, files, camera, settings
}

/// Główny ekran po sparowaniu (wariant C „Aktywność”): cztery zakładki i ustawienia.
/// Własny szklany pasek (`GlassTabBar`): nazwa tylko przy aktywnej zakładce, zębatka osobno po prawej.
/// Liquid Glass na iOS 26, materiał na starszych.
struct MainTabs: View {
    let pairing: Pairing
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var link = LinkClient.shared
    @ObservedObject private var activity = ActivityStore.shared
    @State private var tab: AppTab = .activity
    @ObservedObject private var barVisibility = TabBarVisibility.shared

    var body: some View {
        tabs
            // PC potrzebuje obrazu (Zoom/Teams albo podgląd w oknie Tandem) – sami przechodzimy do Kamery.
            .onChange(of: link.cameraRequests) { _ in tab = .camera }
            // PC wrócił (np. po aktualizacji Tandem): świeża wersja i stan w Ustawieniach, bez restartu aplikacji.
            .onChange(of: link.connected) { connected in
                guard connected else { return }
                Task {
                    if !store.isConnected { await store.connect() }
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
            ActivityView(tab: $tab)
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

/// Kropka + nazwa komputera (w prawym górnym rogu zakładek).
struct ConnectionPill: View {
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var cable = CableMonitor.shared
    @State private var showComputer = false

    var body: some View {
        HStack(spacing: 6) {
            Circle()
                .fill(color)
                .frame(width: 8, height: 8)
            if store.isConnected && cable.overCable {
                Image(systemName: "cable.connector").font(.caption2.weight(.semibold))
            }
            Text(store.pairing?.pcName ?? "Komputer")
                .font(.footnote.weight(.semibold))
                .lineLimit(1)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 5)
        .background(Theme.control, in: Capsule())
        .overlay(Capsule().strokeBorder(Theme.line, lineWidth: 1))
        .contentShape(Capsule())
        .onTapGesture { showComputer = true }
        .sheet(isPresented: $showComputer) { ComputerSheet().environmentObject(store) }
        .accessibilityLabel(label)
        .accessibilityHint("Stuknij, aby zobaczyć komputer")
        .accessibilityAddTraits(.isButton)
    }

    private var color: Color {
        switch store.status {
        case .connected: return Theme.success
        case .connecting: return Theme.warning
        case .failed: return Theme.danger
        case .idle: return Theme.inkMuted.opacity(0.6)
        }
    }

    private var label: String {
        switch store.status {
        case .connected: return cable.overCable ? "Połączono z komputerem kablem" : "Połączono z komputerem"
        case .connecting: return "Łączenie"
        case .failed: return "Brak połączenia – stuknij, aby spróbować ponownie"
        case .idle: return "Nie połączono"
        }
    }
}

/// Nagłówek sekcji osi czasu: „DZIŚ”, „WCZORAJ”, „12 GRUDNIA”.
struct DayHeader: View {
    let date: Date

    var body: some View {
        Text(Self.title(for: date).uppercased())
            .font(.caption.weight(.semibold))
            .foregroundStyle(Theme.inkMuted)
            .tracking(0.6)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.top, 8)
    }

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
    @ObservedObject private var activity = ActivityStore.shared

    var body: some View {
        ZStack {
            RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Theme.control)
            if let image = activity.image(for: entry) {
                Image(uiImage: image)
                    .resizable()
                    .scaledToFit()
                    .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
            } else {
                Image(systemName: "photo")
                    .font(.title2)
                    .foregroundStyle(Theme.inkMuted)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: height, alignment: .leading)
        .frame(height: activity.image(for: entry) == nil ? 80 : nil)
        .task { await activity.loadImage(entry) }
    }
}
