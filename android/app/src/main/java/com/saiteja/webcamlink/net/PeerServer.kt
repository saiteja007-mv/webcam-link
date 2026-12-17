package com.saiteja.webcamlink.net

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.util.Base64
import android.util.Log
import com.saiteja.webcamlink.KeyStoreFile
import com.saiteja.webcamlink.PairedPc
import com.saiteja.webcamlink.StateStore
import com.saiteja.webcamlink.proto.Begin
import com.saiteja.webcamlink.proto.ControlCommand
import com.saiteja.webcamlink.proto.ErrorMsg
import com.saiteja.webcamlink.proto.Frame
import com.saiteja.webcamlink.proto.FrameParser
import com.saiteja.webcamlink.proto.HelloPc
import com.saiteja.webcamlink.proto.HelloPhone
import com.saiteja.webcamlink.proto.Identity
import com.saiteja.webcamlink.proto.MsgType
import com.saiteja.webcamlink.proto.PairConfirm
import com.saiteja.webcamlink.proto.Pairing
import com.saiteja.webcamlink.proto.Ping
import com.saiteja.webcamlink.proto.Pong
import com.saiteja.webcamlink.proto.ProtoJson
import com.saiteja.webcamlink.proto.SessionCrypto
import com.saiteja.webcamlink.proto.Wire
import java.io.IOException
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.SecureRandom
import java.util.concurrent.Executors
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

/** What the server tells the app (from the net thread; the app hops to main). */
sealed interface PeerEvent {
    data class Session(val info: SessionInfo?) : PeerEvent
    data class PairRequest(val pcName: String, val code: String) : PeerEvent
    data object PairEnded : PeerEvent
    data class Control(val cmd: ControlCommand) : PeerEvent
    data class Notice(val text: String) : PeerEvent
    data class Listening(val on: Boolean) : PeerEvent
}

data class SessionInfo(val pcId: String, val pcName: String, val usb: Boolean)

/**
 * TCP server on 41890 (all interfaces, so `adb forward` connections from 127.0.0.1 count as USB), one session at a
 * time, handshake and pairing per PROTOCOL.md §4, encrypted session with liveness (§5) and a send queue that drops
 * video before it blocks capture. All logic runs on the single "net" thread, like the iOS server's queue.
 */
