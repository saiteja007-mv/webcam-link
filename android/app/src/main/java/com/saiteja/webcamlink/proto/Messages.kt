package com.saiteja.webcamlink.proto

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.doubleOrNull
import kotlinx.serialization.json.encodeToJsonElement
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive

/** camelCase JSON; unknown keys ignored, nulls left out (§3). */
object ProtoJson {
    val json = Json { ignoreUnknownKeys = true; explicitNulls = false; encodeDefaults = true }

    inline fun <reified T> encode(value: T): ByteArray = sorted(json.encodeToJsonElement(value)).toString().toByteArray()

    inline fun <reified T> decode(bytes: ByteArray): T =
        try { json.decodeFromString<T>(bytes.decodeToString()) } catch (e: Exception) {
            throw ProtocolException("bad ${T::class.simpleName} JSON")
        }

    /** Sorted keys, like the iOS encoder, so equal values give equal bytes. */
    fun sorted(e: JsonElement): JsonElement = when (e) {
        is JsonObject -> JsonObject(e.toSortedMap().mapValues { sorted(it.value) })
        is JsonArray -> JsonArray(e.map { sorted(it) })
        else -> e
    }
}

@Serializable data class HelloPc(val v: Int, val pcId: String, val pcName: String, val nonce: String, val pub: String)

@Serializable
data class HelloPhone(
    val v: Int = Wire.VERSION, val sender: String = "android", val phoneId: String, val phoneName: String,
    val model: String, val appVersion: String, val nonce: String, val pub: String, val paired: Boolean,
)

@Serializable data class Begin(val mode: String)
@Serializable data class PairConfirm(val ok: Boolean)
@Serializable data class ErrorMsg(val code: String, val text: String? = null)
@Serializable data class Ping(val t: Long)
@Serializable data class Pong(val t: Long, val phoneT: Long)

/** A landscape capture format. */
@Serializable
data class VideoFormat(val w: Int, val h: Int, val fps: Int) {
    override fun toString() = "${h}p$fps"

    companion object {
        val HD720P30 = VideoFormat(1280, 720, 30)
        val HD1080P30 = VideoFormat(1920, 1080, 30)
        val HD1080P60 = VideoFormat(1920, 1080, 60)
        val UHD4KP30 = VideoFormat(3840, 2160, 30)
        val UHD4KP60 = VideoFormat(3840, 2160, 60)
        /** The formats the phone offers (§9), when the lens can do them. */
        val OFFERED = listOf(HD720P30, HD1080P30, HD1080P60, UHD4KP30, UHD4KP60)
    }
}

/** State, phone → PC (§9). Every key is optional; nulls are left out. */
@Serializable
data class PhoneState(
    val appVersion: String? = null,
    val streaming: Boolean? = null,
    val codec: String? = null,
    val lenses: List<Lens>? = null,
    val activeLens: String? = null,
    val formats: List<VideoFormat>? = null,
    val activeFormat: VideoFormat? = null,
    val sentSize: Size? = null,
    val bitrateMbps: Double? = null,
    val zoom: Double? = null,
    val focus: Focus? = null,
    val exposure: Exposure? = null,
    val whiteBalance: WhiteBalance? = null,
    val stabilization: Boolean? = null,
    val torch: Torch? = null,
    val mirror: Boolean? = null,
    val orientation: String? = null,
    val voiceProcessing: Boolean? = null,
    val mic: Mic? = null,
    val thermal: String? = null,
    val battery: Double? = null,
    val charging: Boolean? = null,
    val paused: Boolean? = null,
    val stepDown: StepDown? = null,
) {
    @Serializable data class Size(val w: Int, val h: Int)
    @Serializable data class Lens(val id: String, val name: String, val minZoom: Double, val maxZoom: Double)
    @Serializable data class Focus(val mode: String, val position: Double? = null)
    @Serializable
    data class Exposure(
        val mode: String, val bias: Double? = null, val iso: Double? = null, val shutterUs: Double? = null,
        val minIso: Double? = null, val maxIso: Double? = null, val minShutterUs: Double? = null,
        val maxShutterUs: Double? = null, val minBias: Double? = null, val maxBias: Double? = null,
    )
    @Serializable data class WhiteBalance(val mode: String, val kelvin: Double? = null)
    @Serializable data class Torch(val on: Boolean, val available: Boolean)
    @Serializable data class Mic(val channels: Int)
    @Serializable data class StepDown(val from: VideoFormat, val to: VideoFormat? = null, val reason: String)
}

