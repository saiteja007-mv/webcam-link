import Foundation
import Testing
@testable import IPhoneCamCore

@Suite struct FrameParserTests {
    func frame(_ body: [UInt8]) -> Data {
        var d = Data()
        d.appendBE(UInt32(body.count))
        d.append(contentsOf: body)
        return d
    }

    @Test func splitAcrossAppends_byteByByte() throws {
        var p = FrameParser()
        let stream = frame([1, 2, 3]) + frame([]) + frame([9])
        var got: [Data] = []
        for b in stream { got += try p.append(Data([b])) }
        #expect(got == [Data([1, 2, 3]), Data(), Data([9])])
    }

    @Test func partialHeaderThenRest() throws {
        var p = FrameParser()
        let f = frame(Array(repeating: 7, count: 1000))
        #expect(try p.append(f.prefix(2)).isEmpty)
        #expect(try p.append(f.dropFirst(2).prefix(500)).isEmpty)
        let out = try p.append(f.dropFirst(502) + frame([5]).prefix(3))
        #expect(out == [Data(repeating: 7, count: 1000)])
        #expect(try p.append(frame([5]).dropFirst(3)) == [Data([5])])
    }

    @Test func oversize_throwsAtTheHeader() throws {
        var p = FrameParser()
        var header = Data()
        header.appendBE(UInt32(Frame.maxLength + 1))
        #expect(throws: ProtocolError.frameTooLarge(UInt32(Frame.maxLength + 1))) { try p.append(header) }
        var ok = FrameParser()
        var max = Data()
        max.appendBE(UInt32(Frame.maxLength))
        #expect(try ok.append(max).isEmpty) // exactly 8 MiB is allowed
    }
}

@Suite struct AnnexBTests {
    @Test func lengthPrefixedToStartCodes() throws {
        let avcc = Data([0, 0, 0, 4, 0x40, 0x01, 0x0c, 0x01, 0, 0, 0, 5, 0x26, 0x01, 0xaf, 0x09, 0x40])
        #expect(try AnnexB.fromAVCC(avcc) == hex("0000000140010c01000000012601af0940"))
    }

    @Test func parameterSetsGoFirst() throws {
        let avcc = Data([0, 0, 0, 5, 0x26, 0x01, 0xaf, 0x09, 0x40])
        #expect(try AnnexB.fromAVCC(avcc, parameterSets: [Data([0x40, 0x01, 0x0c, 0x01])])
            == hex("0000000140010c01000000012601af0940"))
    }

    @Test func twoByteLengths_andTruncationThrows() throws {
        #expect(try AnnexB.fromAVCC(Data([0, 2, 0xAA, 0xBB]), nalLengthSize: 2) == Data([0, 0, 0, 1, 0xAA, 0xBB]))
        #expect(throws: ProtocolError.self) { try AnnexB.fromAVCC(Data([0, 0, 0, 9, 1, 2])) }
        #expect(throws: ProtocolError.self) { try AnnexB.fromAVCC(Data([0, 0])) }
    }
}

@Suite struct EncoderConfigTests {
    @Test func bitratesPerFormat() {
        #expect(EncoderConfig.forFormat(w: 1280, h: 720, fps: 30).bitrate == 4_000_000)
        #expect(EncoderConfig.forFormat(w: 1920, h: 1080, fps: 30).bitrate == 8_000_000)
        #expect(EncoderConfig.forFormat(w: 1920, h: 1080, fps: 60).bitrate == 12_000_000)
        #expect(EncoderConfig.forFormat(w: 3840, h: 2160, fps: 30).bitrate == 30_000_000)
        #expect(EncoderConfig.forFormat(w: 3840, h: 2160, fps: 60).bitrate == 45_000_000)
        #expect(EncoderConfig.forFormat(w: 1080, h: 1920, fps: 60).bitrate == 12_000_000) // portrait
    }

    @Test func keyframeEveryTwoSeconds_andOverride() {
        #expect(EncoderConfig.forFormat(w: 1920, h: 1080, fps: 60).keyframeInterval == 120)
        #expect(EncoderConfig.forFormat(w: 1280, h: 720, fps: 30).keyframeInterval == 60)
        #expect(EncoderConfig.forFormat(w: 1920, h: 1080, fps: 30, overrideMbps: 20).bitrate == 20_000_000)
        #expect(EncoderConfig.forFormat(w: 1920, h: 1080, fps: 30, overrideMbps: 0).bitrate == 8_000_000)
        #expect(EncoderConfig.forFormat(w: 640, h: 480, fps: 30).bitrate > 0)
    }
}

