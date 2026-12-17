import AVFoundation
import CoreMedia
import IPhoneCamCore
import Synchronization

/// Microphone → 48 kHz s16 mono, exact 480-frame packets (§7), PTS in host-clock µs.
/// Uses its own AVAudioEngine so the camera's AVCaptureSession stays video-only.
/// All control calls run on `queue`; `onPacket` is called on the real-time audio thread.
final class AudioCapture: @unchecked Sendable {
    private let queue = DispatchQueue(label: "iphonecam.audio")
    private var engine: AVAudioEngine?
    private var voiceProcessing = false
    private var wanted = false
    private var running = false
    private var observers: [NSObjectProtocol] = []

    // Touched only on the audio render thread once running; buffers are allocated in start(), not per callback.
    private static let maxFrames = 8192
    private var chunker = PCMChunker()
    private var converter: AVAudioConverter?
    private var inBuffer: AVAudioPCMBuffer?
    private var outBuffer: AVAudioPCMBuffer?
    private let mono = UnsafeMutablePointer<Float>.allocate(capacity: AudioCapture.maxFrames)
    private var samples: [Int16] = []
    private let testTone = Atomic<Bool>(false)

    deinit { mono.deallocate() }

    /// (ptsUs, s16le mono PCM of exactly 480 frames)
    var onPacket: @Sendable (Int64, Data) -> Void = { _, _ in }
    var onChannels: @Sendable (Int) -> Void = { _ in }

    func setRunning(_ on: Bool) {
        queue.async {
            self.wanted = on
            if !on { self.stop(); return }
            // Already "running" but the engine died (interruption that never ended): start over.
            if self.running && self.engine?.isRunning != true { self.stop() }
            self.start()
        }
    }

    func setVoiceProcessing(_ on: Bool) {
        queue.async {
            guard on != self.voiceProcessing else { return }
            self.voiceProcessing = on
            if self.running { self.stop(); self.start() }
        }
    }

    /// Test pattern: replace the mic with a 1 kHz beep for the first 50 ms of every host-clock second.
    func setTestTone(_ on: Bool) { testTone.store(on, ordering: .relaxed) }

    private func start() {
        guard !running else { return }
        let session = AVAudioSession.sharedInstance()
        do {
            try session.setCategory(.playAndRecord, mode: voiceProcessing ? .voiceChat : .default, options: [.mixWithOthers])
            try session.setPreferredSampleRate(48_000)
            try session.setPreferredIOBufferDuration(0.005)
            try session.setActive(true)
        } catch {
            return
        }
        let engine = AVAudioEngine()
        let input = engine.inputNode
        if voiceProcessing {
            try? input.setVoiceProcessingEnabled(true)
            // Voice processing runs input and output together, so give the output side a (silent) graph.
            engine.mainMixerNode.outputVolume = 0
        }
        let format = input.outputFormat(forBus: 0)
        guard format.sampleRate > 0, format.channelCount > 0 else { return }
        prepareConversion(from: format.sampleRate)
        chunker = PCMChunker()
        samples.reserveCapacity(Self.maxFrames)
        let sink = AVAudioSinkNode { [unowned self] timestamp, frames, list in
            self.render(timestamp.pointee, frames: Int(frames), list: list)
            return noErr
        }
        engine.attach(sink)
        engine.connect(input, to: sink, format: format)
        do {
            try engine.start()
        } catch {
            return
        }
        self.engine = engine
        running = true
        onChannels(1)
        // A call, Siri, a route change or a media-server reset stops the engine: start it again.
        let nc = NotificationCenter.default
        observers = [
            nc.addObserver(forName: .AVAudioEngineConfigurationChange, object: engine, queue: nil) { [weak self] _ in
                self?.restart()
            },
            nc.addObserver(forName: AVAudioSession.interruptionNotification, object: session, queue: nil) { [weak self] n in
                let type = (n.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt).flatMap(AVAudioSession.InterruptionType.init)
                if type == .ended { self?.restart() }
            },
            nc.addObserver(forName: AVAudioSession.mediaServicesWereResetNotification, object: session, queue: nil) {
                [weak self] _ in self?.restart()
            },
        ]
    }

