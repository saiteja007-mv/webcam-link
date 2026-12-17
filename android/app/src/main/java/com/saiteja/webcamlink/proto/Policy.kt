package com.saiteja.webcamlink.proto

import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/** One camera size, reduced to what the choice needs. */
data class FormatCandidate(val w: Int, val h: Int, val maxFps: Double)

object FormatChooser {
    /**
     * Index of the best candidate for [wanted] (§8 "the closest it can do"), null if none. Preference: exact size,
     * then enough fps, then 16:9, then nearest pixel count; among equals the smallest sufficient max fps.
     */
    fun choose(wanted: VideoFormat, candidates: List<FormatCandidate>): Int? {
        val fps = wanted.fps.toDouble()
        val area = (wanted.w * wanted.h).toDouble()
        fun key(c: FormatCandidate): Triple<Int, Double, Double> {
            val exact = c.w == wanted.w && c.h == wanted.h
            val enough = c.maxFps >= fps - 0.5
            val wide = c.w * 9 == c.h * 16
            val rank = (if (exact) 0 else 4) + (if (enough) 0 else 2) + (if (wide) 0 else 1)
            return Triple(rank, abs((c.w * c.h).toDouble() - area), if (enough) c.maxFps else -c.maxFps)
        }
        return candidates.indices.minWithOrNull(compareBy({ key(candidates[it]).first }, { key(candidates[it]).second }, { key(candidates[it]).third }))
    }

    /** The offered formats (§9) these candidates deliver at full size and frame rate. */
    fun supported(candidates: List<FormatCandidate>): List<VideoFormat> =
        VideoFormat.OFFERED.filter { f -> candidates.any { it.w == f.w && it.h == f.h && it.maxFps >= f.fps - 0.5 } }
}

data class EncoderConfig(val bitrate: Int, val keyframeInterval: Int) {
    companion object {
        /** Bit rate per format (portrait uses the landscape row); others get about 0.12 bit per pixel per frame. */
        fun forFormat(w: Int, h: Int, fps: Int, overrideMbps: Double = 0.0): EncoderConfig {
            val long = max(w, h)
            val short = min(w, h)
            val mbps = when (Triple(long, short, fps)) {
                Triple(1280, 720, 30) -> 4.0
                Triple(1920, 1080, 30) -> 8.0
                Triple(1920, 1080, 60) -> 12.0
                Triple(3840, 2160, 30) -> 30.0
                Triple(3840, 2160, 60) -> 45.0
                else -> max(1.0, (long.toDouble() * short * fps * 0.12 / 1e6 * 2).roundToInt() / 2.0)
            }
            val bitrate = ((if (overrideMbps > 0) overrideMbps else mbps) * 1_000_000).toInt()
            return EncoderConfig(bitrate, max(1, fps * 2))
        }
    }
}

/**
 * Encoders that declare a 16×16 alignment (MediaTek) report 1920×1080 as unsupported, yet encode it (padding to 1088
 * and cropping in the SPS). A size fits when it, or its 16-aligned size, passes the capability check.
 */
object EncoderFit {
    fun sizesToCheck(w: Int, h: Int): List<Pair<Int, Int>> = listOf(w to h, (w + 15) / 16 * 16 to (h + 15) / 16 * 16).distinct()
}

/**
 * Keeps the encoder's input queue short. An encoder slower than the camera (4K on a mid-range phone) otherwise fills
 * its input queue and every frame comes out ~0.8 s late; skipping frames while [max] are still inside keeps the delay
 * at a few frames. If nothing came out for [stallMs], frames are fed anyway so the stream can never stall.
 */
class EncoderBacklog(private val max: Int = 4, private val stallMs: Long = 500) {
    private var inFlight = 0
    private var lastOutputMs = 0L

    @Synchronized fun tryQueue(nowMs: Long): Boolean {
        if (inFlight >= max && nowMs - lastOutputMs < stallMs) return false
        inFlight++
        return true
    }

    @Synchronized fun output(nowMs: Long) {
        if (inFlight > 0) inFlight--
        lastOutputMs = nowMs
    }
}

object FocusCaps {
    /** Camera2 reports a minimum focus distance of 0 for a fixed-focus lens: it has no focus control to offer (§9). */
    fun adjustable(minFocusDistance: Float?) = (minFocusDistance ?: 0f) > 0f
}

enum class ThermalState { nominal, fair, serious, critical }

/** §9 step-down, phone side. Never steps up by itself. */
object ThermalPolicy {
    /** The format to run at; null = stop the camera (critical). */
    fun next(current: VideoFormat, thermal: ThermalState): VideoFormat? = when (thermal) {
        ThermalState.nominal, ThermalState.fair -> current
        ThermalState.critical -> null
        ThermalState.serious -> when (current) {
            VideoFormat.UHD4KP60 -> VideoFormat.UHD4KP30
            VideoFormat.UHD4KP30 -> VideoFormat.HD1080P30
            VideoFormat.HD1080P60 -> VideoFormat.HD1080P30
            else -> current
        }
    }

    /**
     * PowerManager.THERMAL_STATUS_* → §9 thermal. Moderate already counts as serious so an unattended phone
     * steps down early. ponytail: thresholds are a guess per phone class; tune on the realme.
     */
    fun fromAndroid(status: Int): ThermalState = when (status) {
        0 -> ThermalState.nominal          // NONE
        1 -> ThermalState.fair             // LIGHT
        2, 3 -> ThermalState.serious       // MODERATE, SEVERE
        else -> ThermalState.critical      // CRITICAL, EMERGENCY, SHUTDOWN
    }
}

/**
 * Maps a point in the sent picture (0–1, top-left origin) to the unrotated sensor image (0–1). [rotation] is the
 * clockwise angle that turns the sensor image into the picture; the mirror is applied after it. The GL renderer
 * uses the same mapping for the picture's corners, so tap points and pixels always agree.
 */
object SensorPoint {
    fun fromPicture(x: Double, y: Double, rotation: Int, mirrored: Boolean): Pair<Double, Double> {
        val px = if (mirrored) 1 - x else x
        val py = y
        val (sx, sy) = when (((rotation % 360) + 360) % 360) {
            90 -> py to 1 - px
            180 -> 1 - px to 1 - py
            270 -> 1 - py to px
            else -> px to py
        }
        return sx.coerceIn(0.0, 1.0) to sy.coerceIn(0.0, 1.0)
    }

    /**
     * Clockwise rotation that makes the camera image upright when the device is turned [deviceDegrees] clockwise
     * from its natural portrait (OrientationEventListener convention). Same formula as CaptureRequest.JPEG_ORIENTATION.
     */
    fun uprightRotation(sensorOrientation: Int, front: Boolean, deviceDegrees: Int): Int {
        val d = if (front) -deviceDegrees else deviceDegrees
        return ((sensorOrientation + d) % 360 + 360) % 360
    }

    /** §8 orientation mode → the device turn it emulates. landscape = top of the phone to the left. */
    fun deviceDegrees(mode: OrientationMode, actual: Int): Int = when (mode) {
        OrientationMode.landscape -> 270
        OrientationMode.landscapeFlipped -> 90
        OrientationMode.portrait -> 0
        OrientationMode.auto -> actual
    }
}
