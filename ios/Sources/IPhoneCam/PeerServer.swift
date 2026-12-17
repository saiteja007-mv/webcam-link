import Foundation
import IPhoneCamCore
import Network

/// What the server tells the app (delivered on the server queue; the app hops to main).
enum PeerEvent: Sendable {
    case session(SessionInfo?)
    case pairRequest(pcName: String, code: String)
    case pairEnded
    case control(ControlCommand)
    case notice(String)
    case listening(Bool)
    case advertised(Bool)
}

struct SessionInfo: Equatable, Sendable {
    var pcId: String
    var pcName: String
    var usb: Bool
}

/// TCP server on 41890 with Bonjour, one session at a time, handshake and pairing per PROTOCOL.md §4,
/// encrypted session with liveness (§5) and a send queue that drops video before it blocks capture.
/// Everything runs on `queue`.
final class PeerServer: @unchecked Sendable {
    static let port: UInt16 = 41890
    static let serviceType = "_iphonecam._tcp"

    private let queue = DispatchQueue(label: "iphonecam.net")
    private let identity: Identity
    private let store: StateStore
    private var listener: NWListener?
    private var phoneName: String
    private var session: Session?
    /// Every open connection, kept alive here until it closes; `session` is the one that owns the phone.
    private var pending: [ObjectIdentifier: Session] = [:]
    /// The connection whose pairing code is on screen.
    fileprivate var pairingSession: Session?
    /// §7: audio goes to the PC only while it asked for it (demand or mic), not for a phone-side recording.
    private var audioWanted = false

    /// Set once before `start()`.
    var onEvent: @Sendable (PeerEvent) -> Void = { _ in }
    var onNeedKeyframe: @Sendable () -> Void = {}

    init(identity: Identity, store: StateStore, phoneName: String) {
        self.identity = identity
        self.store = store
        self.phoneName = phoneName
        store.observe { [weak self] _ in
            guard let self else { return }
            self.queue.async { self.session?.stateChanged() }
        }
    }

    func start() { queue.async { self.startListener() } }

    func setPhoneName(_ name: String) {
        queue.async {
            self.phoneName = name
            self.listener?.service = self.service()
        }
    }

    func answerPairing(_ ok: Bool) { queue.async { self.pairingSession?.answerPairing(ok) } }

    func disconnect() { queue.async { self.session?.close(notice: nil) } }

    // MARK: Media (called from the capture / audio queues; never blocks)

    func sendVideo(_ payload: Data, key: Bool) { queue.async { self.session?.sendVideo(payload, key: key) } }
    func sendAudio(_ payload: Data) { queue.async { if self.audioWanted { self.session?.sendAudio(payload) } } }
    func setAudioWanted(_ on: Bool) { queue.async { self.audioWanted = on } }

    // MARK: Listener

    private func service() -> NWListener.Service {
        let txt = NWTXTRecord(["v": "1", "id": identity.id, "name": phoneName])
        return NWListener.Service(name: phoneName, type: Self.serviceType, domain: nil, txtRecord: txt)
    }

    private func startListener() {
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        let params = NWParameters(tls: nil, tcp: tcp)
        params.allowLocalEndpointReuse = true
        guard let l = try? NWListener(using: params, on: NWEndpoint.Port(rawValue: Self.port)!) else {
            onEvent(.notice("Could not open port \(Self.port)"))
            queue.asyncAfter(deadline: .now() + 3) { self.startListener() }
            return
        }
        l.service = service()
        l.stateUpdateHandler = { [weak self, weak l] state in
            guard let self else { return }
            switch state {
            case .ready: self.onEvent(.listening(true))
            case .failed:
                self.onEvent(.listening(false))
                self.onEvent(.advertised(false))
                l?.cancel()
                if self.listener === l { self.listener = nil }
                self.queue.asyncAfter(deadline: .now() + 2) { if self.listener == nil { self.startListener() } }
            default: break
            }
        }
        // Fires once Bonjour has registered the service (needs Local Network permission); Wi-Fi discovery depends on it.
        l.serviceRegistrationUpdateHandler = { [weak self] change in
            switch change {
            case .add: self?.onEvent(.advertised(true))
            case .remove: self?.onEvent(.advertised(false))
            @unknown default: break
            }
        }
        l.newConnectionHandler = { [weak self] conn in self?.accept(conn) }
        l.start(queue: queue)
        listener = l
    }

    private func accept(_ conn: NWConnection) {
        // Every connection reads its HelloPc first; `claim` then decides who owns the phone.
        let s = Session(conn: conn, server: self)
        pending[ObjectIdentifier(s)] = s
        s.start()
    }