class PeerServer(
    private val keys: KeyStoreFile,
    private val store: StateStore,
    @Volatile private var phoneName: String,
    private val model: String,
    private val appVersion: String,
) {
    private val net = Executors.newSingleThreadScheduledExecutor { Thread(it, "net") }
    private val identity: Identity get() = keys.identity
    private var listener: ServerSocket? = null
    private var stopped = false
    private var session: Session? = null
    private var pairingSession: Session? = null
    private var audioWanted = false

    @Volatile var onEvent: (PeerEvent) -> Unit = {}
    @Volatile var onNeedKeyframe: () -> Unit = {}

    init {
        store.observe { net.execute { session?.stateChanged() } }
    }

    fun start() = net.execute { stopped = false; listen() }
    fun stop() = net.execute {
        stopped = true
        session?.close(null)
        runCatching { listener?.close() }
        listener = null
    }
    fun setPhoneName(name: String) { phoneName = name }
    fun answerPairing(ok: Boolean) = net.execute { pairingSession?.answerPairing(ok) }
    fun disconnect() = net.execute { session?.close(null) }

    // ---- media (any thread; never blocks)

    fun sendVideo(payload: ByteArray, key: Boolean) = net.execute { session?.sendVideo(payload, key) }
    fun sendAudio(payload: ByteArray) = net.execute { if (audioWanted) session?.sendAudio(payload) }
    fun setAudioWanted(on: Boolean) = net.execute { audioWanted = on }

    // ---- listener

    private fun listen() {
        if (stopped || listener != null) return
        val s = try {
            ServerSocket().apply { reuseAddress = true; bind(InetSocketAddress(Wire.PORT), 8) }
        } catch (e: IOException) {
            onEvent(PeerEvent.Notice("Could not open port ${Wire.PORT}"))
            net.schedule({ listen() }, 3, TimeUnit.SECONDS)
            return
        }
        listener = s
        onEvent(PeerEvent.Listening(true))
        Thread({
            while (true) {
                val c = try { s.accept() } catch (e: IOException) { break }
                c.tcpNoDelay = true
                net.execute { Session(c).start() }
            }
            net.execute {
                if (listener === s) { listener = null; onEvent(PeerEvent.Listening(false)); if (!stopped) net.schedule({ listen() }, 2, TimeUnit.SECONDS) }
            }
        }, "accept").start()
    }

    /** At HelloPc: a free phone is claimed at once; the PC that holds it may take over only after proving its key. */
    private fun admit(s: Session, pcId: String): Boolean {
        val current = session
        if (current == null || current === s) { session = s; return true }
        return current.pcId == pcId
    }

    /** [s] opened its first encrypted frame: it owns the phone now (an old session of the same PC is closed). */
    private fun promote(s: Session): Boolean {
        val current = session
        if (current != null && current !== s) {
            if (current.pcId != s.pcId) return false
            session = s
            current.close(null)
        }
        session = s
        return true
    }

    private fun ended(s: Session) {
        if (pairingSession === s) pairingSession = null
        if (session !== s) return
        session = null
        onEvent(PeerEvent.Session(null))
    }

    /** One PC connection: handshake → (pairing) → encrypted session. Everything but socket IO on [net]. */
    private inner class Session(private val sock: Socket) {
        private var phase = Phase.HELLO
        private var hello: HelloPc? = null
        val pcId: String? get() = hello?.pcId
        private var pcPub = ByteArray(0)
        private var nonceC = ByteArray(0)
        private val nonceP = ByteArray(16).also { SecureRandom().nextBytes(it) }
        private var crypto: SessionCrypto? = null
        private var openedAny = false
        private val usb = sock.inetAddress.isLoopbackAddress

        private var weConfirmed = false
        private var theyConfirmed = false

        private var lastRecv = System.nanoTime()
        private var lastStateSent = 0L
        private var stateScheduled = false
        private var ticker: ScheduledFuture<*>? = null

        // Send queue (written by the writer thread in seal order).
        private val out = LinkedBlockingQueue<Out>()
        private var videoInFlight = 0
        private var videoBytesInFlight = 0
        private var audioInFlight = 0
        private var waitingForKey = false

        fun start() {
            Thread(::writeLoop, "net-write").start()
            Thread(::readLoop, "net-read").start()
            // §4: the handshake (not pairing, which has its own 60 s clock from Begin) must finish in 10 s.
            net.schedule({ if (phase == Phase.HELLO || phase == Phase.BEGIN) fail("protocol", "Handshake timed out") }, 10, TimeUnit.SECONDS)
        }

        private fun readLoop() {
            val parser = FrameParser()
            val buf = ByteArray(64 * 1024)
            try {
                val input = sock.getInputStream()
                while (true) {
                    val n = input.read(buf)
                    if (n < 0) break
                    val bodies = try { parser.append(buf, n) } catch (e: Exception) {
                        net.execute { fail("protocol", "Frame too large") }
                        return
                    }
                    for (b in bodies) net.execute { if (phase != Phase.CLOSED) handle(b) }
                }
            } catch (e: IOException) {
                // closed
            }
            net.execute { close(null) }
        }

        private fun writeLoop() {
            try {
                val os = sock.getOutputStream()
                while (true) {
                    val o = out.take()
                    if (o.bytes == null) break
                    os.write(o.bytes)
                    o.done?.let { net.execute(it) }
                }
                os.flush()
            } catch (e: Exception) {
                // closed
            } finally {
                runCatching { sock.close() }
                // Callers count frames in flight; let them settle.
                generateSequence { out.poll() }.forEach { o -> o.done?.let { net.execute(it) } }
            }
        }

        private fun handle(body: ByteArray) {
            lastRecv = System.nanoTime()
            if (phase == Phase.ENCRYPTED) { handleSealed(body); return }
            if (body.isEmpty()) { fail("protocol", "Empty frame"); return }
            val type = body[0].toInt() and 0xFF
            val payload = body.copyOfRange(1, body.size)
            if (type == MsgType.ERROR) {
                val e = runCatching { ProtoJson.decode<ErrorMsg>(payload) }.getOrNull()
                close(e?.let { "PC: ${it.text ?: it.code}" })
                return
            }
            when {
                phase == Phase.HELLO && type == MsgType.HELLO_PC -> onHello(payload)
                phase == Phase.BEGIN && type == MsgType.BEGIN -> onBegin(payload)
                phase == Phase.PAIRING && type == MsgType.PAIR_CONFIRM -> onPairConfirm(payload)
                else -> fail("protocol", "Unexpected message $type")
            }
        }

        private fun onHello(payload: ByteArray) {
            val h = runCatching { ProtoJson.decode<HelloPc>(payload) }.getOrNull() ?: return fail("protocol", "Bad HelloPc")
            if (h.v != Wire.VERSION) return fail("version", "This phone speaks protocol v1")
            val pub = runCatching { Base64.decode(h.pub, Base64.DEFAULT) }.getOrNull()
            val nc = runCatching { Base64.decode(h.nonce, Base64.DEFAULT) }.getOrNull()
            if (pub == null || pub.size != 65 || Identity.deviceId(pub) != h.pcId || nc == null || nc.size != 16) {
                return fail("identity", "pcId does not match pub")
            }
            if (!admit(this, h.pcId)) return fail("busy", "This phone is in use by another PC.")
            hello = h; pcPub = pub; nonceC = nc
            val reply = HelloPhone(
                phoneId = identity.id, phoneName = phoneName, model = model, appVersion = appVersion,
                nonce = b64(nonceP), pub = b64(identity.publicX963), paired = keys.pairedPc(h.pcId) != null,
            )
            sendPlain(MsgType.HELLO_PHONE, ProtoJson.encode(reply))
            phase = Phase.BEGIN // §4 step 3: nothing more from the phone until Begin.
        }

        private fun onBegin(payload: ByteArray) {
            val h = hello ?: return
            val begin = runCatching { ProtoJson.decode<Begin>(payload) }.getOrNull() ?: return fail("protocol", "Bad Begin")
            when (begin.mode) {
                "resume" -> {
                    val pc = keys.pairedPc(h.pcId) ?: return fail("identity", "This phone has no pairing with this PC")
                    if (pc.name != h.pcName) keys.save(pc.copy(name = h.pcName))
                    goEncrypted(pc.key)
                }
                "pair" -> {
                    phase = Phase.PAIRING
                    pairingSession = this
                    onEvent(PeerEvent.PairRequest(h.pcName, Pairing.code(identity.publicX963, pcPub)))
                    net.schedule({ if (phase == Phase.PAIRING) fail("pair_rejected", "No answer within 60 s") }, 60, TimeUnit.SECONDS)
                }
                else -> fail("protocol", "Bad Begin mode")
            }
        }

        private fun onPairConfirm(payload: ByteArray) {
            val c = runCatching { ProtoJson.decode<PairConfirm>(payload) }.getOrNull() ?: return fail("protocol", "Bad PairConfirm")
            if (!c.ok) return fail("pair_rejected", "Pairing was cancelled on the PC")
            theyConfirmed = true
            finishPairingIfReady()
        }

        fun answerPairing(ok: Boolean) {
            if (phase != Phase.PAIRING || weConfirmed) return
            sendPlain(MsgType.PAIR_CONFIRM, ProtoJson.encode(PairConfirm(ok)))
            if (!ok) return fail("pair_rejected", "Pairing was cancelled on the phone")
            weConfirmed = true
            finishPairingIfReady()
        }

        private fun finishPairingIfReady() {
            val h = hello ?: return
            if (!weConfirmed || !theyConfirmed) return
            val z = runCatching { identity.agree(pcPub) }.getOrNull() ?: return fail("identity", "Bad PC key")
            val key = Pairing.pairKey(z, identity.publicX963, pcPub)
            if (!keys.save(PairedPc(h.pcId, h.pcName, key))) {
                onEvent(PeerEvent.Notice("Could not save the pairing; this PC will ask to pair again next time"))
            }
            onEvent(PeerEvent.PairEnded)
            goEncrypted(key)
        }

        private fun goEncrypted(pairKey: ByteArray) {
            crypto = SessionCrypto(pairKey, nonceC, nonceP, isPc = false)
            phase = Phase.ENCRYPTED
            lastRecv = System.nanoTime()
            sendState() // §4: the phone's first encrypted frame is a State.
            ticker = net.scheduleWithFixedDelay(::tick, 500, 500, TimeUnit.MILLISECONDS)
        }

        private fun handleSealed(body: ByteArray) {
            val c = crypto ?: return
            val (type, payload) = try { c.open(body) } catch (e: Exception) {
                return close(if (openedAny) "Connection error (bad frame)" else "Pairing no longer valid. Pair again from the PC.")
            }
            if (!openedAny) {
                openedAny = true
                val h = hello
                if (h == null || !promote(this)) return fail("busy", "This phone is in use by another PC.")
                onEvent(PeerEvent.Session(SessionInfo(h.pcId, h.pcName, usb)))
            }
            when (type) {
                MsgType.PING -> runCatching { ProtoJson.decode<Ping>(payload) }.getOrNull()?.let {
                    sendSealed(MsgType.PONG, ProtoJson.encode(Pong(it.t, System.nanoTime() / 1000)))
                }
                MsgType.CONTROL -> runCatching { ControlCommand.decode(payload) }.getOrNull()?.let { onEvent(PeerEvent.Control(it)) }
                MsgType.ERROR -> {
                    val e = runCatching { ProtoJson.decode<ErrorMsg>(payload) }.getOrNull()
                    close(e?.let { "PC: ${it.text ?: it.code}" })
                }
                else -> {} // receivers ignore unknown types
            }
        }

        private fun tick() {
            if (phase != Phase.ENCRYPTED) return
            val now = System.nanoTime()
            if (now - lastRecv > 3_000_000_000L) return close("The PC stopped answering")
            if (now - lastStateSent >= 2_000_000_000L) sendState()
        }

        // ---- State (§9): every 2 s and on change, at most 5 a second

        fun stateChanged() {
            if (phase != Phase.ENCRYPTED || stateScheduled) return
            val waitMs = maxOf(0L, 200 - (System.nanoTime() - lastStateSent) / 1_000_000)
            stateScheduled = true
            net.schedule({ stateScheduled = false; sendState() }, waitMs, TimeUnit.MILLISECONDS)
        }

        private fun sendState() {
            if (phase != Phase.ENCRYPTED) return
            lastStateSent = System.nanoTime()
            sendSealed(MsgType.STATE, ProtoJson.encode(store.snapshot))
        }

        // ---- media with backpressure (same limits as iOS)

        fun sendVideo(payload: ByteArray, key: Boolean) {
            if (phase != Phase.ENCRYPTED || !openedAny) return
            val congested = videoInFlight >= 3 || videoBytesInFlight > 1_500_000
            if (!key && (congested || waitingForKey)) {
                if (!waitingForKey) { waitingForKey = true; onNeedKeyframe() }
                return
            }
            if (key && videoBytesInFlight > 8_000_000) { onNeedKeyframe(); return }
            if (key) waitingForKey = false
            videoInFlight++
            videoBytesInFlight += payload.size
            val size = payload.size
            sendSealed(MsgType.VIDEO, payload) { videoInFlight--; videoBytesInFlight -= size }
        }

        fun sendAudio(payload: ByteArray) {
            if (phase != Phase.ENCRYPTED || !openedAny || audioInFlight >= 50) return // > 500 ms behind: drop
            audioInFlight++
            sendSealed(MsgType.AUDIO, payload) { audioInFlight-- }
        }

        // ---- send / close

        private fun sendPlain(type: Int, json: ByteArray) { out.put(Out(Frame.encodePlain(type, json), null)) }

        private fun sendSealed(type: Int, payload: ByteArray, done: (() -> Unit)? = null) {
            val c = crypto ?: return done?.invoke() ?: Unit
            val frame = try { c.seal(type, payload) } catch (e: Exception) { done?.invoke(); return }
            out.put(Out(frame, done))
        }

        /** Sends Error{code} (plaintext before keys, sealed after) and closes. */
        private fun fail(code: String, text: String) {
            if (phase == Phase.CLOSED) return
            val json = ProtoJson.encode(ErrorMsg(code, text))
            if (phase == Phase.ENCRYPTED) sendSealed(MsgType.ERROR, json) else sendPlain(MsgType.ERROR, json)
            // Turning away a second PC (or a PC's discovery probe) is no news for the phone user: the session goes on.
            close(when (code) { "pair_rejected" -> "Pairing cancelled"; "busy" -> null; else -> text })
        }

        fun close(notice: String?) {
            if (phase == Phase.CLOSED) return
            val wasPairing = phase == Phase.PAIRING
            phase = Phase.CLOSED
            ticker?.cancel(false)
            out.put(Out(null, null)) // queued frames (an Error) go out first, then the writer closes the socket
            net.schedule({ runCatching { sock.close() } }, 1, TimeUnit.SECONDS)
            if (wasPairing) onEvent(PeerEvent.PairEnded)
            notice?.let { onEvent(PeerEvent.Notice(it)) }
            Log.i("PeerServer", "session closed: ${notice ?: "-"}")
            ended(this)
        }
    }

    private class Out(val bytes: ByteArray?, val done: (() -> Unit)?)
    private enum class Phase { HELLO, BEGIN, PAIRING, ENCRYPTED, CLOSED }

    private fun b64(b: ByteArray) = Base64.encodeToString(b, Base64.NO_WRAP)
}

