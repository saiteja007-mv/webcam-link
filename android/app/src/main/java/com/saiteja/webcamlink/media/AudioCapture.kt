package com.saiteja.webcamlink.media

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.AudioTimestamp
import android.media.MediaRecorder
import android.util.Log
import com.saiteja.webcamlink.proto.AudioPayload

/**
 * Mic → 48 kHz mono s16 packets of 480 frames (§7), stamped in phone-clock µs (System.nanoTime). Raw mic by default;
 * voice processing switches to the communication source (echo/noise suppression).
 */
class AudioCapture(private val onPacket: (ptsUs: Long, pcm: ByteArray) -> Unit, private val onNotice: (String) -> Unit) {
    private var thread: Thread? = null
    @Volatile private var running = false
    @Volatile private var voice = false
    @Volatile private var restart = false

    @Synchronized
    fun setRunning(on: Boolean) {
        if (on == running) return
        running = on
        if (on) thread = Thread(::loop, "audio").apply { start() } else thread = null
    }

    fun setVoiceProcessing(on: Boolean) {
        if (on != voice) { voice = on; restart = true }
    }

    @SuppressLint("MissingPermission") // the caller only runs audio with RECORD_AUDIO granted
    private fun loop() {
        val me = Thread.currentThread()
        while (running && thread === me) {
            restart = false
            val source = if (voice) MediaRecorder.AudioSource.VOICE_COMMUNICATION else MediaRecorder.AudioSource.UNPROCESSED
            val min = AudioRecord.getMinBufferSize(SR, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT)
            val rec = try {
                AudioRecord(source, SR, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT, maxOf(min, BYTES * 8))
                    .takeIf { it.state == AudioRecord.STATE_INITIALIZED }
                    ?: AudioRecord(MediaRecorder.AudioSource.MIC, SR, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT, maxOf(min, BYTES * 8))
            } catch (e: Exception) { null }
            if (rec == null || rec.state != AudioRecord.STATE_INITIALIZED) {
                rec?.release()
                onNotice("Microphone unavailable")
                Thread.sleep(2000)
                continue
            }
            try {
                rec.startRecording()
                val buf = ByteArray(BYTES)
                val ts = AudioTimestamp()
                var frames = 0L
                while (running && thread === me && !restart) {
                    var got = 0
                    while (got < BYTES) {
                        val n = rec.read(buf, got, BYTES - got)
                        if (n <= 0) throw IllegalStateException("read $n")
                        got += n
                    }
                    // Time of this packet's first frame: from the HAL timestamp when there is one, else "just now".
                    val ptsNs = if (rec.getTimestamp(ts, AudioTimestamp.TIMEBASE_MONOTONIC) == AudioRecord.SUCCESS) {
                        ts.nanoTime + (frames - ts.framePosition) * 1_000_000_000L / SR
                    } else {
                        System.nanoTime() - FRAMES * 1_000_000_000L / SR
                    }
                    frames += FRAMES
                    onPacket(ptsNs / 1000, buf.copyOf())
                }
            } catch (e: Exception) {
                Log.w("AudioCapture", "mic stopped: $e")
                Thread.sleep(500)
            } finally {
                runCatching { rec.stop() }
                rec.release()
            }
        }
    }

    companion object {
        private const val SR = AudioPayload.SAMPLE_RATE
        private const val FRAMES = AudioPayload.PACKET_FRAMES
        private const val BYTES = FRAMES * 2
    }
}