@Suite struct ThermalPolicyTests {
    @Test func serious_stepsDownPerTable() {
        #expect(ThermalPolicy.next(.uhd4kp60, thermal: .serious) == .uhd4kp30)
        #expect(ThermalPolicy.next(.uhd4kp30, thermal: .serious) == .hd1080p30)
        #expect(ThermalPolicy.next(.hd1080p60, thermal: .serious) == .hd1080p30)
        #expect(ThermalPolicy.next(.hd1080p30, thermal: .serious) == .hd1080p30)
        #expect(ThermalPolicy.next(.hd720p30, thermal: .serious) == .hd720p30)
    }

    @Test func critical_stops_andCoolNeverStepsUp() {
        for f in VideoFormat.offered {
            #expect(ThermalPolicy.next(f, thermal: .critical) == nil)
            #expect(ThermalPolicy.next(f, thermal: .nominal) == f)
            #expect(ThermalPolicy.next(f, thermal: .fair) == f)
        }
    }
}

@Suite struct FormatChooserTests {
    let iphone = [
        FormatCandidate(w: 1280, h: 720, maxFps: 240),
        FormatCandidate(w: 1920, h: 1080, maxFps: 240), // binned
        FormatCandidate(w: 1920, h: 1080, maxFps: 60),
        FormatCandidate(w: 1920, h: 1440, maxFps: 30),
        FormatCandidate(w: 3840, h: 2160, maxFps: 60),
        FormatCandidate(w: 4032, h: 3024, maxFps: 30),
    ]

    @Test func exactSize_smallestSufficientFps() {
        #expect(FormatChooser.choose(.hd1080p60, from: iphone) == 2)
        #expect(FormatChooser.choose(.hd1080p30, from: iphone) == 2)
        #expect(FormatChooser.choose(.uhd4kp60, from: iphone) == 4)
        #expect(FormatChooser.choose(.hd720p30, from: iphone) == 0)
    }

    @Test func keepsSizeOverFps_whenFpsIsShort() {
        let front = [FormatCandidate(w: 1920, h: 1080, maxFps: 60), FormatCandidate(w: 3840, h: 2160, maxFps: 30)]
        #expect(FormatChooser.choose(.uhd4kp60, from: front) == 1)
    }

    @Test func nearestSizeWhenExactIsMissing_andEmpty() {
        let c = [FormatCandidate(w: 1920, h: 1080, maxFps: 30), FormatCandidate(w: 3840, h: 2160, maxFps: 30)]
        #expect(FormatChooser.choose(VideoFormat(w: 2560, h: 1440, fps: 30), from: c) == 0)
        #expect(FormatChooser.choose(.hd1080p30, from: []) == nil)
    }

    @Test func supportedList() {
        #expect(FormatChooser.supported(iphone) == VideoFormat.offered)
        #expect(FormatChooser.supported([FormatCandidate(w: 1920, h: 1080, maxFps: 30)]) == [.hd1080p30])
    }
}

@Suite struct PCMTests {
    @Test func floatToS16_clampsAndRounds() {
        let f: [Float] = [0, 1, -1, 2, -2, 0.5]
        let s = f.withUnsafeBufferPointer { PCM.s16($0) }
        #expect(s == [0, 32767, -32767, 32767, -32767, 16384])
        #expect(PCM.bytes([1, -2][...]) == Data([1, 0, 0xFE, 0xFF]))
    }

    @Test func chunker_exactPacketsWithCarry() {
        var c = PCMChunker()
        #expect(c.push(Array(repeating: 1, count: 300), ptsUs: 1_000_000).isEmpty)
        let a = c.push(Array(repeating: 2, count: 700), ptsUs: 1_006_250) // 300 frames later
        #expect(a.count == 2)
        #expect(a.map(\.ptsUs) == [1_000_000, 1_010_000])
        #expect(a.allSatisfy { $0.pcm.count == 960 })
        #expect(a[0].pcm.prefix(2) == Data([1, 0]))
        #expect(a[0].pcm.suffix(2) == Data([2, 0]))
        let b = c.push(Array(repeating: 3, count: 440), ptsUs: 1_020_833) // 40 carried + 440
        #expect(b.map(\.ptsUs) == [1_020_000])
    }

    @Test func chunker_gapStartsNewRun() {
        var c = PCMChunker()
        _ = c.push(Array(repeating: 1, count: 100), ptsUs: 0)
        let out = c.push(Array(repeating: 2, count: 480), ptsUs: 500_000)
        #expect(out.count == 1)
        #expect(out[0].ptsUs == 500_000)
        #expect(out[0].pcm.prefix(2) == Data([2, 0]))
    }
}

@Suite struct ControlCommandTests {
    func cmd(_ s: String) throws -> ControlCommand { try ControlCommand.decode(Data(s.utf8)) }