    /// At HelloPc: a free phone is claimed at once. The PC that already holds it may run a second handshake
    /// (USB replugged, Wi-Fi dropped) that takes over only once it proves the key (`promote`), so a replayed
    /// pcId/pub can't kick the real PC off. Any other PC is busy.
    fileprivate func admit(_ s: Session, pcId: String) -> Bool {
        guard let current = session, current !== s else { session = s; return true }
        return current.pcId == pcId
    }

    /// `s` opened its first encrypted frame: it owns the phone now (a dead old session is closed).
    fileprivate func promote(_ s: Session) -> Bool {
        if let current = session, current !== s {
            guard current.pcId == s.pcId else { return false }
            session = s
            current.close(notice: nil)
        }
        session = s
        return true
    }

    fileprivate func ended(_ s: Session) {
        pending[ObjectIdentifier(s)] = nil
        if pairingSession === s { pairingSession = nil }
        guard session === s else { return }
        session = nil
        onEvent(.session(nil))
    }

    fileprivate var context: (identity: Identity, phoneName: String, store: StateStore) { (identity, phoneName, store) }
}

/// One PC connection: handshake → (pairing) → encrypted session.
private final class Session: @unchecked Sendable {
    enum Phase { case hello, begin, pairing, encrypted, closed }

    let conn: NWConnection
    weak var server: PeerServer?
    let queue: DispatchQueue
    var parser = FrameParser()
    var phase = Phase.hello

    var hello: HelloPc?
    var pcId: String? { hello?.pcId }
    var pcPub = Data()
    var nonceC = Data()
    let nonceP = randomBytes(16)
    var crypto: SessionCrypto?
    var openedAny = false
    var usb = false

    // Pairing
    var pairCode = ""
    var weConfirmed = false
    var theyConfirmed = false

    // Liveness and State
    var lastRecv = Date()
    var lastStateSent = Date.distantPast
    var stateScheduled = false
    var ticker: DispatchSourceTimer?

    // Send queue
    var videoInFlight = 0
    var videoBytesInFlight = 0
    var audioInFlight = 0
    var waitingForKey = false

    init(conn: NWConnection, server: PeerServer) {
        self.conn = conn
        self.server = server
        queue = server.queueForSession
    }

    func start() {
        usb = Self.isLoopback(conn.endpoint)
        conn.stateUpdateHandler = { [weak self] state in
            switch state {
            case .failed, .cancelled: self?.close(notice: nil)
            default: break
            }
        }
        conn.start(queue: queue)
        // §4: the whole handshake (not pairing, which has its own 60 s clock from Begin) must finish in 10 s.
        queue.asyncAfter(deadline: .now() + 10) { [weak self] in
            guard let self, self.phase == .hello || self.phase == .begin else { return }
            self.fail("protocol", "Handshake timed out")
        }
        receive()
    }

    static func isLoopback(_ endpoint: NWEndpoint) -> Bool {
        guard case let .hostPort(host, _) = endpoint else { return false }
        switch host {
        case let .ipv4(a): return a.isLoopback
        case let .ipv6(a): return a.isLoopback || (a.asIPv4?.isLoopback ?? false)
        case let .name(n, _): return n == "localhost" || n == "127.0.0.1" || n == "::1"
        @unknown default: return false
        }
    }

    // MARK: Receive

    private func receive() {
        conn.receive(minimumIncompleteLength: 1, maximumLength: 1 << 20) { [weak self] data, _, done, error in
            guard let self, self.phase != .closed else { return }
            if let data, !data.isEmpty {
                do {
                    for body in try self.parser.append(data) {
                        self.handle(body)
                        if self.phase == .closed { return }
                    }
                } catch {
                    self.fail("protocol", "Frame too large")
                    return
                }
            }
            if done || error != nil { self.close(notice: nil) } else { self.receive() }
        }
    }

    private func handle(_ body: Data) {
        lastRecv = Date()
        if phase == .encrypted { handleSealed(body); return }
        guard let plain = try? Frame.decodePlain(body), let type = MsgType(rawValue: plain.type) else {
            fail("protocol", "Unexpected frame")
            return
        }
        if type == .error {
            let e = try? JSON.decode(ErrorMsg.self, plain.payload)
            close(notice: e.map { "PC: \($0.text ?? $0.code)" })
            return
        }
        switch (phase, type) {
        case (.hello, .helloPc): onHello(plain.payload)
        case (.begin, .begin): onBegin(plain.payload)
        case (.pairing, .pairConfirm): onPairConfirm(plain.payload)
        default: fail("protocol", "Unexpected message \(plain.type)")
        }
    }

