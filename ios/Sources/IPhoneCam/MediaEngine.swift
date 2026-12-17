import AVFoundation
import IPhoneCamCore
import UIKit

/// Camera capture, effects, encoding, recording and the test pattern. Every piece of state lives on `queue`,
/// which is also the capture delegate queue. Public methods hop onto it and never block the caller.
final class MediaEngine: NSObject, AVCaptureVideoDataOutputSampleBufferDelegate, @unchecked Sendable {
    let session = AVCaptureSession()
    let audio = AudioCapture()
    private let queue = DispatchQueue(label: "iphonecam.capture", qos: .userInteractive)
    private let output = AVCaptureVideoDataOutput()
    private let store: StateStore
    private let encoder = VideoEncoder()
    private let recorder = Recorder()
    private let pattern = TestPattern()
    private var blurFx: BlurEffect?

    // Wanted settings (kept across lens switches and restarts)
    private var lens = LensID.wide
    private var wanted = VideoFormat.hd1080p60
    private var orientation = OrientationMode.auto
    private var mirror = false
    private var stabilization = false
    private var zoom = 1.0
    private var torchOn = false
    private var torchLevel = 1.0
    private var blur = 0.0
    private var bitrateOverride = 0.0
    private var focusMode = "auto", exposureMode = "auto", wbMode = "auto"

    // Running state
    private var device: AVCaptureDevice?
    private var input: AVCaptureDeviceInput?
    private var active: VideoFormat?
    private var baseAngle: CGFloat = 0
    private var rotation: AVCaptureDevice.RotationCoordinator?
    private var rotationWatch: NSKeyValueObservation?
    private var cameraWanted = false
    private var streaming = false
    private var testPattern = false
    private var thermal = ThermalState.nominal
    private var lastStepDown = Date.distantPast
    private var seriousRecheck = false
    private var testTimer: DispatchSourceTimer?
    private var liveTimer: DispatchSourceTimer?
    private var pendingRecord: RecordCodec?
    private var recordStart: Date?
    private var frameSize = (w: 0, h: 0)

    var onVideo: @Sendable (Data, Bool) -> Void = { _, _ in } { didSet { encoder.onPayload = onVideo } }
    var onNotice: @Sendable (String) -> Void = { _ in }

    init(store: StateStore) {
        self.store = store
        super.init()
        session.automaticallyConfiguresApplicationAudioSession = false
        let nc = NotificationCenter.default
        nc.addObserver(forName: AVCaptureSession.runtimeErrorNotification, object: session, queue: nil) { [weak self] _ in
            guard let self else { return }
            self.queue.asyncAfter(deadline: .now() + 0.5) { self.updateRunning() }
        }
        nc.addObserver(forName: AVCaptureSession.interruptionEndedNotification, object: session, queue: nil) { [weak self] _ in
            guard let self else { return }
            self.queue.async { self.updateRunning() }
        }
        queue.async { self.publishLenses() }
    }

    // MARK: Public (any thread)

    func setCamera(_ on: Bool) { queue.async { self.cameraWanted = on; self.updateRunning() } }
    func setStreaming(_ on: Bool) {
        queue.async {
            guard on != self.streaming else { return }
            self.streaming = on
            if on { self.encoder.forceKeyframe() } else { self.encoder.invalidate() }
            self.updateRunning()
        }
    }
    func setTestPattern(_ on: Bool) {
        audio.setTestTone(on)
        queue.async { self.testPattern = on; self.encoder.forceKeyframe(); self.updateRunning() }
    }
    func setThermal(_ t: ThermalState) { queue.async { self.thermalChanged(t) } }
    func requestKeyframe() { queue.async { self.encoder.forceKeyframe() } }
    func apply(_ cmd: ControlCommand) { queue.async { self.applyNow(cmd); self.publish() } }

    func setRecording(_ on: Bool, codec: RecordCodec?) {
        queue.async {
            if on {
                guard !self.recorder.isRecording, self.pendingRecord == nil else { return }
                self.pendingRecord = codec ?? .hevc // starts with the next frame, once its size is known
            } else {
                self.pendingRecord = nil
                self.finishRecording()
            }
            self.updateRunning()
            self.publish()
        }
    }

