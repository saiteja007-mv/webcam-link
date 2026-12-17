package com.saiteja.webcamlink

import com.saiteja.webcamlink.proto.AnnexB
import com.saiteja.webcamlink.proto.ControlCommand
import com.saiteja.webcamlink.proto.ControlCommand.Unknown
import com.saiteja.webcamlink.proto.ControlMode
import com.saiteja.webcamlink.proto.EncoderBacklog
import com.saiteja.webcamlink.proto.EncoderConfig
import com.saiteja.webcamlink.proto.EncoderFit
import com.saiteja.webcamlink.proto.FocusCaps
import com.saiteja.webcamlink.proto.FormatCandidate
import com.saiteja.webcamlink.proto.FormatChooser
import com.saiteja.webcamlink.proto.FrameParser
import com.saiteja.webcamlink.proto.LensId
import com.saiteja.webcamlink.proto.OrientationMode
import com.saiteja.webcamlink.proto.ProtocolException
import com.saiteja.webcamlink.proto.SensorPoint
import com.saiteja.webcamlink.proto.ThermalPolicy
import com.saiteja.webcamlink.proto.ThermalState
import com.saiteja.webcamlink.proto.VideoFormat
import com.saiteja.webcamlink.proto.Wire
import com.saiteja.webcamlink.proto.unhex
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.nio.ByteBuffer

/** Ports of the iOS IPhoneCamCore logic checks, plus the Android-only rotation helpers. */
class CoreLogicTest {
    private fun frame(body: ByteArray) = ByteBuffer.allocate(4 + body.size).putInt(body.size).put(body).array()

    @Test fun parser_byteByByte_andPartial() {
        val p = FrameParser()
        val stream = frame(byteArrayOf(1, 2, 3)) + frame(byteArrayOf()) + frame(byteArrayOf(9))
        val got = stream.flatMap { p.append(byteArrayOf(it)) }
        assertEquals(listOf(listOf<Byte>(1, 2, 3), listOf(), listOf<Byte>(9)), got.map { it.toList() })
    }

    @Test fun parser_oversizeThrowsAtHeader_exactMaxIsAllowed() {
        val big = ByteBuffer.allocate(4).putInt(Wire.MAX_FRAME + 1).array()
        assertThrows(ProtocolException::class.java) { FrameParser().append(big) }
        assertTrue(FrameParser().append(ByteBuffer.allocate(4).putInt(Wire.MAX_FRAME).array()).isEmpty())
    }

    @Test fun encoderBacklog_skipsFramesWhileTheEncoderIsBehind_untilItStalls() {
        val b = EncoderBacklog(max = 2, stallMs = 500)
        b.output(1_000)                       // encoder running
        assertTrue(b.tryQueue(1_010)); assertTrue(b.tryQueue(1_020))
        assertFalse(b.tryQueue(1_030))        // 2 in the encoder: skip, keeps the delay short
        b.output(1_040)
        assertTrue(b.tryQueue(1_050)); assertFalse(b.tryQueue(1_060))
        assertTrue(b.tryQueue(1_600))         // no output for 500 ms: feed anyway, never stall the stream
    }

    @Test fun focusCaps_fixedFocusLensHasNoFocusControl() {
        // realme RMX3085: back camera minimum focus distance 20 diopters, front camera 0 (fixed focus, AF modes [OFF]).
        assertTrue(FocusCaps.adjustable(20f))
        assertFalse(FocusCaps.adjustable(0f))
        assertFalse(FocusCaps.adjustable(null))
    }

    @Test fun encoderFit_checksTheBlockAlignedSizeToo() {
        // MediaTek encoders declare 16x16 alignment: 1080 rows only "fit" as 1088 (the encoder pads and crops).
        assertEquals(listOf(1920 to 1080, 1920 to 1088), EncoderFit.sizesToCheck(1920, 1080))
        assertEquals(listOf(1280 to 720), EncoderFit.sizesToCheck(1280, 720))
        assertEquals(listOf(1080 to 1920, 1088 to 1920), EncoderFit.sizesToCheck(1080, 1920))
    }

