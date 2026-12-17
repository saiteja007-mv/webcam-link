package com.saiteja.webcamlink

import android.Manifest
import android.app.Application
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.os.BatteryManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.provider.Settings
import android.view.OrientationEventListener
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.core.content.ContextCompat
import com.saiteja.webcamlink.media.AudioCapture
import com.saiteja.webcamlink.media.CameraEngine
import com.saiteja.webcamlink.net.Advertiser
import com.saiteja.webcamlink.net.PeerEvent
import com.saiteja.webcamlink.net.PeerServer
import com.saiteja.webcamlink.net.SessionInfo
import com.saiteja.webcamlink.proto.AudioPayload
import com.saiteja.webcamlink.proto.ControlCommand
import com.saiteja.webcamlink.proto.PhoneState
import com.saiteja.webcamlink.proto.ThermalPolicy
import com.saiteja.webcamlink.proto.ThermalState
import java.net.Inet4Address
import java.net.NetworkInterface
import kotlin.math.roundToInt

class App : Application() {
    val core by lazy { Core(this) }
}

val Context.core: Core get() = (applicationContext as App).core

data class PairRequest(val pcName: String, val code: String, val deadlineMs: Long)

/**
 * Decides what runs: the camera runs only while the PC wants video (demand) or the user previews on the phone; audio
 * only while the PC wants it (§7). Bridges PC commands, the phone UI and device care (thermal, battery, orientation).
 * UI state is Compose state, written on the main thread only.
 */
class Core(private val app: Context) {
    val store = StateStore()
    val keys = KeyStoreFile(app)
    private val prefs = app.getSharedPreferences("settings", Context.MODE_PRIVATE)
    private val main = Handler(Looper.getMainLooper())
    val engine = CameraEngine(app, store)
    private val advertiser = Advertiser(app)
    private val audio: AudioCapture
    val server: PeerServer
    private var started = false

    var session by mutableStateOf<SessionInfo?>(null); private set
    var listening by mutableStateOf(false); private set
    var advertised by mutableStateOf(false); private set
    var pairing by mutableStateOf<PairRequest?>(null); private set
    var notice by mutableStateOf<String?>(null); private set
    var pairedPcs by mutableStateOf(listOf<PairedPc>()); private set
    var addresses by mutableStateOf(listOf<String>()); private set
    var state by mutableStateOf(PhoneState()); private set
    var demand by mutableStateOf(false); private set
    var micOn by mutableStateOf(false); private set
    var thermal by mutableStateOf(ThermalState.nominal); private set
    var hasCamera by mutableStateOf(false); private set
    var hasMic by mutableStateOf(false); private set
    var localPreview by mutableStateOf(false)
        private set

    var phoneName by mutableStateOf(prefs.getString("phoneName", null) ?: defaultName())
        private set
    var screenDim by mutableStateOf(prefs.getBoolean("screenDim", true))
        private set
    var voiceProcessing by mutableStateOf(prefs.getBoolean("voiceProcessing", false))
        private set

    /** Called on main after anything the foreground notification shows changed. */
    var onStatus: (() -> Unit)? = null

    val live: Boolean get() = session != null && demand && thermal != ThermalState.critical
    val cameraRunning: Boolean get() = (live || localPreview) && thermal != ThermalState.critical && hasCamera
    val appVersion: String = app.packageManager.getPackageInfo(app.packageName, 0).versionName ?: "0"

    init {
        audio = AudioCapture(
            onPacket = { pts, pcm -> server.sendAudio(AudioPayload.build(pts, 1, pcm)) },
            onNotice = { t -> main.post { show(t) } },
        )
        server = PeerServer(keys, store, phoneName, "${Build.MANUFACTURER} ${Build.MODEL}", appVersion)
        engine.onVideo = { payload, key -> server.sendVideo(payload, key) }
        engine.onNotice = { t -> main.post { show(t) } }
        server.onNeedKeyframe = { engine.requestKeyframe() }
        server.onEvent = { e -> main.post { handle(e) } }
        store.observe { s -> main.post { state = s } }
        advertiser.onChange = { on -> main.post { advertised = on } }
        audio.setVoiceProcessing(voiceProcessing)
        store.update {
            it.copy(appVersion = appVersion, voiceProcessing = voiceProcessing, mic = PhoneState.Mic(1), paused = false)
        }
        refreshPermissions()
    }

    // ---- lifecycle (the foreground service starts and stops this)

    fun start() {
        if (started) return
        started = true
        pairedPcs = keys.pairedPcs()
        server.start()
        advertiser.register(phoneName, keys.identity.id)
        val pm = app.getSystemService(PowerManager::class.java)
        pm.addThermalStatusListener(ContextCompat.getMainExecutor(app), thermalListener)
        thermalChanged(pm.currentThermalStatus)
        ContextCompat.registerReceiver(app, battery, IntentFilter(Intent.ACTION_BATTERY_CHANGED), ContextCompat.RECEIVER_EXPORTED) // protected system broadcast; NOT_EXPORTED drops it on API 33
        if (orientation.canDetectOrientation()) orientation.enable()
        main.post(refresher)
    }

    fun stop() {
        if (!started) return
        started = false
        server.stop()
        advertiser.unregister()
        app.getSystemService(PowerManager::class.java).removeThermalStatusListener(thermalListener)
        runCatching { app.unregisterReceiver(battery) }
        orientation.disable()
        main.removeCallbacks(refresher)
        session = null; demand = false; micOn = false; localPreview = false; listening = false
        update()
    }