/** Bonjour/NSD advertisement with the TXT records the iOS app publishes (§1): v, id, name. */
class Advertiser(context: Context) {
    private val nsd = context.getSystemService(NsdManager::class.java)
    private var listener: NsdManager.RegistrationListener? = null
    @Volatile var registered = false
        private set
    var onChange: (Boolean) -> Unit = {}

    @Synchronized
    fun register(name: String, id: String) {
        unregister()
        val info = NsdServiceInfo().apply {
            serviceName = name
            serviceType = Wire.SERVICE_TYPE
            port = Wire.PORT
            setAttribute("v", Wire.VERSION.toString())
            setAttribute("id", id)
            setAttribute("name", name)
        }
        val l = object : NsdManager.RegistrationListener {
            override fun onServiceRegistered(i: NsdServiceInfo) { registered = true; onChange(true) }
            override fun onRegistrationFailed(i: NsdServiceInfo, error: Int) { registered = false; onChange(false); Log.w("Advertiser", "NSD failed $error") }
            override fun onServiceUnregistered(i: NsdServiceInfo) { registered = false; onChange(false) }
            override fun onUnregistrationFailed(i: NsdServiceInfo, error: Int) {}
        }
        listener = l
        runCatching { nsd.registerService(info, NsdManager.PROTOCOL_DNS_SD, l) }
    }

    @Synchronized
    fun unregister() {
        listener?.let { runCatching { nsd.unregisterService(it) } }
        listener = null
        registered = false
    }
}
