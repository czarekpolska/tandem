import AVFoundation
import Foundation
import ImageIO
import Photos

/// Zapis zdjęcia + filmu jako Live Photo (port z aplikacji Flick).
/// Wspólny identyfikator trafia do MakerNote zdjęcia (klucz "17") i do metadanych filmu,
/// a film dostaje ścieżkę still-image-time. Potem PHAssetCreationRequest: .photo + .pairedVideo.
enum LivePhotoSaver {
    struct SaveError: LocalizedError {
        let message: String
        var errorDescription: String? { message }
    }

    static func save(still: URL, video: URL, stillTime: Double) async throws {
        let identifier = UUID().uuidString
        let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("live-\(identifier)", isDirectory: true)
        try FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tmp) }

        let ext = still.pathExtension.isEmpty ? "jpg" : still.pathExtension
        let base = still.deletingPathExtension().lastPathComponent
        let outStill = tmp.appendingPathComponent("\(base).\(ext)")
        let outVideo = tmp.appendingPathComponent("\(base).MOV")

        try writeStill(src: still, dst: outStill, identifier: identifier)
        try await writeVideo(src: video, dst: outVideo, identifier: identifier, stillTime: stillTime > 0 ? stillTime : 1.5)

        try await PHPhotoLibrary.shared().performChanges {
            let request = PHAssetCreationRequest.forAsset()
            let options = PHAssetResourceCreationOptions()
            options.shouldMoveFile = false
            options.originalFilename = still.lastPathComponent
            request.addResource(with: .photo, fileURL: outStill, options: options)
            let videoOptions = PHAssetResourceCreationOptions()
            videoOptions.shouldMoveFile = false
            request.addResource(with: .pairedVideo, fileURL: outVideo, options: videoOptions)
        }
    }

    /// Kopia obrazu z identyfikatorem w Apple MakerNote. ImageIO koduje obraz ponownie (jakość 1.0), EXIF/GPS zostają.
    private static func writeStill(src: URL, dst: URL, identifier: String) throws {
        guard let source = CGImageSourceCreateWithURL(src as CFURL, nil),
              let type = CGImageSourceGetType(source) else {
            throw SaveError(message: "Nie można odczytać zdjęcia \(src.lastPathComponent)")
        }
        guard let dest = CGImageDestinationCreateWithURL(dst as CFURL, type, 1, nil) else {
            throw SaveError(message: "Nie można utworzyć pliku zdjęcia")
        }
        var props = (CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any]) ?? [:]
        var maker = (props[kCGImagePropertyMakerAppleDictionary] as? [String: Any]) ?? [:]
        maker["17"] = identifier
        props[kCGImagePropertyMakerAppleDictionary] = maker
        props[kCGImageDestinationLossyCompressionQuality] = 1.0
        CGImageDestinationAddImageFromSource(dest, source, 0, props as CFDictionary)
        guard CGImageDestinationFinalize(dest) else {
            throw SaveError(message: "Zapis zdjęcia z identyfikatorem nie powiódł się")
        }
    }

    /// Przepisuje ścieżki obrazu i dźwięku bez rekompresji do MOV, z identyfikatorem i still-image-time.
    private static func writeVideo(src: URL, dst: URL, identifier: String, stillTime: Double) async throws {
        let asset = AVURLAsset(url: src)
        let tracks = try await asset.load(.tracks)
        let reader = try AVAssetReader(asset: asset)
        let writer = try AVAssetWriter(outputURL: dst, fileType: .mov)

        let idItem = AVMutableMetadataItem()
        idItem.key = "com.apple.quicktime.content.identifier" as NSString
        idItem.keySpace = AVMetadataKeySpace.quickTimeMetadata
        idItem.value = identifier as NSString
        idItem.dataType = "com.apple.metadata.datatype.UTF-8"
        writer.metadata = [idItem]

        var pairs: [(AVAssetReaderTrackOutput, AVAssetWriterInput)] = []
        for track in tracks where track.mediaType == .video || track.mediaType == .audio {
            let output = AVAssetReaderTrackOutput(track: track, outputSettings: nil)
            output.alwaysCopiesSampleData = false
            guard reader.canAdd(output) else { continue }
            let formats = try await track.load(.formatDescriptions)
            let input = AVAssetWriterInput(mediaType: track.mediaType, outputSettings: nil, sourceFormatHint: formats.first)
            input.expectsMediaDataInRealTime = false
            if track.mediaType == .video {
                input.transform = try await track.load(.preferredTransform)
            }
            guard writer.canAdd(input) else { continue }
            reader.add(output)
            writer.add(input)
            pairs.append((output, input))
        }
        guard !pairs.isEmpty else { throw SaveError(message: "Film nie ma ścieżek do skopiowania") }

        let spec: [String: Any] = [
            kCMMetadataFormatDescriptionMetadataSpecificationKey_Identifier as String:
                "mdta/com.apple.quicktime.still-image-time",
            kCMMetadataFormatDescriptionMetadataSpecificationKey_DataType as String:
                "com.apple.metadata.datatype.int8",
        ]
        var formatDescription: CMFormatDescription?
        CMMetadataFormatDescriptionCreateWithMetadataSpecifications(
            allocator: kCFAllocatorDefault,
            metadataType: kCMMetadataFormatType_Boxed,
            metadataSpecifications: [spec] as CFArray,
            formatDescriptionOut: &formatDescription)
        let metaInput = AVAssetWriterInput(mediaType: .metadata, outputSettings: nil, sourceFormatHint: formatDescription)
        let adaptor = AVAssetWriterInputMetadataAdaptor(assetWriterInput: metaInput)
        guard writer.canAdd(metaInput) else { throw SaveError(message: "Nie można dodać ścieżki metadanych") }
        writer.add(metaInput)

        guard writer.startWriting() else { throw writer.error ?? SaveError(message: "Zapis filmu nie wystartował") }
        guard reader.startReading() else { throw reader.error ?? SaveError(message: "Odczyt filmu nie wystartował") }
        writer.startSession(atSourceTime: .zero)

        let stillItem = AVMutableMetadataItem()
        stillItem.key = "com.apple.quicktime.still-image-time" as NSString
        stillItem.keySpace = AVMetadataKeySpace.quickTimeMetadata
        stillItem.value = NSNumber(value: 0)
        stillItem.dataType = "com.apple.metadata.datatype.int8"
        adaptor.append(AVTimedMetadataGroup(
            items: [stillItem],
            timeRange: CMTimeRange(start: CMTime(seconds: max(0, stillTime), preferredTimescale: 600),
                                   duration: CMTime(value: 1, timescale: 600))))
        metaInput.markAsFinished()

        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            let group = DispatchGroup()
            for (index, pair) in pairs.enumerated() {
                let queue = DispatchQueue(label: "tandem.live.copy.\(index)")
                var finished = false
                group.enter()
                pair.1.requestMediaDataWhenReady(on: queue) {
                    while pair.1.isReadyForMoreMediaData {
                        if let sample = pair.0.copyNextSampleBuffer(), pair.1.append(sample) {
                            continue
                        }
                        pair.1.markAsFinished()
                        if !finished {
                            finished = true
                            group.leave()
                        }
                        break
                    }
                }
            }
            group.notify(queue: .global()) {
                if reader.status == .failed {
                    writer.cancelWriting()
                    continuation.resume(throwing: reader.error ?? SaveError(message: "Odczyt filmu nie powiódł się"))
                    return
                }
                writer.finishWriting {
                    if writer.status == .completed {
                        continuation.resume()
                    } else {
                        continuation.resume(throwing: writer.error ?? SaveError(message: "Zapis filmu nie powiódł się"))
                    }
                }
            }
        }
    }
}