    private func onHello(_ payload: Data) {
        guard let server, let h = try? JSON.decode(HelloPc.self, payload) else { fail("protocol", "Bad HelloPc"); return }
        guard h.v == 1 else { fail("version", "This phone speaks protocol v1"); return }
        guard let pub = Data(base64Encoded: h.pub), pub.count == 65, Identity.deviceId(pub) == h.pcId,
              let nc = Data(base64Encoded: h.nonce), nc.count == 16 else {
            fail("identity", "pcId does not match pub")
            return
        }
        guard server.admit(self, pcId: h.pcId) else { fail("busy", "This phone is in use by another PC."); return }
        hello = h
        pcPub = pub
        nonceC = nc
        let ctx = server.context
        let reply = HelloPhone(phoneId: ctx.identity.id, phoneName: ctx.phoneName, model: AppInfo.model,
                               appVersion: AppInfo.version, nonce: nonceP.base64EncodedString(),
                               pub: ctx.identity.publicX963.base64EncodedString(),
                               paired: KeyStore.pairedPC(h.pcId) != nil)
        sendPlain(.helloPhone, reply)
        // §4 step 3: nothing more from the phone until Begin.
        phase = .begin
    }

    private func onBegin(_ payload: Data) {
        guard let server, let hello, let begin = try? JSON.decode(Begin.self, payload) else {
            fail("protocol", "Bad Begin")
            return
        }
        switch begin.mode {
        case .resume:
            guard let pc = KeyStore.pairedPC(hello.pcId) else {
                fail("identity", "This phone has no pairing with this PC")
                return
            }
            if pc.name != hello.pcName { KeyStore.save(PairedPC(id: pc.id, name: hello.pcName, key: pc.key)) }
            goEncrypted(pairKey: pc.key)
        case .pair:
            pairCode = Pairing.code(phonePub: server.context.identity.publicX963, pcPub: pcPub)
            phase = .pairing
            server.pairingSession = self
            server.onEvent(.pairRequest(pcName: hello.pcName, code: pairCode))
            queue.asyncAfter(deadline: .now() + 60) { [weak self] in
                guard let self, self.phase == .pairing else { return }
                self.fail("pair_rejected", "No answer within 60 s")
            }
        }
    }

    private func onPairConfirm(_ payload: Data) {
        guard let c = try? JSON.decode(PairConfirm.self, payload) else { fail("protocol", "Bad PairConfirm"); return }
        guard c.ok else { fail("pair_rejected", "Pairing was cancelled on the PC"); return }
        theyConfirmed = true
        finishPairingIfReady()
    }

    func answerPairing(_ ok: Bool) {
        guard phase == .pairing, !weConfirmed else { return }
        sendPlain(.pairConfirm, PairConfirm(ok: ok))
        guard ok else { fail("pair_rejected", "Pairing was cancelled on the phone"); return }
        weConfirmed = true
        finishPairingIfReady()
    }

    private func finishPairingIfReady() {
        guard weConfirmed, theyConfirmed, let server, let hello else { return }
        guard let z = try? server.context.identity.agree(pcPub) else { fail("identity", "Bad PC key"); return }
        let key = Pairing.pairKey(z: z, phonePub: server.context.identity.publicX963, pcPub: pcPub)
        if !KeyStore.save(PairedPC(id: hello.pcId, name: hello.pcName, key: key)) {
            server.onEvent(.notice("Could not save the pairing; this PC will ask to pair again next time"))
        }
        server.onEvent(.pairEnded)
        goEncrypted(pairKey: key)
    }

    private func goEncrypted(pairKey: Data) {
        guard hello != nil else { return }
        crypto = SessionCrypto(pairKey: pairKey, nonceC: nonceC, nonceP: nonceP, isPC: false)
        phase = .encrypted
        lastRecv = Date()
        sendState() // §4: the phone's first encrypted frame is a State.
        let t = DispatchSource.makeTimerSource(queue: queue)
        t.schedule(deadline: .now() + 0.5, repeating: 0.5)
        t.setEventHandler { [weak self] in self?.tick() }
        t.resume()
        ticker = t
    }

