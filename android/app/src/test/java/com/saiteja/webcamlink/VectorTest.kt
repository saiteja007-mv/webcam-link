package com.saiteja.webcamlink

import com.saiteja.webcamlink.proto.AudioPayload
import com.saiteja.webcamlink.proto.Begin
import com.saiteja.webcamlink.proto.ControlCommand
import com.saiteja.webcamlink.proto.Frame
import com.saiteja.webcamlink.proto.FrameParser
import com.saiteja.webcamlink.proto.HelloPc
import com.saiteja.webcamlink.proto.Identity
import com.saiteja.webcamlink.proto.MsgType
import com.saiteja.webcamlink.proto.Pairing
import com.saiteja.webcamlink.proto.PhoneState
import com.saiteja.webcamlink.proto.Ping
import com.saiteja.webcamlink.proto.ProtoJson
import com.saiteja.webcamlink.proto.ProtocolException
import com.saiteja.webcamlink.proto.SessionCrypto
import com.saiteja.webcamlink.proto.VideoPayload
import com.saiteja.webcamlink.proto.hex
import com.saiteja.webcamlink.proto.unhex
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.long
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import java.io.File
import java.util.Base64

/** protocol/test-vectors.json: the same fixed inputs/outputs the iOS and Windows suites check. */
class VectorTest {
    private val v: JsonObject = Json.parseToJsonElement(File(System.getProperty("vectors")!!).readText()).jsonObject
    private fun s(vararg path: String): String {
        var o: JsonObject = v
        for (k in path.dropLast(1)) o = o[k]!!.jsonObject
        return o[path.last()]!!.jsonPrimitive.content
    }
    private fun b(vararg path: String) = s(*path).unhex()

    private val phone = Identity.fromD(b("phone", "d"))
    private val pc = Identity.fromD(b("pc", "d"))

    @Test fun identities() {
        assertArrayEquals(b("phone", "pub"), phone.publicX963)
        assertEquals(s("phone", "id"), phone.id)
        assertArrayEquals(b("pc", "pub"), pc.publicX963)
        assertEquals(s("pc", "id"), pc.id)
        assertEquals(s("pc", "id"), Identity.deviceId(b("pc", "pub")))
    }

    @Test fun ecdh_bothWays_andBadKeyThrows() {
        assertArrayEquals(b("z"), phone.agree(b("pc", "pub")))
        assertArrayEquals(b("z"), pc.agree(b("phone", "pub")))
        assertThrows(ProtocolException::class.java) { phone.agree(b("pc", "pub").copyOfRange(1, 65)) }
    }

    @Test fun pairingCodeAndKey() {
        assertEquals(s("code"), Pairing.code(b("phone", "pub"), b("pc", "pub")))
        assertArrayEquals(b("pairKey"), Pairing.pairKey(b("z"), b("phone", "pub"), b("pc", "pub")))
    }

    @Test fun sessionKeys() {
        val (c2p, p2c) = SessionCrypto.deriveKeys(b("pairKey"), b("nonceC"), b("nonceP"))
        assertArrayEquals(b("keyC2P"), c2p)
        assertArrayEquals(b("keyP2C"), p2c)
    }

    @Test fun framesSealAndOpenInOrder() {
        val phoneSide = SessionCrypto(b("pairKey"), b("nonceC"), b("nonceP"), isPc = false)
        val pcSide = SessionCrypto(b("pairKey"), b("nonceC"), b("nonceP"), isPc = true)
        for (f in v["frames"]!!.jsonArray.map { it.jsonObject }) {
            val type = f["type"]!!.jsonPrimitive.int
            val payload = f["payload"]!!.jsonPrimitive.content.unhex()
            val frame = f["frame"]!!.jsonPrimitive.content.unhex()
            val body = frame.copyOfRange(4, frame.size)
            if (f["dir"]!!.jsonPrimitive.content == "p2c") {
                assertEquals(frame.hex(), phoneSide.seal(type, payload).hex())
                val (t, p) = pcSide.open(body)
                assertEquals(type, t); assertArrayEquals(payload, p)
            } else {
                assertEquals(frame.hex(), pcSide.seal(type, payload).hex())
                val (t, p) = phoneSide.open(body)
                assertEquals(type, t); assertArrayEquals(payload, p)
            }
        }
    }

    @Test fun tamperedSkippedAndReplayedFramesDoNotOpen() {
        val p2c = v["frames"]!!.jsonArray.map { it.jsonObject }.filter { it["dir"]!!.jsonPrimitive.content == "p2c" }
            .map { val f = it["frame"]!!.jsonPrimitive.content.unhex(); f.copyOfRange(4, f.size) }
        val pcSide = SessionCrypto(b("pairKey"), b("nonceC"), b("nonceP"), isPc = true)
        val tampered = p2c[0].copyOf().also { it[3] = (it[3].toInt() xor 1).toByte() }
        assertThrows(ProtocolException::class.java) { pcSide.open(tampered) }
        assertThrows(ProtocolException::class.java) { pcSide.open(p2c[1]) } // skipped frame 0
        pcSide.open(p2c[0])
        assertThrows(ProtocolException::class.java) { pcSide.open(p2c[0]) } // replay
    }

    @Test fun parserSplitsTheVectorStream() {
        val frames = v["frames"]!!.jsonArray.map { it.jsonObject["frame"]!!.jsonPrimitive.content.unhex() }
        val stream = frames.reduce { a, c -> a + c }
        val p = FrameParser()
        val bodies = stream.toList().chunked(7).flatMap { p.append(it.toByteArray()) }
        assertEquals(frames.map { it.copyOfRange(4, it.size).hex() }, bodies.map { it.hex() })
    }

    @Test fun plainHelloPc() {
        val payload = b("plainFrame", "payload")
        assertArrayEquals(b("plainFrame", "frame"), Frame.encodePlain(MsgType.HELLO_PC, payload))
        val hello = ProtoJson.decode<HelloPc>(payload)
        assertEquals(1, hello.v)
        assertEquals(s("pc", "id"), hello.pcId)
        assertEquals("BOBBY", hello.pcName)
        assertArrayEquals(b("nonceC"), Base64.getDecoder().decode(hello.nonce))
        assertArrayEquals(b("pc", "pub"), Base64.getDecoder().decode(hello.pub))
    }

    @Test fun mediaPayloads() {
        val video = v["video"]!!.jsonObject
        assertEquals(s("video", "payload"), VideoPayload.build(video["ptsUs"]!!.jsonPrimitive.long, key = true, hevc = true, annexB = b("video", "annexB")).hex())
        val audio = v["audio"]!!.jsonObject
        assertEquals(s("audio", "payload"), AudioPayload.build(audio["ptsUs"]!!.jsonPrimitive.long, 1, b("audio", "pcm")).hex())
        assertEquals(AudioPayload.PACKET_FRAMES * 2, b("audio", "pcm").size)
    }

    @Test fun jsonMessages() {
        val frames = v["frames"]!!.jsonArray.map { it.jsonObject["payload"]!!.jsonPrimitive.content.unhex() }
        val state = PhoneState(activeLens = "wide", streaming = false)
        assertEquals(frames[0].decodeToString(), ProtoJson.encode(state).decodeToString())
        assertEquals(state, ProtoJson.decode<PhoneState>(frames[0]))
        assertEquals(1000L, ProtoJson.decode<Ping>(frames[1]).t)
        assertEquals(ControlCommand.Demand(true), ControlCommand.decode(frames[4]))
        assertEquals("""{"mode":"pair"}""", ProtoJson.encode(Begin("pair")).decodeToString())
        assertEquals(0x05, MsgType.BEGIN)
    }
}