    /// Phone tap-to-focus: a point already in device coordinates (from the preview layer).
    func focusAndExpose(devicePoint p: CGPoint) {
        queue.async {
            self.setFocus(.init(mode: .point), point: p)
            self.setExposure(.init(mode: .point), point: p)
            self.publish()
        }
    }

    // MARK: Run / stop

    private func updateRunning() {
        let critical = thermal == .critical
        let runCamera = cameraWanted && !testPattern && !critical
        if runCamera && !session.isRunning {
            if device == nil { selectLens() }
            session.startRunning()
            applyTorch()
        } else if !runCamera && session.isRunning {
            session.stopRunning()
        }
        let runPattern = testPattern && !critical && (streaming || recorder.isRecording || pendingRecord != nil)
        if runPattern && testTimer == nil { startTestTimer() }
        if !runPattern, let t = testTimer { t.cancel(); testTimer = nil }
        let live = runCamera || recorder.isRecording
        if live && liveTimer == nil {
            let t = DispatchSource.makeTimerSource(queue: queue)
            t.schedule(deadline: .now() + 1, repeating: 1)
            t.setEventHandler { [weak self] in self?.publish() }
            t.resume()
            liveTimer = t
        } else if !live, let t = liveTimer {
            t.cancel()
            liveTimer = nil
        }
        publish()
    }