    fun refreshPermissions() {
        hasCamera = granted(Manifest.permission.CAMERA)
        hasMic = granted(Manifest.permission.RECORD_AUDIO)
        update()
    }

    private fun granted(p: String) = ContextCompat.checkSelfPermission(app, p) == PackageManager.PERMISSION_GRANTED

    // ---- server events

    private fun handle(e: PeerEvent) {
        when (e) {
            is PeerEvent.Session -> {
                // A new session starts with nothing wanted: the PC sends demand/mic/format per session.
                session = e.info
                demand = false
                micOn = false
            }
            is PeerEvent.PairRequest -> pairing = PairRequest(e.pcName, e.code, System.currentTimeMillis() + 60_000)
            PeerEvent.PairEnded -> { pairing = null; pairedPcs = keys.pairedPcs() }
            is PeerEvent.Control -> apply(e.cmd)
            is PeerEvent.Notice -> show(e.text)
            is PeerEvent.Listening -> listening = e.on
        }
        update()
    }

    /** A command from the PC or the phone UI. */
    fun apply(cmd: ControlCommand) {
        when (cmd) {
            is ControlCommand.Demand -> demand = cmd.on
            is ControlCommand.Mic -> micOn = cmd.on
            is ControlCommand.VoiceProcessing -> changeVoiceProcessing(cmd.on)
            is ControlCommand.ScreenDim -> changeScreenDim(cmd.on)
            is ControlCommand.Unknown -> {}
            else -> engine.apply(cmd)
        }
        update()
    }

    fun answerPairing(ok: Boolean) {
        server.answerPairing(ok)
        pairing = null
    }

    fun forget(pc: PairedPc) {
        keys.forget(pc.id)
        pairedPcs = keys.pairedPcs()
        if (session?.pcId == pc.id) server.disconnect()
    }

    fun setPreview(on: Boolean) { localPreview = on; update() }

    fun changePhoneName(name: String) {
        phoneName = name
        prefs.edit().putString("phoneName", name).apply()
        server.setPhoneName(name)
        if (started) advertiser.register(name.ifBlank { defaultName() }, keys.identity.id)
    }

    fun changeScreenDim(on: Boolean) { screenDim = on; prefs.edit().putBoolean("screenDim", on).apply() }

    fun changeVoiceProcessing(on: Boolean) {
        voiceProcessing = on
        prefs.edit().putBoolean("voiceProcessing", on).apply()
        audio.setVoiceProcessing(on)
        store.update { it.copy(voiceProcessing = on) }
    }

    fun show(text: String) {
        notice = text
        main.postDelayed({ if (notice == text) notice = null }, 4000)
    }

    // ---- what runs

    private fun update() {
        engine.setCamera(cameraRunning)
        engine.setStreaming(live)
        val pcWantsAudio = session != null && (demand || micOn) && hasMic
        server.setAudioWanted(pcWantsAudio) // §7: audio only while the PC asked for it
        audio.setRunning(pcWantsAudio)
        onStatus?.invoke()
    }

    // ---- device care

    private val thermalListener = PowerManager.OnThermalStatusChangedListener { thermalChanged(it) }

    private fun thermalChanged(status: Int) {
        val t = ThermalPolicy.fromAndroid(status)
        thermal = t
        store.update { it.copy(thermal = t.name, paused = t == ThermalState.critical) }
        engine.setThermal(t)
        update()
    }

    private val battery = object : BroadcastReceiver() {
        override fun onReceive(c: Context, i: Intent) {
            val level = i.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
            val scale = i.getIntExtra(BatteryManager.EXTRA_SCALE, -1)
            val status = i.getIntExtra(BatteryManager.EXTRA_STATUS, -1)
            store.update {
                it.copy(
                    battery = if (level >= 0 && scale > 0) (level * 100.0 / scale).roundToInt() / 100.0 else null,
                    charging = status == BatteryManager.BATTERY_STATUS_CHARGING || status == BatteryManager.BATTERY_STATUS_FULL,
                )
            }
        }
    }

    /** Physical device turn (clockwise degrees from portrait), for orientation "auto"; 20° hysteresis. */
    private val orientation = object : OrientationEventListener(app) {
        var current = -1
        override fun onOrientationChanged(o: Int) {
            if (o == ORIENTATION_UNKNOWN) return
            val near = ((o + 45) / 90 * 90) % 360
            val diff = minOf((o - near + 360) % 360, (near - o + 360) % 360)
            if (near != current && diff < 25) { current = near; engine.setDeviceDegrees(near) }
        }
    }

    private val refresher = object : Runnable {
        override fun run() {
            addresses = ipv4Addresses()
            main.postDelayed(this, 5000)
        }
    }

    private fun ipv4Addresses(): List<String> = runCatching {
        NetworkInterface.getNetworkInterfaces().toList().filter { it.isUp && !it.isLoopback }
            .flatMap { it.inetAddresses.toList() }.filterIsInstance<Inet4Address>().map { it.hostAddress ?: "" }
    }.getOrDefault(emptyList())

    private fun defaultName(): String =
        Settings.Global.getString(app.contentResolver, Settings.Global.DEVICE_NAME)?.takeIf { it.isNotBlank() } ?: Build.MODEL
}
