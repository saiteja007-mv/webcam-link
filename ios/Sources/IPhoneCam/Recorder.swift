import AVFoundation
import IPhoneCamCore
import Photos

/// Records the frames that are streamed (after effects) plus the mic as AAC into a temp .mov,
/// then saves it to Photos (add-only). Capture queue only.
final class Recorder {
    private(set) var codec: RecordCodec = .hevc
    private(set) var note: String?
    private var writer: AVAssetWriter?
    private var video: AVAssetWriterInput?
    private var adaptor: AVAssetWriterInputPixelBufferAdaptor?
    private var audio: AVAssetWriterInput?
    private var audioFormat: CMAudioFormatDescription?
    private var started = false
    private var url: URL?

    var isRecording: Bool { writer != nil }

    /// `tenBitHLG`: whether the active camera format is 10-bit HLG (never with the app's 420v capture).
    func start(codec wanted: RecordCodec, w: Int, h: Int, fps: Int, tenBitHLG: Bool) {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent("WebcamLink-\(UUID().uuidString).mov")
        guard let writer = try? AVAssetWriter(outputURL: url, fileType: .mov) else { return }
        var codec = wanted
        note = nil
        var settings = Self.videoSettings(codec, w: w, h: h, fps: fps)
        if codec == .hevcHdr && !tenBitHLG {
            codec = .hevc
            note = "HDR needs a 10-bit HLG camera format; recording HEVC"
            settings = Self.videoSettings(.hevc, w: w, h: h, fps: fps)
        }
        if !writer.canApply(outputSettings: settings, forMediaType: .video) {
            note = "\(codec == .prores ? "ProRes" : "This codec") is not available for this format; recording HEVC"
            codec = .hevc
            settings = Self.videoSettings(.hevc, w: w, h: h, fps: fps)
        }
        let video = AVAssetWriterInput(mediaType: .video, outputSettings: settings)
        video.expectsMediaDataInRealTime = true
        let adaptor = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: video, sourcePixelBufferAttributes: nil)
        let audio = AVAssetWriterInput(mediaType: .audio, outputSettings: [
            AVFormatIDKey: kAudioFormatMPEG4AAC,
            AVSampleRateKey: PCM.sampleRate,
            AVNumberOfChannelsKey: 1,
            AVEncoderBitRateKey: 128_000,
        ])
        audio.expectsMediaDataInRealTime = true
        guard writer.canAdd(video) else { return }
        writer.add(video)
        if writer.canAdd(audio) { writer.add(audio) }
        guard writer.startWriting() else { return }
        self.writer = writer
        self.video = video
        self.adaptor = adaptor
        self.audio = audio
        self.codec = codec
        self.url = url
        started = false
    }

    func appendVideo(_ buffer: CVPixelBuffer, pts: CMTime) {
        guard let writer, let video, let adaptor, writer.status == .writing else { return }
        if !started {
            writer.startSession(atSourceTime: pts)
            started = true
        }
        if video.isReadyForMoreMediaData { adaptor.append(buffer, withPresentationTime: pts) }
    }

    /// One 480-frame s16 mono packet.
    func appendAudio(ptsUs: Int64, pcm: Data) {
        guard started, let audio, audio.isReadyForMoreMediaData, let sample = makeAudioSample(ptsUs: ptsUs, pcm: pcm) else {
            return
        }
        audio.append(sample)
    }

    /// Finishes the file and saves it to Photos. `done` gets an error text, or nil when saved.
    func stop(done: @escaping @Sendable (String?) -> Void) {
        guard let writer, let url else { return }
        self.writer = nil
        video?.markAsFinished()
        audio?.markAsFinished()
        let hadFrames = started
        video = nil; audio = nil; adaptor = nil
        guard hadFrames else {
            writer.cancelWriting()
            done("Nothing was recorded")
            return
        }
        let w = Unchecked(writer)
        writer.finishWriting {
            guard w.value.status == .completed else { done("Recording failed"); return }
            PHPhotoLibrary.requestAuthorization(for: .addOnly) { status in
                guard status == .authorized || status == .limited else {
                    done("Allow Photos access in Settings to save recordings")
                    return
                }
                PHPhotoLibrary.shared().performChanges({
                    let options = PHAssetResourceCreationOptions()
                    options.shouldMoveFile = true
                    PHAssetCreationRequest.forAsset().addResource(with: .video, fileURL: url, options: options)
                }, completionHandler: { ok, _ in
                    try? FileManager.default.removeItem(at: url)
                    done(ok ? nil : "Could not save to Photos")
                })
            }
        }
    }

    private static func videoSettings(_ codec: RecordCodec, w: Int, h: Int, fps: Int) -> [String: Any] {
        switch codec {
        case .prores:
            return [AVVideoCodecKey: AVVideoCodecType.proRes422, AVVideoWidthKey: w, AVVideoHeightKey: h]
        case .hevc, .hevcHdr:
            let bitrate = EncoderConfig.forFormat(w: w, h: h, fps: fps).bitrate * 2
            return [AVVideoCodecKey: AVVideoCodecType.hevc, AVVideoWidthKey: w, AVVideoHeightKey: h,
                    AVVideoCompressionPropertiesKey: [AVVideoAverageBitRateKey: bitrate,
                                                      AVVideoExpectedSourceFrameRateKey: fps]]
        }
    }

    private func makeAudioSample(ptsUs: Int64, pcm: Data) -> CMSampleBuffer? {
        if audioFormat == nil {
            var asbd = AudioStreamBasicDescription(mSampleRate: Double(PCM.sampleRate), mFormatID: kAudioFormatLinearPCM,
                                                   mFormatFlags: kLinearPCMFormatFlagIsSignedInteger | kLinearPCMFormatFlagIsPacked,
                                                   mBytesPerPacket: 2, mFramesPerPacket: 1, mBytesPerFrame: 2,
                                                   mChannelsPerFrame: 1, mBitsPerChannel: 16, mReserved: 0)
            CMAudioFormatDescriptionCreate(allocator: nil, asbd: &asbd, layoutSize: 0, layout: nil, magicCookieSize: 0,
                                           magicCookie: nil, extensions: nil, formatDescriptionOut: &audioFormat)
        }
        guard let audioFormat else { return nil }
        var block: CMBlockBuffer?
        guard CMBlockBufferCreateWithMemoryBlock(allocator: nil, memoryBlock: nil, blockLength: pcm.count,
                                                 blockAllocator: nil, customBlockSource: nil, offsetToData: 0,
                                                 dataLength: pcm.count, flags: kCMBlockBufferAssureMemoryNowFlag,
                                                 blockBufferOut: &block) == noErr, let block else { return nil }
        let copied = pcm.withUnsafeBytes {
            CMBlockBufferReplaceDataBytes(with: $0.baseAddress!, blockBuffer: block, offsetIntoDestination: 0,
                                          dataLength: pcm.count)
        }
        guard copied == noErr else { return nil }
        var sample: CMSampleBuffer?
        CMAudioSampleBufferCreateReadyWithPacketDescriptions(allocator: nil, dataBuffer: block, formatDescription: audioFormat,
                                                             sampleCount: pcm.count / 2,
                                                             presentationTimeStamp: HostClock.time(ptsUs),
                                                             packetDescriptions: nil, sampleBufferOut: &sample)
        return sample
    }
}
