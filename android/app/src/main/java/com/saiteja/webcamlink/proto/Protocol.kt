package com.saiteja.webcamlink.proto

import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer

/** Wire constants (docs/PROTOCOL.md §1). The service type is the one rename-sensitive value here. */
object Wire {
    const val PORT = 41890
    const val SERVICE_TYPE = "_iphonecam._tcp" // protocol identifier: keep across renames (Windows matches it)
    const val VERSION = 1
    /** §2: a frame body may be at most 8 MiB. */
    const val MAX_FRAME = 8 shl 20
}

/** §3 message type bytes. */
object MsgType {
    const val HELLO_PC = 0x01
    const val HELLO_PHONE = 0x02
    const val PAIR_CONFIRM = 0x03
    const val ERROR = 0x04
    const val BEGIN = 0x05
    const val VIDEO = 0x10
    const val AUDIO = 0x11
    const val STATE = 0x12
    const val CONTROL = 0x13
    const val PING = 0x14
    const val PONG = 0x15
}

class ProtocolException(message: String) : Exception(message)

object Frame {
    /** Plaintext frame (handshake only): u32 BE length ‖ type ‖ JSON. */
    fun encodePlain(type: Int, payload: ByteArray): ByteArray =
        ByteBuffer.allocate(5 + payload.size).putInt(1 + payload.size).put(type.toByte()).put(payload).array()
}

/** Incremental reader: feed received bytes, get complete frame bodies (the bytes after each length header). */
class FrameParser {
    private val buf = ByteArrayOutputStream()
    private var pending = ByteArray(0)

    /** Throws as soon as a header announces more than [Wire.MAX_FRAME]; the caller closes the connection. */
    fun append(data: ByteArray, len: Int = data.size): List<ByteArray> {
        buf.write(pending)
        buf.write(data, 0, len)
        val all = buf.toByteArray()
        buf.reset()
        val bodies = ArrayList<ByteArray>()
        var i = 0
        while (all.size - i >= 4) {
            val n = ByteBuffer.wrap(all, i, 4).int.toLong() and 0xFFFFFFFFL
            if (n > Wire.MAX_FRAME) throw ProtocolException("frame of $n bytes is too large")
            if (all.size - i - 4 < n) break
            bodies += all.copyOfRange(i + 4, i + 4 + n.toInt())
            i += 4 + n.toInt()
        }
        // ponytail: copies the unread tail on every append; fine for socket-sized reads.
        pending = all.copyOfRange(i, all.size)
        return bodies
    }
}

/** §6: u64 BE ptsUs ‖ u8 flags ‖ Annex-B. flags: bit 0 keyframe, bit 1 HEVC, bit 2 10-bit (always 0). */
object VideoPayload {
    fun build(ptsUs: Long, key: Boolean, hevc: Boolean, annexB: ByteArray, offset: Int = 0, len: Int = annexB.size): ByteArray =
        ByteBuffer.allocate(9 + len).putLong(ptsUs)
            .put(((if (key) 1 else 0) or (if (hevc) 2 else 0)).toByte())
            .put(annexB, offset, len).array()
}

/** §7: u64 BE ptsUs ‖ u8 channels ‖ s16le PCM, 48 kHz, 480 frames per packet. */
object AudioPayload {
    const val SAMPLE_RATE = 48_000
    const val PACKET_FRAMES = 480

    fun build(ptsUs: Long, channels: Int, pcm: ByteArray, len: Int = pcm.size): ByteArray =
        ByteBuffer.allocate(9 + len).putLong(ptsUs).put(channels.toByte()).put(pcm, 0, len).array()
}

/** Annex-B helpers for MediaCodec output. */
object AnnexB {
    /** NAL type of the first NAL unit (after its start code), or -1. HEVC: (b >> 1) & 63; H.264: b & 31. */
    fun firstNalType(data: ByteArray, offset: Int, len: Int, hevc: Boolean): Int {
        var i = offset
        val end = offset + len
        while (i < end && data[i].toInt() == 0) i++
        if (i - offset < 2 || i + 1 >= end || data[i].toInt() != 1) return -1
        val b = data[i + 1].toInt() and 0xFF
        return if (hevc) (b shr 1) and 63 else b and 31
    }

    /** True when the access unit already starts with a parameter set (HEVC VPS 32 / SPS 33, H.264 SPS 7). */
    fun startsWithParameterSets(data: ByteArray, offset: Int, len: Int, hevc: Boolean): Boolean {
        val t = firstNalType(data, offset, len, hevc)
        return if (hevc) t == 32 || t == 33 else t == 7
    }
}

fun ByteArray.hex(): String = joinToString("") { "%02x".format(it) }

fun String.unhex(): ByteArray = ByteArray(length / 2) { substring(2 * it, 2 * it + 2).toInt(16).toByte() }