    @Test func everyCommand() throws {
        #expect(try cmd(#"{"cmd":"demand","on":true}"#) == .demand(true))
        #expect(try cmd(#"{"cmd":"mic","on":false}"#) == .mic(false))
        #expect(try cmd(#"{"cmd":"format","w":1920,"h":1080,"fps":60}"#) == .format(.hd1080p60))
        #expect(try cmd(#"{"cmd":"format","w":3840.0,"h":2160,"fps":29.97}"#) == .format(.uhd4kp30))
        #expect(try cmd(#"{"cmd":"lens","id":"tele"}"#) == .lens(.tele))
        #expect(try cmd(#"{"cmd":"zoom","factor":2.5}"#) == .zoom(2.5))
        #expect(try cmd(#"{"cmd":"focus","mode":"manual","position":0.42}"#)
            == .focus(.init(mode: .manual, position: 0.42)))
        #expect(try cmd(#"{"cmd":"focus","mode":"point","x":0.1,"y":0.9}"#) == .focus(.init(mode: .point, x: 0.1, y: 0.9)))
        #expect(try cmd(#"{"cmd":"exposure","mode":"manual","iso":400,"shutterUs":8333}"#)
            == .exposure(.init(mode: .manual, iso: 400, shutterUs: 8333)))
        #expect(try cmd(#"{"cmd":"exposure","bias":-1.5}"#) == .exposure(.init(mode: nil, bias: -1.5)))
        #expect(try cmd(#"{"cmd":"whiteBalance","mode":"manual","kelvin":5600}"#)
            == .whiteBalance(mode: .manual, kelvin: 5600))
        #expect(try cmd(#"{"cmd":"stabilization","on":true}"#) == .stabilization(true))
        #expect(try cmd(#"{"cmd":"torch","on":true,"level":0.3}"#) == .torch(on: true, level: 0.3))
        #expect(try cmd(#"{"cmd":"mirror","on":true}"#) == .mirror(true))
        #expect(try cmd(#"{"cmd":"orientation","mode":"landscapeFlipped"}"#) == .orientation(.landscapeFlipped))
        #expect(try cmd(#"{"cmd":"bitrate","mbps":0}"#) == .bitrate(mbps: 0))
        #expect(try cmd(#"{"cmd":"keyframe"}"#) == .keyframe)
        #expect(try cmd(#"{"cmd":"voiceProcessing","on":true}"#) == .voiceProcessing(true))
        #expect(try cmd(#"{"cmd":"record","on":true,"codec":"prores"}"#) == .record(on: true, codec: .prores))
        #expect(try cmd(#"{"cmd":"record","on":false}"#) == .record(on: false, codec: nil))
        #expect(try cmd(#"{"cmd":"effect","blur":0.6}"#) == .effect(blur: 0.6))
        #expect(try cmd(#"{"cmd":"screenDim","on":false}"#) == .screenDim(false))
    }

    @Test func unknownAndIncompleteAreIgnored() throws {
        #expect(try cmd(#"{"cmd":"teleport","to":"mars"}"#) == .unknown("teleport"))
        #expect(try cmd(#"{"cmd":"demand"}"#) == .unknown("demand"))
        #expect(try cmd(#"{"cmd":"lens","id":"macro"}"#) == .unknown("lens"))
        #expect(try cmd(#"{"cmd":"focus","mode":"tap"}"#) == .unknown("focus"))
        #expect(try cmd(#"{"cmd":"whiteBalance","mode":"point"}"#) == .unknown("whiteBalance"))
        #expect(try cmd(#"{"cmd":"record","on":true,"codec":"raw"}"#) == .unknown("record"))
        #expect(try cmd(#"{"cmd":"demand","on":true,"extra":[1,2]}"#) == .demand(true))
        #expect(throws: ProtocolError.self) { try cmd(#"{"on":true}"#) }
    }
}

@Suite struct SensorPointTests {
    @Test func rotationsAndMirror() {
        func p(_ x: Double, _ y: Double, _ r: Int, _ m: Bool = false) -> [Double] {
            let s = SensorPoint.fromPicture(x: x, y: y, rotation: r, mirrored: m)
            return [s.x, s.y]
        }
        #expect(p(0.25, 0.75, 0) == [0.25, 0.75])
        #expect(p(0.25, 0.75, 180) == [0.75, 0.25])
        #expect(p(0.25, 0.75, 90) == [0.75, 0.75])
        #expect(p(0.25, 0.75, 270) == [0.25, 0.25])
        #expect(p(0.25, 0.75, 0, true) == [0.75, 0.75])
        #expect(p(-1, 2, 0) == [0, 1])
    }
}