enum class LensId { ultra, wide, tele, front }
enum class OrientationMode { landscape, landscapeFlipped, portrait, auto }
/** Focus and exposure share these; white balance has no point. */
enum class ControlMode { auto, locked, manual, point }

/** Control, PC → phone (§8). Null fields = "unchanged". */
sealed interface ControlCommand {
    data class Demand(val on: Boolean) : ControlCommand
    data class Mic(val on: Boolean) : ControlCommand
    data class Format(val format: VideoFormat) : ControlCommand
    data class Lens(val id: LensId) : ControlCommand
    data class Zoom(val factor: Double) : ControlCommand
    data class Focus(val mode: ControlMode?, val position: Double? = null, val x: Double? = null, val y: Double? = null) : ControlCommand
    data class Exposure(
        val mode: ControlMode?, val bias: Double? = null, val iso: Double? = null, val shutterUs: Double? = null,
        val x: Double? = null, val y: Double? = null,
    ) : ControlCommand
    data class WhiteBalance(val mode: ControlMode?, val kelvin: Double?) : ControlCommand
    data class Stabilization(val on: Boolean) : ControlCommand
    data class Torch(val on: Boolean, val level: Double?) : ControlCommand
    data class Mirror(val on: Boolean) : ControlCommand
    data class Orientation(val mode: OrientationMode) : ControlCommand
    /** 0 = automatic. */
    data class Bitrate(val mbps: Double) : ControlCommand
    data object Keyframe : ControlCommand
    data class VoiceProcessing(val on: Boolean) : ControlCommand
    data class ScreenDim(val on: Boolean) : ControlCommand
    /** Unknown cmd, a missing required field or an unknown value (record/effect too: not on Android): ignored. */
    data class Unknown(val cmd: String) : ControlCommand

    companion object {
        fun decode(bytes: ByteArray): ControlCommand {
            val o = try { ProtoJson.json.parseToJsonElement(bytes.decodeToString()).jsonObject } catch (e: Exception) {
                throw ProtocolException("bad Control JSON")
            }
            val cmd = (o["cmd"] as? JsonPrimitive)?.takeIf { it.isString }?.content ?: throw ProtocolException("Control without cmd")
            fun num(k: String) = (o[k] as? JsonPrimitive)?.takeIf { !it.isString }?.doubleOrNull
            fun bool(k: String) = (o[k] as? JsonPrimitive)?.takeIf { !it.isString }?.booleanOrNull
            fun str(k: String) = (o[k] as? JsonPrimitive)?.takeIf { it.isString }?.content
            val unknown = Unknown(cmd)
            val modeStr = str("mode")
            val mode = modeStr?.let { s -> ControlMode.entries.firstOrNull { it.name == s } }
            if (modeStr != null && mode == null && cmd in setOf("focus", "exposure", "whiteBalance")) return unknown
            return when (cmd) {
                "demand" -> bool("on")?.let { Demand(it) } ?: unknown
                "mic" -> bool("on")?.let { Mic(it) } ?: unknown
                "format" -> {
                    val w = num("w"); val h = num("h"); val fps = num("fps")
                    if (w == null || h == null || fps == null || w <= 0 || h <= 0 || fps <= 0) unknown
                    else Format(VideoFormat(w.toInt(), h.toInt(), Math.round(fps).toInt()))
                }
                "lens" -> str("id")?.let { s -> LensId.entries.firstOrNull { it.name == s } }?.let { Lens(it) } ?: unknown
                "zoom" -> num("factor")?.let { Zoom(it) } ?: unknown
                "focus" -> Focus(mode, num("position"), num("x"), num("y"))
                "exposure" -> Exposure(mode, num("bias"), num("iso"), num("shutterUs"), num("x"), num("y"))
                "whiteBalance" -> if (mode == ControlMode.point) unknown else WhiteBalance(mode, num("kelvin"))
                "stabilization" -> bool("on")?.let { Stabilization(it) } ?: unknown
                "torch" -> bool("on")?.let { Torch(it, num("level")) } ?: unknown
                "mirror" -> bool("on")?.let { Mirror(it) } ?: unknown
                "orientation" -> modeStr?.let { s -> OrientationMode.entries.firstOrNull { it.name == s } }?.let { Orientation(it) } ?: unknown
                "bitrate" -> num("mbps")?.let { Bitrate(maxOf(0.0, it)) } ?: unknown
                "keyframe" -> Keyframe
                "voiceProcessing" -> bool("on")?.let { VoiceProcessing(it) } ?: unknown
                "screenDim" -> bool("on")?.let { ScreenDim(it) } ?: unknown
                else -> unknown
            }
        }
    }
}
