import AVFoundation
import IPhoneCamCore
import Observation
import UIKit

struct PairRequest: Identifiable, Equatable {
    let id = UUID()
    var pcName: String
    var code: String
    var deadline: Date
}

/// Decides what runs: the camera runs only while the PC wants video (demand), or the user records or previews on
/// the phone, and only in the foreground. Bridges PC commands, the phone UI and device care.
@MainActor @Observable
final class AppModel {
    @ObservationIgnored let store: StateStore
    @ObservationIgnored let engine: MediaEngine
    @ObservationIgnored let server: PeerServer
    @ObservationIgnored let dimmer = ScreenDimmer()
    @ObservationIgnored let rotator = InterfaceRotator()
    @ObservationIgnored private let defaults = UserDefaults.standard

    var state = PhoneState()
    var session: SessionInfo?
    var listening = false
    var advertised = false
    var pairing: PairRequest?
    var notice: String?
    var pairedPCs: [PairedPC] = []
    var addresses: [String] = []

    var demand = false
    var micOn = false
    var recording = false
    var recordStarted: Date?
    var localPreview = false { didSet { update() } }
    var lens = LensID.wide
    var zoom = 1.0
    var blurOn = false
    var torchOn = false
    var orientation = OrientationMode.auto
    var thermal = ThermalState.nominal
    private(set) var foreground = true
    @ObservationIgnored private var started = false

    var phoneName: String { didSet { defaults.set(phoneName, forKey: "phoneName"); server.setPhoneName(phoneName) } }
    var screenDim: Bool { didSet { defaults.set(screenDim, forKey: "screenDim"); dimmer.enabled = screenDim } }
    var voiceProcessing: Bool {
        didSet {
            defaults.set(voiceProcessing, forKey: "voiceProcessing")
            engine.audio.setVoiceProcessing(voiceProcessing)
            store.update { [voiceProcessing] in $0.voiceProcessing = voiceProcessing }
        }
    }
    var testPattern: Bool {
        didSet { defaults.set(testPattern, forKey: "testPattern"); engine.setTestPattern(testPattern); update() }
    }

    var cameraRunning: Bool { cameraWanted }
    var live: Bool { session != nil && demand && foreground && thermal != .critical }

    private var cameraWanted: Bool {
        (live || recording || localPreview) && foreground && thermal != .critical && !testPattern
    }

    init() {
        let d = UserDefaults.standard
        let name = d.string(forKey: "phoneName") ?? "iPhone"
        phoneName = name
        screenDim = d.object(forKey: "screenDim") as? Bool ?? true
        voiceProcessing = d.bool(forKey: "voiceProcessing")
        testPattern = d.bool(forKey: "testPattern")
        let store = StateStore()
        self.store = store
        engine = MediaEngine(store: store)
        server = PeerServer(identity: KeyStore.identity, store: store, phoneName: name)
        wire()
    }