    private func handleSealed(_ body: Data) {
        guard var c = crypto else { return }
        let opened: (type: UInt8, payload: Data)
        do {
            opened = try c.open(body)
            crypto = c
        } catch {
            close(notice: openedAny ? "Connection error (bad frame)" : "Pairing no longer valid. Pair again from the PC.")
            return
        }
        if !openedAny {
            openedAny = true
            guard let server, let hello, server.promote(self) else {
                fail("busy", "This phone is in use by another PC.")
                return
            }
            server.onEvent(.session(SessionInfo(pcId: hello.pcId, pcName: hello.pcName, usb: usb)))
        }
        switch MsgType(rawValue: opened.type) {
        case .ping:
            if let p = try? JSON.decode(Ping.self, opened.payload) {
                sendSealed(.pong, (try? JSON.encode(Pong(t: p.t, phoneT: HostClock.nowUs()))) ?? Data())
            }
        case .control:
            if let cmd = try? ControlCommand.decode(opened.payload) { server?.onEvent(.control(cmd)) }
        case .error:
            let e = try? JSON.decode(ErrorMsg.self, opened.payload)
            close(notice: e.map { "PC: \($0.text ?? $0.code)" })
        default: break // receivers ignore unknown types
        }
    }

    private func tick() {
        guard phase == .encrypted else { return }
        if Date().timeIntervalSince(lastRecv) > 3 { close(notice: "The PC stopped answering"); return }
        if Date().timeIntervalSince(lastStateSent) >= 2 { sendState() }
    }

    // MARK: State (§9): every 2 s and on change, at most 5 a second

    func stateChanged() {
        guard phase == .encrypted, !stateScheduled else { return }
        let wait = max(0, 0.2 - Date().timeIntervalSince(lastStateSent))
        stateScheduled = true
        queue.asyncAfter(deadline: .now() + wait) { [weak self] in
            self?.stateScheduled = false
            self?.sendState()
        }
    }

    private func sendState() {
        guard phase == .encrypted, let server, let json = try? JSON.encode(server.context.store.snapshot) else { return }
        lastStateSent = Date()
        sendSealed(.state, json)
    }

    // MARK: Media with backpressure

    func sendVideo(_ payload: Data, key: Bool) {
        guard phase == .encrypted else { return }
        let congested = videoInFlight >= 3 || videoBytesInFlight > 1_500_000
        if !key && (congested || waitingForKey) {
            if !waitingForKey { waitingForKey = true; server?.onNeedKeyframe() }
            return
        }
        if key && videoBytesInFlight > 8_000_000 { server?.onNeedKeyframe(); return }
        if key { waitingForKey = false }
        videoInFlight += 1
        videoBytesInFlight += payload.count
        let size = payload.count
        sendSealed(.video, payload) { [weak self] in
            self?.videoInFlight -= 1
            self?.videoBytesInFlight -= size
        }
    }

    func sendAudio(_ payload: Data) {
        guard phase == .encrypted, audioInFlight < 50 else { return } // > 500 ms behind: drop
        audioInFlight += 1
        sendSealed(.audio, payload) { [weak self] in self?.audioInFlight -= 1 }
    }

    // MARK: Send / close

    private func sendPlain<T: Encodable>(_ type: MsgType, _ msg: T) {
        guard let json = try? JSON.encode(msg) else { return }
        conn.send(content: Frame.encodePlain(type, json), completion: .contentProcessed { _ in })
    }

    private func sendSealed(_ type: MsgType, _ payload: Data, done: (@Sendable () -> Void)? = nil) {
        guard var c = crypto, let frame = try? c.seal(type, payload) else { done?(); return }
        crypto = c
        conn.send(content: frame, completion: .contentProcessed { _ in done?() })
    }

    /// Sends Error{code} (plaintext before keys, sealed after) and closes.
    private func fail(_ code: String, _ text: String) {
        guard phase != .closed else { return }
        let err = ErrorMsg(code: code, text: text)
        if phase == .encrypted, let json = try? JSON.encode(err) {
            sendSealed(.error, json)
        } else {
            sendPlain(.error, err)
        }
        close(notice: code == "pair_rejected" ? "Pairing cancelled" : text)
    }

    func close(notice: String?) {
        guard phase != .closed else { return }
        let wasPairing = phase == .pairing
        phase = .closed
        ticker?.cancel()
        ticker = nil
        // Let queued frames (an Error) go out, then cut.
        conn.send(content: nil, contentContext: .finalMessage, isComplete: true, completion: .contentProcessed { [conn] _ in
            conn.cancel()
        })
        queue.asyncAfter(deadline: .now() + 1) { [conn] in conn.cancel() }
        if wasPairing { server?.onEvent(.pairEnded) }
        if let notice { server?.onEvent(.notice(notice)) }
        server?.ended(self)
    }
}

extension PeerServer {
    fileprivate var queueForSession: DispatchQueue { queue }
}