    @Test fun bitrates() {
        assertEquals(4_000_000, EncoderConfig.forFormat(1280, 720, 30).bitrate)
        assertEquals(8_000_000, EncoderConfig.forFormat(1920, 1080, 30).bitrate)
        assertEquals(12_000_000, EncoderConfig.forFormat(1920, 1080, 60).bitrate)
        assertEquals(30_000_000, EncoderConfig.forFormat(3840, 2160, 30).bitrate)
        assertEquals(45_000_000, EncoderConfig.forFormat(3840, 2160, 60).bitrate)
        assertEquals(12_000_000, EncoderConfig.forFormat(1080, 1920, 60).bitrate)
        assertEquals(120, EncoderConfig.forFormat(1920, 1080, 60).keyframeInterval)
        assertEquals(20_000_000, EncoderConfig.forFormat(1920, 1080, 30, 20.0).bitrate)
        assertTrue(EncoderConfig.forFormat(640, 480, 30).bitrate > 0)
    }

    @Test fun thermal() {
        assertEquals(VideoFormat.UHD4KP30, ThermalPolicy.next(VideoFormat.UHD4KP60, ThermalState.serious))
        assertEquals(VideoFormat.HD1080P30, ThermalPolicy.next(VideoFormat.UHD4KP30, ThermalState.serious))
        assertEquals(VideoFormat.HD1080P30, ThermalPolicy.next(VideoFormat.HD1080P60, ThermalState.serious))
        assertEquals(VideoFormat.HD720P30, ThermalPolicy.next(VideoFormat.HD720P30, ThermalState.serious))
        for (f in VideoFormat.OFFERED) {
            assertNull(ThermalPolicy.next(f, ThermalState.critical))
            assertEquals(f, ThermalPolicy.next(f, ThermalState.nominal))
        }
        assertEquals(ThermalState.critical, ThermalPolicy.fromAndroid(4))
    }

    private val phoneSizes = listOf(
        FormatCandidate(1280, 720, 240.0), FormatCandidate(1920, 1080, 240.0), FormatCandidate(1920, 1080, 60.0),
        FormatCandidate(1920, 1440, 30.0), FormatCandidate(3840, 2160, 60.0), FormatCandidate(4032, 3024, 30.0),
    )

    @Test fun formatChooser() {
        assertEquals(2, FormatChooser.choose(VideoFormat.HD1080P60, phoneSizes))
        assertEquals(2, FormatChooser.choose(VideoFormat.HD1080P30, phoneSizes))
        assertEquals(4, FormatChooser.choose(VideoFormat.UHD4KP60, phoneSizes))
        assertEquals(0, FormatChooser.choose(VideoFormat.HD720P30, phoneSizes))
        val front = listOf(FormatCandidate(1920, 1080, 60.0), FormatCandidate(3840, 2160, 30.0))
        assertEquals(1, FormatChooser.choose(VideoFormat.UHD4KP60, front))
        val c = listOf(FormatCandidate(1920, 1080, 30.0), FormatCandidate(3840, 2160, 30.0))
        assertEquals(0, FormatChooser.choose(VideoFormat(2560, 1440, 30), c))
        assertNull(FormatChooser.choose(VideoFormat.HD1080P30, emptyList()))
        assertEquals(VideoFormat.OFFERED, FormatChooser.supported(phoneSizes))
        assertEquals(listOf(VideoFormat.HD1080P30), FormatChooser.supported(listOf(FormatCandidate(1920, 1080, 30.0))))
    }

    private fun cmd(s: String) = ControlCommand.decode(s.toByteArray())

    @Test fun everyCommand() {
        assertEquals(ControlCommand.Demand(true), cmd("""{"cmd":"demand","on":true}"""))
        assertEquals(ControlCommand.Mic(false), cmd("""{"cmd":"mic","on":false}"""))
        assertEquals(ControlCommand.Format(VideoFormat.HD1080P60), cmd("""{"cmd":"format","w":1920,"h":1080,"fps":60}"""))
        assertEquals(ControlCommand.Format(VideoFormat.UHD4KP30), cmd("""{"cmd":"format","w":3840.0,"h":2160,"fps":29.97}"""))
        assertEquals(ControlCommand.Lens(LensId.tele), cmd("""{"cmd":"lens","id":"tele"}"""))
        assertEquals(ControlCommand.Zoom(2.5), cmd("""{"cmd":"zoom","factor":2.5}"""))
        assertEquals(ControlCommand.Focus(ControlMode.manual, 0.42), cmd("""{"cmd":"focus","mode":"manual","position":0.42}"""))
        assertEquals(ControlCommand.Focus(ControlMode.point, x = 0.1, y = 0.9), cmd("""{"cmd":"focus","mode":"point","x":0.1,"y":0.9}"""))
        assertEquals(ControlCommand.Exposure(ControlMode.manual, iso = 400.0, shutterUs = 8333.0),
            cmd("""{"cmd":"exposure","mode":"manual","iso":400,"shutterUs":8333}"""))
        assertEquals(ControlCommand.Exposure(null, bias = -1.5), cmd("""{"cmd":"exposure","bias":-1.5}"""))
        assertEquals(ControlCommand.WhiteBalance(ControlMode.manual, 5600.0), cmd("""{"cmd":"whiteBalance","mode":"manual","kelvin":5600}"""))
        assertEquals(ControlCommand.Stabilization(true), cmd("""{"cmd":"stabilization","on":true}"""))
        assertEquals(ControlCommand.Torch(true, 0.3), cmd("""{"cmd":"torch","on":true,"level":0.3}"""))
        assertEquals(ControlCommand.Mirror(true), cmd("""{"cmd":"mirror","on":true}"""))
        assertEquals(ControlCommand.Orientation(OrientationMode.landscapeFlipped), cmd("""{"cmd":"orientation","mode":"landscapeFlipped"}"""))
        assertEquals(ControlCommand.Bitrate(0.0), cmd("""{"cmd":"bitrate","mbps":0}"""))
        assertEquals(ControlCommand.Keyframe, cmd("""{"cmd":"keyframe"}"""))
        assertEquals(ControlCommand.VoiceProcessing(true), cmd("""{"cmd":"voiceProcessing","on":true}"""))
        assertEquals(ControlCommand.ScreenDim(false), cmd("""{"cmd":"screenDim","on":false}"""))
    }