    private func wire() {
        let server = server, engine = engine
        engine.onVideo = { payload, key in server.sendVideo(payload, key: key) }
        engine.audio.onPacket = { pts, pcm in
            server.sendAudio(AudioPayload.build(ptsUs: pts, channels: 1, pcm: pcm))
            engine.recordAudio(ptsUs: pts, pcm: pcm)
        }
        engine.audio.onChannels = { [store] n in store.update { $0.mic = .init(channels: n) } }
        // DispatchQueue.main keeps server events in order (a session's start before its first Control command).
        engine.onNotice = { [weak self] text in
            DispatchQueue.main.async { [weak self] in MainActor.assumeIsolated { self?.show(text) } }
        }
        server.onNeedKeyframe = { engine.requestKeyframe() }
        server.onEvent = { [weak self] event in
            DispatchQueue.main.async { [weak self] in MainActor.assumeIsolated { self?.handle(event) } }
        }
        store.observe { [weak self] s in
            DispatchQueue.main.async { [weak self] in MainActor.assumeIsolated { self?.state = s } }
        }

        store.update { [voiceProcessing] in
            $0.appVersion = AppInfo.version
            $0.voiceProcessing = voiceProcessing
            $0.mic = .init(channels: 1)
            $0.paused = false
        }
        engine.audio.setVoiceProcessing(voiceProcessing)
        engine.setTestPattern(testPattern)
        dimmer.enabled = screenDim
        pairedPCs = KeyStore.pairedPCs()

        let nc = NotificationCenter.default
        nc.addObserver(forName: ProcessInfo.thermalStateDidChangeNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.thermalChanged() }
        }
        UIDevice.current.isBatteryMonitoringEnabled = true
        for name in [UIDevice.batteryLevelDidChangeNotification, UIDevice.batteryStateDidChangeNotification] {
            nc.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated { self?.batteryChanged() }
            }
        }
        batteryChanged()
        thermalChanged()
    }

    func start() async {
        if !started {
            started = true
            server.start()
            rotator.start()
            _ = await AVCaptureDevice.requestAccess(for: .video)
            _ = await AVAudioApplication.requestRecordPermission()
        }
        while !Task.isCancelled {
            addresses = AppInfo.addresses()
            try? await Task.sleep(for: .seconds(5))
        }
    }

    // MARK: Server events

    private func handle(_ event: PeerEvent) {
        switch event {
        case let .session(info):
            // A new session starts with nothing wanted: the PC sends demand/mic/format per session.
            session = info
            demand = false
            micOn = false
            update()
        case let .pairRequest(pcName, code):
            pairing = PairRequest(pcName: pcName, code: code, deadline: Date().addingTimeInterval(60))
        case .pairEnded:
            pairing = nil
            pairedPCs = KeyStore.pairedPCs()
        case let .control(cmd):
            apply(cmd)
        case let .notice(text):
            show(text)
        case let .listening(on):
            listening = on
        case let .advertised(on):
            advertised = on
        }
    }

    /// A command from the PC or the phone UI.
    func apply(_ cmd: ControlCommand) {
        switch cmd {
        case let .demand(on): demand = on
        case let .mic(on): micOn = on
        case let .voiceProcessing(on): voiceProcessing = on
        case let .screenDim(on): screenDim = on
        case let .record(on, codec): setRecording(on, codec: codec)
        case let .lens(id): lens = id; engine.apply(cmd)
        case let .zoom(z): zoom = z; engine.apply(cmd)
        case let .effect(b): blurOn = b > 0; engine.apply(cmd)
        case let .torch(on, _): torchOn = on; engine.apply(cmd)
        case let .orientation(m): orientation = m; engine.apply(cmd)
        case .unknown: break
        default: engine.apply(cmd)
        }
        update()
    }

    func answerPairing(_ ok: Bool) {
        server.answerPairing(ok)
        pairing = nil
    }

    func setRecording(_ on: Bool, codec: RecordCodec? = nil) {
        guard on != recording else { return }
        recording = on
        recordStarted = on ? Date() : nil
        // Start the camera first so the recorder gets frames.
        update()
        engine.setRecording(on, codec: codec)
    }

    func forget(_ pc: PairedPC) {
        KeyStore.forget(pc.id)
        pairedPCs = KeyStore.pairedPCs()
        if session?.pcId == pc.id { server.disconnect() }
    }

    func focus(devicePoint: CGPoint) { engine.focusAndExpose(devicePoint: devicePoint) }

    func show(_ text: String) {
        notice = text
        Task {
            try? await Task.sleep(for: .seconds(4))
            if notice == text { notice = nil }
        }
    }

    // MARK: What runs

    private func update() {
        engine.setCamera(cameraWanted)
        engine.setStreaming(live)
        let pcWantsAudio = session != nil && (demand || micOn) && foreground
        server.setAudioWanted(pcWantsAudio) // a phone-side recording alone must not stream audio (§7)
        engine.audio.setRunning(pcWantsAudio || (recording && foreground))
        UIApplication.shared.isIdleTimerDisabled = foreground
    }

    func scene(active: Bool) {
        guard active != foreground else { return }
        foreground = active
        if !active {
            // §9: tell the PC before iOS suspends us, then let go of the camera.
            let task = UIApplication.shared.beginBackgroundTask(withName: "pause")
            store.update { $0.paused = true }
            dimmer.restore()
            update()
            Task {
                try? await Task.sleep(for: .seconds(2))
                UIApplication.shared.endBackgroundTask(task)
            }
        } else {
            store.update { [thermal] in $0.paused = thermal == .critical }
            dimmer.touched()
            update()
        }
    }

    private func thermalChanged() {
        let t: ThermalState = switch ProcessInfo.processInfo.thermalState {
        case .nominal: .nominal
        case .fair: .fair
        case .serious: .serious
        case .critical: .critical
        @unknown default: .serious
        }
        thermal = t
        store.update { [foreground] in
            $0.thermal = t
            $0.paused = t == .critical || !foreground
        }
        engine.setThermal(t)
        update()
    }

    private func batteryChanged() {
        let d = UIDevice.current
        store.update {
            $0.battery = d.batteryLevel >= 0 ? (Double(d.batteryLevel) * 100).rounded() / 100 : nil
            $0.charging = d.batteryState == .charging || d.batteryState == .full
        }
    }
}