    private func stop() {
        guard running else { return }
        observers.forEach(NotificationCenter.default.removeObserver)
        observers = []
        engine?.stop()
        engine = nil
        running = false
        try? AVAudioSession.sharedInstance().setActive(false, options: .notifyOthersOnDeactivation)
    }

    /// Stop and start again while wanted; retry every second until it comes back (e.g. a call is still ringing).
    private func restart() {
        queue.async {
            guard self.wanted else { return }
            self.stop()
            self.start()
            if !self.running { self.queue.asyncAfter(deadline: .now() + 1) { self.restart() } }
        }
    }

    private func prepareConversion(from rate: Double) {
        guard rate != Double(PCM.sampleRate),
              let src = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: rate, channels: 1, interleaved: false),
              let dst = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: Double(PCM.sampleRate), channels: 1,
                                      interleaved: false) else {
            converter = nil
            return
        }
        converter = AVAudioConverter(from: src, to: dst)
        inBuffer = AVAudioPCMBuffer(pcmFormat: src, frameCapacity: AVAudioFrameCount(Self.maxFrames))
        outBuffer = AVAudioPCMBuffer(pcmFormat: dst, frameCapacity: AVAudioFrameCount(Self.maxFrames))
    }

    // MARK: Render thread

    private func render(_ ts: AudioTimeStamp, frames: Int, list: UnsafePointer<AudioBufferList>) {
        guard frames > 0, ts.mFlags.contains(.hostTimeValid) else { return }
        let ptsUs = HostClock.us(CMClockMakeHostTimeFromSystemUnits(ts.mHostTime))
        let buffers = UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: list))
        guard let first = buffers.first, let raw = first.mData else { return }
        // Non-interleaved float: channel 0 is the first buffer. (Interleaved: every Nth sample.)
        let channels = Int(first.mNumberChannels)
        let src = raw.assumingMemoryBound(to: Float.self)
        var n = min(frames, Self.maxFrames)
        for i in 0..<n { mono[i] = src[i * channels] }
        var out = UnsafePointer(mono)

        if let converter, let inBuffer, let outBuffer {
            inBuffer.frameLength = AVAudioFrameCount(n)
            inBuffer.floatChannelData![0].update(from: mono, count: n)
            outBuffer.frameLength = 0
            var fed = false
            _ = converter.convert(to: outBuffer, error: nil) { _, status in
                if fed { status.pointee = .noDataNow; return nil }
                fed = true
                status.pointee = .haveData
                return inBuffer
            }
            n = Int(outBuffer.frameLength)
            out = UnsafePointer(outBuffer.floatChannelData![0])
        }

        samples.removeAll(keepingCapacity: true)
        for i in 0..<n { samples.append(Int16((min(max(out[i], -1), 1) * 32767).rounded())) } // = PCM.s16
        if testTone.load(ordering: .relaxed) { Self.beep(&samples, ptsUs: ptsUs) }
        // ponytail: one Data per 10 ms packet plus the queue hops in onPacket still allocate on this thread;
        // a lock-free ring drained by the audio queue removes that if glitches ever show up.
        for packet in chunker.push(samples, ptsUs: ptsUs) { onPacket(packet.ptsUs, packet.pcm) }
    }

    /// 1 kHz at half scale while (host time mod 1 s) < 50 ms, silence otherwise.
    private static func beep(_ s: inout [Int16], ptsUs: Int64) {
        for i in s.indices {
            let t = ptsUs + Int64(i) * 1_000_000 / Int64(PCM.sampleRate)
            let inSecond = t % 1_000_000
            s[i] = inSecond < 50_000 ? Int16(16383 * sin(2 * Double.pi * 1000 * Double(inSecond) / 1_000_000)) : 0
        }
    }
}
