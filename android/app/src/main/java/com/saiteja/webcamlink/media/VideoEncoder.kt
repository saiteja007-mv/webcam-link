package com.saiteja.webcamlink.media

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Bundle
import android.os.Handler
import android.os.HandlerThread
import android.util.Log
import android.os.SystemClock
import android.view.Surface
import com.saiteja.webcamlink.proto.AnnexB
import com.saiteja.webcamlink.proto.EncoderBacklog
import com.saiteja.webcamlink.proto.EncoderFit
import com.saiteja.webcamlink.proto.VideoPayload

/**
 * Real-time surface-input encoder: HEVC on a hardware encoder when one can do the size, else H.264. Output is a §6
 * Video payload (Annex-B, parameter sets in front of every keyframe, pts in phone-clock µs), from the encoder thread.
 */
class VideoEncoder(
    val width: Int, val height: Int, val fps: Int, bitrate: Int,
    private val onPayload: (ByteArray, Boolean) -> Unit,
    private val onError: () -> Unit,
) {
    val hevc: Boolean
    val surface: Surface
    private val codec: MediaCodec
    private val thread = HandlerThread("encoder").apply { start() }
    private var config = ByteArray(0)
    @Volatile private var released = false
    /** The caller asks it before drawing a frame into [surface]; outputs are counted here. */
    val backlog = EncoderBacklog()

    init {
        var made: Triple<MediaCodec, Boolean, Surface>? = null
        for ((info, mime) in candidates(width, height, fps)) {
            // Some encoders (e.g. Android's software ones) reject the low-latency extras: retry without them.
            for (extras in listOf(true, false)) {
                val c = try { MediaCodec.createByCodecName(info.name) } catch (e: Exception) { break }
                try {
                    c.configure(format(info, mime, width, height, fps, bitrate, extras), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                    made = Triple(c, mime == MediaFormat.MIMETYPE_VIDEO_HEVC, c.createInputSurface())
                    Log.i(TAG, "encoder ${info.name} ${width}x$height@$fps ${bitrate / 1000} kbit/s, low-latency extras: $extras")
                    break
                } catch (e: Exception) {
                    Log.w(TAG, "encoder ${info.name} refused ${width}x$height@$fps (extras $extras): $e")
                    c.release()
                }
            }
            if (made != null) break
        }
        val (c, h, s) = made ?: throw IllegalStateException("no encoder for ${width}x$height@$fps")
        codec = c; hevc = h; surface = s
        codec.setCallback(object : MediaCodec.Callback() {
            override fun onInputBufferAvailable(codec: MediaCodec, index: Int) {}
            override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) {}
            override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) {
                Log.e(TAG, "encoder error", e)
                if (!released) onError()
            }
            override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
                if (released) return
                try {
                    val buf = codec.getOutputBuffer(index)
                    if (buf != null && info.size > 0) {
                        val data = ByteArray(info.size)
                        buf.position(info.offset); buf.get(data)
                        if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) {
                            config = data
                        } else {
                            backlog.output(SystemClock.elapsedRealtime())
                            val key = info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0
                            val au = if (key && !AnnexB.startsWithParameterSets(data, 0, data.size, hevc)) config + data else data
                            onPayload(VideoPayload.build(info.presentationTimeUs, key, hevc, au), key)
                        }
                    }
                    codec.releaseOutputBuffer(index, false)
                } catch (e: IllegalStateException) {
                    // released underneath us
                }
            }
        }, Handler(thread.looper))
        codec.start()
    }

    fun requestKeyframe() = params { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) }

    fun setBitrate(bps: Int) = params { putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, bps) }

    private fun params(fill: Bundle.() -> Unit) {
        if (released) return
        try { codec.setParameters(Bundle().apply(fill)) } catch (e: IllegalStateException) {}
    }

    fun release() {
        if (released) return
        released = true
        try { codec.stop() } catch (e: Exception) {}
        codec.release()
        surface.release()
        thread.quitSafely()
    }

    companion object {
        private const val TAG = "VideoEncoder"

        /** Hardware HEVC, hardware H.264, software H.264, software HEVC; each must take the size and rate. */
        fun candidates(w: Int, h: Int, fps: Int): List<Pair<MediaCodecInfo, String>> {
            val all = MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.filter { it.isEncoder && !it.isAlias }
            fun of(mime: String, hw: Boolean) = all.filter { info ->
                info.isHardwareAccelerated == hw && info.supportedTypes.any { it.equals(mime, true) } &&
                    runCatching {
                        val caps = info.getCapabilitiesForType(mime).videoCapabilities
                        EncoderFit.sizesToCheck(w, h).any { (cw, ch) -> caps.areSizeAndRateSupported(cw, ch, fps.toDouble()) }
                    }.getOrDefault(false)
            }.map { it to mime }
            val hevc = MediaFormat.MIMETYPE_VIDEO_HEVC
            val avc = MediaFormat.MIMETYPE_VIDEO_AVC
            return of(hevc, true) + of(avc, true) + of(avc, false) + of(hevc, false)
        }

        fun canEncode(w: Int, h: Int, fps: Int) = candidates(w, h, fps).isNotEmpty()

        /** What [candidates] would pick first, for State before an encoder exists. */
        fun prefersHevc(w: Int, h: Int, fps: Int) =
            candidates(w, h, fps).firstOrNull()?.second == MediaFormat.MIMETYPE_VIDEO_HEVC

        private fun format(info: MediaCodecInfo, mime: String, w: Int, h: Int, fps: Int, bitrate: Int, extras: Boolean) =
            MediaFormat.createVideoFormat(mime, w, h).apply {
                val caps = info.getCapabilitiesForType(mime)
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                setInteger(MediaFormat.KEY_BIT_RATE, caps.videoCapabilities.bitrateRange.clamp(bitrate))
                setInteger(MediaFormat.KEY_FRAME_RATE, fps)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2) // §6: a keyframe every 2 s
                setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0) // §6: decode order = display order
                if (extras) {
                    setInteger(MediaFormat.KEY_PRIORITY, 0) // real time
                    setInteger(MediaFormat.KEY_LATENCY, 1)
                    setInteger(MediaFormat.KEY_PREPEND_HEADER_TO_SYNC_FRAMES, 1) // also ensured by hand
                    if (caps.encoderCapabilities.isBitrateModeSupported(MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR)) {
                        setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR)
                    }
                }
            }
    }
}