    // MARK: Frames

    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer, from connection: AVCaptureConnection) {
        guard !testPattern, let buffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }
        process(buffer, pts: CMSampleBufferGetPresentationTimeStamp(sampleBuffer), effects: true)
    }

    private func process(_ buffer: CVPixelBuffer, pts: CMTime, effects: Bool) {
        var frame = buffer
        if effects && blur > 0 {
            if blurFx == nil { blurFx = BlurEffect() }
            frame = blurFx!.apply(buffer, amount: blur, time: pts.seconds)
        }
        let size = (w: CVPixelBufferGetWidth(frame), h: CVPixelBufferGetHeight(frame))
        if size != frameSize {
            frameSize = size
            store.update { $0.sentSize = .init(w: size.w, h: size.h) }
        }
        if let codec = pendingRecord {
            pendingRecord = nil
            let fps = active?.fps ?? wanted.fps
            recorder.start(codec: codec, w: size.w, h: size.h, fps: fps, tenBitHLG: false)
            if recorder.isRecording { recordStart = Date() } else { onNotice("Could not start recording") }
            updateRunning()
        }
        if streaming { encoder.encode(frame, pts: pts) }
        if recorder.isRecording { recorder.appendVideo(frame, pts: pts) }
    }

    /// One 480-frame mic packet, for the recording (the stream gets it straight from AudioCapture).
    func recordAudio(ptsUs: Int64, pcm: Data) {
        queue.async { if self.recorder.isRecording { self.recorder.appendAudio(ptsUs: ptsUs, pcm: pcm) } }
    }

    private func finishRecording() {
        guard recorder.isRecording else { return }
        recordStart = nil
        let notice = onNotice
        recorder.stop { error in notice(error ?? "Saved to Photos") }
    }

    private func startTestTimer() {
        let fps = active?.fps ?? wanted.fps
        let t = DispatchSource.makeTimerSource(flags: .strict, queue: queue)
        t.schedule(deadline: .now(), repeating: .nanoseconds(1_000_000_000 / fps), leeway: .milliseconds(1))
        t.setEventHandler { [weak self] in
            guard let self else { return }
            var f = self.active ?? self.wanted
            if f.w > 1920 { f = VideoFormat(w: 1920, h: 1080, fps: f.fps) } // drawing 4K on the CPU is too slow
            let portrait = self.orientation == .portrait
            let now = HostClock.nowUs()
            guard let frame = self.pattern.frame(w: portrait ? f.h : f.w, h: portrait ? f.w : f.h, ptsUs: now,
                                                 frameUs: Int64(1_000_000 / fps)) else { return }
            self.process(frame, pts: HostClock.time(now), effects: false)
        }
        t.resume()
        testTimer = t
    }

    // MARK: Lens and format

    private static func find(_ id: LensID) -> AVCaptureDevice? {
        switch id {
        case .ultra: AVCaptureDevice.default(.builtInUltraWideCamera, for: .video, position: .back)
        case .wide: AVCaptureDevice.default(.builtInWideAngleCamera, for: .video, position: .back)
        case .tele: AVCaptureDevice.default(.builtInTelephotoCamera, for: .video, position: .back)
        case .front: AVCaptureDevice.default(.builtInWideAngleCamera, for: .video, position: .front)
        }
    }

    /// Switches to `lens`; false (and the old camera kept) when it can't be opened.
    @discardableResult
    private func selectLens() -> Bool {
        guard let dev = Self.find(lens) ?? Self.find(.wide), let newInput = try? AVCaptureDeviceInput(device: dev) else {
            onNotice("No camera available")
            return false
        }
        session.beginConfiguration()
        if let input { session.removeInput(input) }
        if session.canSetSessionPreset(.inputPriority) { session.sessionPreset = .inputPriority }
        guard session.canAddInput(newInput) else {
            if let input, session.canAddInput(input) { session.addInput(input) } // keep the old camera
            session.commitConfiguration()
            onNotice("Could not switch camera")
            return false
        }
        session.addInput(newInput)
        if !session.outputs.contains(output) {
            output.videoSettings = [kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange]
            output.alwaysDiscardsLateVideoFrames = true
            output.setSampleBufferDelegate(self, queue: queue)
            if session.canAddOutput(output) { session.addOutput(output) }
        }
        input = newInput
        device = dev
        lens = Self.find(lens) == nil ? .wide : lens
        baseAngle = output.connection(with: .video)?.videoRotationAngle ?? 0
        applyFormat()
        setupRotation() // before applyConnection, so .auto follows the new device
        applyConnection()
        session.commitConfiguration()
        zoom = max(zoom, Double(dev.minAvailableVideoZoomFactor))
        setZoom()
        focusMode = "auto"; exposureMode = "auto"; wbMode = "auto"
        if session.isRunning { applyTorch() }
        encoder.forceKeyframe()
        publishLenses()
        return true
    }

    private func candidates(_ dev: AVCaptureDevice) -> [(AVCaptureDevice.Format, FormatCandidate)] {
        dev.formats.compactMap { f in
            guard CMFormatDescriptionGetMediaSubType(f.formatDescription) == kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
            else { return nil }
            let d = CMVideoFormatDescriptionGetDimensions(f.formatDescription)
            let maxFps = f.videoSupportedFrameRateRanges.map(\.maxFrameRate).max() ?? 0
            return (f, FormatCandidate(w: Int(d.width), h: Int(d.height), maxFps: maxFps))
        }
    }

    /// Wanted format, stepped down while the phone is hot (§9: never steps up by itself).
    private var effectiveWanted: VideoFormat {
        thermal == .serious ? ThermalPolicy.next(wanted, thermal: .serious) ?? wanted : wanted
    }

    private func applyFormat(_ format: VideoFormat? = nil) {
        guard let dev = device else { return }
        let target = format ?? effectiveWanted
        let list = candidates(dev)
        guard let i = FormatChooser.choose(target, from: list.map(\.1)) else { return }
        let (f, c) = list[i]
        let fps = min(target.fps, Int((c.maxFps + 0.5).rounded(.down))) // 59.9999 is 60
        do {
            try dev.lockForConfiguration()
            dev.activeFormat = f
            // A duration outside the format's ranges throws an ObjC exception, so stay inside one.
            var duration = CMTime(value: 1, timescale: CMTimeScale(max(1, fps)))
            let ranges = f.videoSupportedFrameRateRanges
            if !ranges.contains(where: { CMTimeCompare(duration, $0.minFrameDuration) >= 0
                                         && CMTimeCompare(duration, $0.maxFrameDuration) <= 0 }) {
                duration = ranges.max { $0.maxFrameRate < $1.maxFrameRate }?.minFrameDuration ?? duration
            }
            dev.activeVideoMinFrameDuration = duration
            dev.activeVideoMaxFrameDuration = duration
            dev.unlockForConfiguration()
        } catch {
            return
        }
        active = VideoFormat(w: c.w, h: c.h, fps: fps)
        configureEncoder()
        setZoom()
        encoder.forceKeyframe()
    }

    private func configureEncoder() {
        let f = active ?? wanted
        let cfg = EncoderConfig.forFormat(w: f.w, h: f.h, fps: f.fps, overrideMbps: bitrateOverride)
        encoder.configure(fps: f.fps, bitrate: cfg.bitrate, keyframeInterval: cfg.keyframeInterval)
    }

    private func thermalChanged(_ t: ThermalState) {
        let previous = thermal
        thermal = t
        let current = active ?? wanted
        switch t {
        case .critical:
            store.update { $0.stepDown = .init(from: current, to: nil, reason: "thermal critical") }
        case .serious:
            // Step once on entering serious, then again every 2 minutes while it stays serious.
            if previous != .serious || Date().timeIntervalSince(lastStepDown) > 120 {
                if let next = ThermalPolicy.next(current, thermal: .serious), next != current {
                    lastStepDown = Date()
                    session.beginConfiguration()
                    applyFormat(next)
                    session.commitConfiguration()
                    store.update { $0.stepDown = .init(from: current, to: next, reason: "thermal serious") }
                }
            }
            if !seriousRecheck {
                seriousRecheck = true
                queue.asyncAfter(deadline: .now() + 121) { [weak self] in
                    self?.seriousRecheck = false
                    if self?.thermal == .serious { self?.thermalChanged(.serious) }
                }
            }
        case .nominal, .fair:
            break
        }
        updateRunning()
    }

    // MARK: Connection: rotation, mirror, stabilization

    private func setupRotation() {
        rotationWatch = nil
        rotation = nil
        guard orientation == .auto, let device else { return }
        let r = AVCaptureDevice.RotationCoordinator(device: device, previewLayer: nil)
        rotation = r
        rotationWatch = r.observe(\.videoRotationAngleForHorizonLevelCapture, options: [.initial, .new]) { [weak self] _, _ in
            guard let self else { return }
            self.queue.async { self.applyConnection() }
        }
    }

    private func applyConnection() {
        guard let c = output.connection(with: .video) else { return }
        let angle: CGFloat = switch orientation {
        case .landscape: baseAngle
        case .landscapeFlipped: baseAngle + 180
        case .portrait: baseAngle + 90
        case .auto: rotation?.videoRotationAngleForHorizonLevelCapture ?? baseAngle
        }
        let a = angle.truncatingRemainder(dividingBy: 360)
        if c.videoRotationAngle != a, c.isVideoRotationAngleSupported(a) {
            c.videoRotationAngle = a
            encoder.forceKeyframe()
        }
        if c.isVideoMirroringSupported {
            c.automaticallyAdjustsVideoMirroring = false
            c.isVideoMirrored = mirror
        }
        if c.isVideoStabilizationSupported {
            c.preferredVideoStabilizationMode = stabilization ? .standard : .off
        }
    }

    // MARK: Controls (§8)

    private func applyNow(_ cmd: ControlCommand) {
        switch cmd {
        case let .format(f):
            wanted = f
            store.update { $0.stepDown = nil }
            session.beginConfiguration()
            applyFormat()
            session.commitConfiguration()
        case let .lens(id):
            guard id != lens || device == nil else { return }
            let old = lens
            lens = id
            if device == nil { publishLenses() } else if !selectLens() { lens = old; publishLenses() }
        case let .zoom(z):
            zoom = z
            setZoom()
        case let .focus(f):
            setFocus(f, point: f.x.flatMap { x in f.y.map { pictureToDevice(x, $0) } })
        case let .exposure(e):
            setExposure(e, point: e.x.flatMap { x in e.y.map { pictureToDevice(x, $0) } })
        case let .whiteBalance(mode, kelvin):
            setWhiteBalance(mode: mode, kelvin: kelvin)
        case let .stabilization(on):
            stabilization = on
            applyConnection()
        case let .torch(on, level):
            torchOn = on
            if let level { torchLevel = min(1, max(0.01, level)) }
            applyTorch()
        case let .mirror(on):
            mirror = on
            applyConnection()
            encoder.forceKeyframe()
        case let .orientation(mode):
            orientation = mode
            setupRotation()
            applyConnection()
        case let .bitrate(mbps):
            bitrateOverride = mbps
            configureEncoder()
        case .keyframe:
            encoder.forceKeyframe()
        case let .effect(b):
            blur = b
            if b == 0 { blurFx = nil }
        default:
            break // handled by AppModel
        }
    }

    /// PC picture coordinates (0–1, as sent) → capture device coordinates (sensor orientation, unmirrored).
    private func pictureToDevice(_ x: Double, _ y: Double) -> CGPoint {
        let c = output.connection(with: .video)
        let angle = Int(c?.videoRotationAngle ?? 0)
        let p = SensorPoint.fromPicture(x: x, y: y, rotation: ((angle % 360) + 360) % 360, mirrored: c?.isVideoMirrored ?? false)
        return CGPoint(x: p.x, y: p.y)
    }

    private func configure(_ body: (AVCaptureDevice) throws -> Void) {
        guard let device else { return }
        do {
            try device.lockForConfiguration()
            defer { device.unlockForConfiguration() }
            try body(device)
        } catch {}
    }

    private func setZoom() {
        configure { d in
            d.videoZoomFactor = CGFloat(min(max(zoom, Double(d.minAvailableVideoZoomFactor)),
                                            Double(min(d.maxAvailableVideoZoomFactor, 10))))
        }
    }

    private func applyTorch() {
        configure { d in
            guard d.hasTorch, d.isTorchAvailable else { return }
            if torchOn {
                try d.setTorchModeOn(level: Float(min(torchLevel, Double(AVCaptureDevice.maxAvailableTorchLevel))))
            } else {
                d.torchMode = .off
            }
        }
    }

    private func setFocus(_ f: ControlCommand.Focus, point: CGPoint? = nil) {
        configure { d in
            switch f.mode {
            case .auto:
                if d.isFocusPointOfInterestSupported { d.focusPointOfInterest = CGPoint(x: 0.5, y: 0.5) }
                if d.isFocusModeSupported(.continuousAutoFocus) { d.focusMode = .continuousAutoFocus }
            case .locked:
                if d.isFocusModeSupported(.locked) { d.focusMode = .locked }
            case .manual:
                guard d.isLockingFocusWithCustomLensPositionSupported else { return }
                d.setFocusModeLocked(lensPosition: Float(min(1, max(0, f.position ?? Double(d.lensPosition)))))
            case .point:
                guard let point, d.isFocusPointOfInterestSupported else { return }
                d.focusPointOfInterest = point
                if d.isFocusModeSupported(.continuousAutoFocus) { d.focusMode = .continuousAutoFocus }
            case nil:
                return
            }
            if let m = f.mode { focusMode = m.rawValue }
        }
    }

    private func setExposure(_ e: ControlCommand.Exposure, point: CGPoint? = nil) {
        configure { d in
            switch e.mode {
            case .auto:
                if d.isExposurePointOfInterestSupported { d.exposurePointOfInterest = CGPoint(x: 0.5, y: 0.5) }
                if d.isExposureModeSupported(.continuousAutoExposure) { d.exposureMode = .continuousAutoExposure }
            case .locked:
                if d.isExposureModeSupported(.locked) { d.exposureMode = .locked }
            case .manual:
                guard d.isExposureModeSupported(.custom) else { return }
                let fmt = d.activeFormat
                let iso = Float(e.iso ?? Double(d.iso))
                let shutter = e.shutterUs.map { CMTime(value: Int64($0), timescale: 1_000_000) } ?? d.exposureDuration
                let clampedShutter = CMTimeClampToRange(shutter, range: CMTimeRange(start: fmt.minExposureDuration,
                                                                                    end: fmt.maxExposureDuration))
                d.setExposureModeCustom(duration: clampedShutter, iso: min(max(iso, fmt.minISO), fmt.maxISO))
            case .point:
                guard let point, d.isExposurePointOfInterestSupported else { return }
                d.exposurePointOfInterest = point
                if d.isExposureModeSupported(.continuousAutoExposure) { d.exposureMode = .continuousAutoExposure }
            case nil:
                break
            }
            if let bias = e.bias {
                d.setExposureTargetBias(Float(min(max(bias, Double(d.minExposureTargetBias)), Double(d.maxExposureTargetBias))))
            }
            if let m = e.mode { exposureMode = m.rawValue }
        }
    }

    private func setWhiteBalance(mode: ControlMode?, kelvin: Double?) {
        configure { d in
            switch mode {
            case .auto:
                if d.isWhiteBalanceModeSupported(.continuousAutoWhiteBalance) { d.whiteBalanceMode = .continuousAutoWhiteBalance }
            case .locked:
                if d.isWhiteBalanceModeSupported(.locked) { d.whiteBalanceMode = .locked }
            case .manual:
                guard let kelvin, d.isLockingWhiteBalanceWithCustomDeviceGainsSupported else { return }
                let tt = AVCaptureDevice.WhiteBalanceTemperatureAndTintValues(temperature: Float(kelvin), tint: 0)
                var g = d.deviceWhiteBalanceGains(for: tt)
                let maxGain = d.maxWhiteBalanceGain
                g.redGain = min(max(g.redGain, 1), maxGain)
                g.greenGain = min(max(g.greenGain, 1), maxGain)
                g.blueGain = min(max(g.blueGain, 1), maxGain)
                d.setWhiteBalanceModeLocked(with: g)
            case .point, nil:
                return
            }
            if let mode { wbMode = mode.rawValue }
        }
    }

    // MARK: State (§9)

    private func publishLenses() {
        let names: [LensID: String] = [.ultra: "Ultra Wide", .wide: "Wide", .tele: "Telephoto", .front: "Front"]
        let lenses = LensID.allCases.compactMap { id -> PhoneState.Lens? in
            guard let d = Self.find(id) else { return nil }
            return .init(id: id.rawValue, name: names[id]!, minZoom: Double(d.minAvailableVideoZoomFactor),
                         maxZoom: Double(min(d.maxAvailableVideoZoomFactor, 10)))
        }
        let formats = (device ?? Self.find(lens)).map { FormatChooser.supported(candidates($0).map(\.1)) }
        store.update {
            $0.lenses = lenses
            $0.activeLens = lens.rawValue
            $0.formats = formats ?? VideoFormat.offered
        }
        publish()
    }

    private func publish() {
        let f = active ?? wanted
        let cfg = EncoderConfig.forFormat(w: f.w, h: f.h, fps: f.fps, overrideMbps: bitrateOverride)
        let d = device
        let running = session.isRunning || testTimer != nil
        let recording = recorder.isRecording || pendingRecord != nil
        let seconds = recordStart.map { Int(Date().timeIntervalSince($0)) } ?? 0
        let note = recorder.note
        let codec = recorder.codec
        store.update { s in
            s.streaming = streaming && running
            s.codec = encoder.hevc ? "hevc" : "h264"
            s.activeLens = lens.rawValue
            s.activeFormat = f
            s.bitrateMbps = Double(cfg.bitrate) / 1_000_000
            s.stabilization = stabilization
            s.mirror = mirror
            s.orientation = orientation.rawValue
            s.effect = .init(blur: blur)
            s.recording = .init(on: recording, codec: codec.rawValue, seconds: seconds, note: note)
            guard let d else { return }
            s.zoom = Double(d.videoZoomFactor)
            s.torch = .init(on: d.torchMode == .on, available: d.hasTorch && d.isTorchAvailable)
            s.focus = .init(mode: focusMode, position: Double(d.lensPosition))
            var e = PhoneState.Exposure(mode: exposureMode)
            e.bias = Double(d.exposureTargetBias)
            e.iso = Double(d.iso).rounded()
            e.shutterUs = (d.exposureDuration.seconds * 1_000_000).rounded()
            e.minIso = Double(d.activeFormat.minISO)
            e.maxIso = Double(d.activeFormat.maxISO)
            e.minShutterUs = (d.activeFormat.minExposureDuration.seconds * 1_000_000).rounded()
            e.maxShutterUs = (d.activeFormat.maxExposureDuration.seconds * 1_000_000).rounded()
            e.minBias = Double(d.minExposureTargetBias)
            e.maxBias = Double(d.maxExposureTargetBias)
            s.exposure = e
            // temperatureAndTintValues throws an ObjC exception for gains outside 1...max (e.g. before the first frame).
            let g = d.deviceWhiteBalanceGains, maxGain = d.maxWhiteBalanceGain
            var kelvin: Double?
            if [g.redGain, g.greenGain, g.blueGain].allSatisfy({ $0 >= 1 && $0 <= maxGain }) {
                kelvin = Double(d.temperatureAndTintValues(for: g).temperature).rounded()
            }
            s.whiteBalance = .init(mode: wbMode, kelvin: kelvin)
        }
    }
}