    @Test fun unknownAndIncompleteAreIgnored() {
        assertEquals(Unknown("teleport"), cmd("""{"cmd":"teleport","to":"mars"}"""))
        assertEquals(Unknown("demand"), cmd("""{"cmd":"demand"}"""))
        assertEquals(Unknown("lens"), cmd("""{"cmd":"lens","id":"macro"}"""))
        assertEquals(Unknown("focus"), cmd("""{"cmd":"focus","mode":"tap"}"""))
        assertEquals(Unknown("whiteBalance"), cmd("""{"cmd":"whiteBalance","mode":"point"}"""))
        assertEquals(Unknown("record"), cmd("""{"cmd":"record","on":true}""")) // not on Android
        assertEquals(ControlCommand.Demand(true), cmd("""{"cmd":"demand","on":true,"extra":[1,2]}"""))
        assertThrows(ProtocolException::class.java) { cmd("""{"on":true}""") }
    }

    @Test fun sensorPoint() {
        fun p(x: Double, y: Double, r: Int, m: Boolean = false) = SensorPoint.fromPicture(x, y, r, m).toList()
        assertEquals(listOf(0.25, 0.75), p(0.25, 0.75, 0))
        assertEquals(listOf(0.75, 0.25), p(0.25, 0.75, 180))
        assertEquals(listOf(0.75, 0.75), p(0.25, 0.75, 90))
        assertEquals(listOf(0.25, 0.25), p(0.25, 0.75, 270))
        assertEquals(listOf(0.75, 0.75), p(0.25, 0.75, 0, true))
        assertEquals(listOf(0.0, 1.0), p(-1.0, 2.0, 0))
    }

    @Test fun uprightRotation_landscapeNeedsNoTurnOnTypicalSensors() {
        // Back sensor 90°, front 270°: the "landscape" mode (device turned 270° clockwise) is the raw sensor image.
        assertEquals(0, SensorPoint.uprightRotation(90, false, SensorPoint.deviceDegrees(OrientationMode.landscape, 0)))
        assertEquals(0, SensorPoint.uprightRotation(270, true, SensorPoint.deviceDegrees(OrientationMode.landscape, 0)))
        assertEquals(180, SensorPoint.uprightRotation(90, false, SensorPoint.deviceDegrees(OrientationMode.landscapeFlipped, 0)))
        assertEquals(90, SensorPoint.uprightRotation(90, false, SensorPoint.deviceDegrees(OrientationMode.portrait, 0)))
        assertEquals(270, SensorPoint.uprightRotation(270, true, SensorPoint.deviceDegrees(OrientationMode.portrait, 0)))
    }

    @Test fun annexBParameterSetDetection() {
        assertTrue(AnnexB.startsWithParameterSets("0000000140010c01".unhex(), 0, 8, hevc = true))
        assertTrue(!AnnexB.startsWithParameterSets("0000000126010c01".unhex(), 0, 8, hevc = true))
        assertTrue(AnnexB.startsWithParameterSets("0000000167640028".unhex(), 0, 8, hevc = false))
        assertTrue(!AnnexB.startsWithParameterSets("0000000165888400".unhex(), 0, 8, hevc = false))
    }
}
