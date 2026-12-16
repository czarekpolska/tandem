import AVFoundation
import SwiftUI

/// Filmik z instrukcją (nagranie ekranu iPhone'a z zaznaczonymi dotknięciami): zapętlony, bez dźwięku,
/// bez przycisków. Pliki .mp4 leżą w `Videos/` w aplikacji. Nie przerywa muzyki (filmy nie mają ścieżki dźwiękowej).
struct ShortcutVideo: View {
    let name: String

    var body: some View {
        Group {
            if let url = Bundle.main.url(forResource: name, withExtension: "mp4") {
                LoopingVideo(url: url)
                    .aspectRatio(1180.0 / 2556.0, contentMode: .fit)
                    .frame(maxWidth: 240)
                    .clipShape(RoundedRectangle(cornerRadius: 26, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: 26, style: .continuous)
                            .strokeBorder(Color.primary.opacity(0.18), lineWidth: 3)
                    )
                    .shadow(color: .black.opacity(0.15), radius: 10, y: 4)
            } else {
                Label("Brak filmiku z instrukcją", systemImage: "film")
                    .foregroundStyle(.secondary)
            }
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 8)
        .accessibilityLabel("Filmik z instrukcją krok po kroku")
    }
}

private struct LoopingVideo: UIViewRepresentable {
    let url: URL

    func makeUIView(context: Context) -> PlayerView {
        let view = PlayerView()
        view.play(url)
        return view
    }

    func updateUIView(_ view: PlayerView, context: Context) {}

    static func dismantleUIView(_ view: PlayerView, coordinator: ()) {
        view.stop()
    }

    final class PlayerView: UIView {
        override class var layerClass: AnyClass { AVPlayerLayer.self }
        private var playerLayer: AVPlayerLayer { layer as! AVPlayerLayer }
        private var player: AVQueuePlayer?
        private var looper: AVPlayerLooper?

        func play(_ url: URL) {
            let player = AVQueuePlayer()
            player.isMuted = true
            player.preventsDisplaySleepDuringVideoPlayback = false
            looper = AVPlayerLooper(player: player, templateItem: AVPlayerItem(url: url))
            playerLayer.player = player
            playerLayer.videoGravity = .resizeAspect
            backgroundColor = .black
            self.player = player
            player.play()
        }

        func stop() {
            player?.pause()
            looper = nil
            player = nil
        }

        // Po powrocie z tła film rusza dalej sam.
        override func didMoveToWindow() {
            super.didMoveToWindow()
            if window != nil { player?.play() } else { player?.pause() }
        }
    }
}
