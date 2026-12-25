import SwiftUI
import UIKit

/// Zakładka „Ustawienia” (zębatka): komputer i lista kategorii. Same opcje są na podstronach (SettingsPages.swift).
struct SettingsView: View {
    let pairing: Pairing
    @EnvironmentObject private var store: PairingStore
    @ObservedObject private var updates = UpdateChecker.shared
    @State private var showComputer = false

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    PageTitle(text: "Ustawienia")
                    computerCard

                    RowCard {
                        category("sun.max", "Wygląd") { AppearancePage() }
                        RowDivider(inset: 58)
                        category("wifi", "Połączenie") { ConnectionPage(pairing: pairing) }
                    }
                    RowCard {
                        category("doc.on.clipboard", "Schowek") { ClipboardPage() }
                        RowDivider(inset: 58)
                        category("bell", "Powiadomienia") { NotificationsPage() }
                        RowDivider(inset: 58)
                        category("folder", "Pliki") { FilesPage() }
                        RowDivider(inset: 58)
                        category("photo.on.rectangle", "Galeria i kontakty") { AccessPage() }
                    }
                    RowCard {
                        category("display", "Ekran PC") { PCScreenPage() }
                        RowDivider(inset: 58)
                        category("iphone", "Ekran iPhone'a") { MirrorPage() }
                        RowDivider(inset: 58)
                        category("hand.tap", "Skróty") { ShortcutsPage() }
                    }
                    RowCard {
                        category("info.circle", "O programie",
                                 value: updates.phoneUpdate == nil ? UpdateChecker.currentVersion : "Nowa wersja") { AboutPage() }
                    }
                    CreditLine()
                        .padding(.top, 6)
                }
                .padding(.horizontal, 16)
                .padding(.top, 14)
                .padding(.bottom, 24)
            }
            .statusBarShade()
            .tabBarSpace()
            .background(Theme.window.ignoresSafeArea())
            .toolbar(.hidden, for: .navigationBar)
            .task { await updates.check() }
            .sheet(isPresented: $showComputer) { ComputerSheet().environmentObject(store) }
        }
    }

    private var computerCard: some View {
        Button { showComputer = true } label: {
            RowCard {
                HStack(spacing: 14) {
                    PCDesktop()
                        .frame(width: 80, height: 45)
                        .clipShape(RoundedRectangle(cornerRadius: 5, style: .continuous))
                        .padding(3)
                        .background(Color(hex: 0x0B0B0C), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(Theme.rim, lineWidth: 1))
                    VStack(alignment: .leading, spacing: 4) {
                        Text(store.pairing?.pcName ?? pairing.pcName)
                            .font(.callout.weight(.semibold))
                            .foregroundStyle(Theme.ink)
                            .lineLimit(1)
                        ConnectionLine(status: store.status)
                    }
                    Spacer(minLength: 0)
                    RowArrow()
                }
                .padding(14)
                .contentShape(Rectangle())
            }
        }
        .buttonStyle(.plain)
    }

    private func category<Page: View>(_ icon: String, _ title: String, value: String = "",
                                      @ViewBuilder page: @escaping () -> Page) -> some View {
        NavigationLink {
            page()
        } label: {
            HStack(spacing: 14) {
                IconTile(systemName: icon, size: 30)
                Text(title).font(.callout).foregroundStyle(Theme.ink)
                Spacer(minLength: 8)
                RowArrow(value: value)
            }
            .padding(.horizontal, 14)
            .frame(minHeight: 50)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }
}

/// Podpis na dole Ustawień.
struct CreditLine: View {
    var body: some View {
        Text(verbatim: "Written by: Claude • For Czarek • Wersja \(UpdateChecker.currentVersion)")
            .font(.footnote)
            .foregroundStyle(Theme.inkMuted)
            .lineLimit(1)
            .minimumScaleFactor(0.75)
            .frame(maxWidth: .infinity)
    }
}

/// Tekst zasłonięty rozmyciem (np. adres IP – na wypadek nagrywania ekranu).
/// Stuknięcie odkrywa go na 10 s, drugie stuknięcie zasłania od razu.
struct HiddenText: View {
    let text: String
    @State private var shown = false
    @State private var hideTask: Task<Void, Never>?

    var body: some View {
        HStack(spacing: 8) {
            Text(text)
                .font(.subheadline.monospacedDigit())
                .foregroundStyle(Theme.inkMuted)
                .blur(radius: shown ? 0 : 6)
                .accessibilityHidden(!shown)
            Image(systemName: shown ? "eye.slash" : "eye")
                .font(.footnote.weight(.semibold))
                .foregroundStyle(Theme.accentText)
        }
        .contentShape(Rectangle())
        .onTapGesture { toggle() }
        .accessibilityElement(children: .combine)
        .accessibilityLabel(shown ? text : "Adres zasłonięty")
        .accessibilityHint(shown ? "Stuknij, aby zasłonić" : "Stuknij, aby pokazać")
        .accessibilityAddTraits(.isButton)
        .onDisappear { hideTask?.cancel(); shown = false }
    }

    @MainActor private func toggle() {
        UIImpactFeedbackGenerator(style: .light).impactOccurred()
        withAnimation(.easeOut(duration: 0.2)) { shown.toggle() }
        hideTask?.cancel()
        guard shown else { return }
        hideTask = Task { @MainActor in
            try? await Task.sleep(nanoseconds: 10_000_000_000)
            guard !Task.isCancelled else { return }
            withAnimation(.easeOut(duration: 0.2)) { shown = false }
        }
    }
}
