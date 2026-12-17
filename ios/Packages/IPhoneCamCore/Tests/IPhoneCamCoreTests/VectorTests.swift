import Foundation
import Testing
@testable import IPhoneCamCore

/// Every value in protocol/test-vectors.json (shared with the Windows tests).
struct Vectors: Decodable {
    struct Key: Decodable { var d: String, pub: String, id: String }
    struct SealedFrame: Decodable { var dir: String, type: UInt8, payload: String, frame: String }
    struct Plain: Decodable { var type: UInt8, payload: String, frame: String }
    struct Video: Decodable { var ptsUs: Int64, flags: UInt8, annexB: String, payload: String }
    struct Audio: Decodable { var ptsUs: Int64, channels: Int, pcm: String, payload: String }
    var phone: Key, pc: Key
    var z: String, code: String, pairKey: String
    var nonceC: String, nonceP: String, keyC2P: String, keyP2C: String
    var frames: [SealedFrame]
    var plainFrame: Plain
    var video: Video
    var audio: Audio

    static func load() throws -> Vectors {
        // ios/Packages/IPhoneCamCore/Tests/IPhoneCamCoreTests/VectorTests.swift → repo root
        var url = URL(fileURLWithPath: #filePath)
        for _ in 0..<6 { url.deleteLastPathComponent() }
        url.appendPathComponent("protocol/test-vectors.json")
        return try JSONDecoder().decode(Vectors.self, from: Data(contentsOf: url))
    }
}

func hex(_ s: String) -> Data {
    var d = Data(capacity: s.count / 2)
    var i = s.startIndex
    while i < s.endIndex {
        let j = s.index(i, offsetBy: 2)
        d.append(UInt8(s[i..<j], radix: 16)!)
        i = j
    }
    return d
}

@Suite struct VectorTests {
    let v: Vectors
    let phone: Identity
    let pc: Identity

    init() throws {
        v = try Vectors.load()
        phone = try Identity(rawPrivate: hex(v.phone.d))
        pc = try Identity(rawPrivate: hex(v.pc.d))
    }

    @Test func identities_matchPublicKeysAndIds() {
        #expect(phone.publicX963 == hex(v.phone.pub))
        #expect(phone.id == v.phone.id)
        #expect(pc.publicX963 == hex(v.pc.pub))
        #expect(pc.id == v.pc.id)
        #expect(Identity.deviceId(hex(v.pc.pub)) == v.pc.id)
    }

    @Test func ecdh_bothSidesGetZ() throws {
        #expect(try phone.agree(hex(v.pc.pub)) == hex(v.z))
        #expect(try pc.agree(hex(v.phone.pub)) == hex(v.z))
        #expect(throws: ProtocolError.self) { try phone.agree(Data(hex(v.pc.pub).dropFirst())) }
    }

    @Test func pairingCode_andPairKey() {
        #expect(Pairing.code(phonePub: hex(v.phone.pub), pcPub: hex(v.pc.pub)) == v.code)
        #expect(Pairing.pairKey(z: hex(v.z), phonePub: hex(v.phone.pub), pcPub: hex(v.pc.pub)) == hex(v.pairKey))
    }

    @Test func sessionKeys() {
        let k = SessionCrypto.deriveKeys(pairKey: hex(v.pairKey), nonceC: hex(v.nonceC), nonceP: hex(v.nonceP))
        #expect(k.c2p == hex(v.keyC2P))
        #expect(k.p2c == hex(v.keyP2C))
    }

    @Test func sealedFrames_sealAndOpenInOrder() throws {
        var phoneSide = SessionCrypto(pairKey: hex(v.pairKey), nonceC: hex(v.nonceC), nonceP: hex(v.nonceP), isPC: false)
        var pcSide = SessionCrypto(pairKey: hex(v.pairKey), nonceC: hex(v.nonceC), nonceP: hex(v.nonceP), isPC: true)
        for f in v.frames {
            let type = try #require(MsgType(rawValue: f.type))
            let frame = hex(f.frame)
            if f.dir == "p2c" {
                #expect(try phoneSide.seal(type, hex(f.payload)) == frame)
                let opened = try pcSide.open(frame.dropFirst(4))
                #expect(opened.type == f.type)
                #expect(opened.payload == hex(f.payload))
            } else {
                #expect(try pcSide.seal(type, hex(f.payload)) == frame)
                let opened = try phoneSide.open(frame.dropFirst(4))
                #expect(opened.type == f.type)
                #expect(opened.payload == hex(f.payload))
            }
        }
    }

    @Test func open_rejectsTamperReplayAndSkip() throws {
        let p2c = v.frames.filter { $0.dir == "p2c" }.map { Data(hex($0.frame).dropFirst(4)) }
        var pcSide = SessionCrypto(pairKey: hex(v.pairKey), nonceC: hex(v.nonceC), nonceP: hex(v.nonceP), isPC: true)
        var tampered = p2c[0]
        tampered[5] ^= 1
        #expect(throws: ProtocolError.openFailed) { try pcSide.open(tampered) }
        #expect(throws: ProtocolError.openFailed) { try pcSide.open(p2c[1]) } // skipped frame 0
        _ = try pcSide.open(p2c[0])
        #expect(throws: ProtocolError.openFailed) { try pcSide.open(p2c[0]) } // replay
        _ = try pcSide.open(p2c[1])
    }

    @Test func framesParse_fromOneStream() throws {
        var parser = FrameParser()
        let stream = v.frames.reduce(Data()) { $0 + hex($1.frame) }
        let bodies = try parser.append(stream)
        #expect(bodies == v.frames.map { Data(hex($0.frame).dropFirst(4)) })
    }

    @Test func plainFrame_helloPc() throws {
        let payload = hex(v.plainFrame.payload)
        #expect(Frame.encodePlain(.helloPc, payload) == hex(v.plainFrame.frame))
        let body = Data(hex(v.plainFrame.frame).dropFirst(4))
        let plain = try Frame.decodePlain(body)
        #expect(plain.type == MsgType.helloPc.rawValue)
        let hello = try JSON.decode(HelloPc.self, plain.payload)
        #expect(hello.v == 1)
        #expect(hello.pcId == v.pc.id)
        #expect(hello.pcName == "BOBBY")
        #expect(Data(base64Encoded: hello.nonce) == hex(v.nonceC))
        #expect(Data(base64Encoded: hello.pub) == hex(v.pc.pub))
    }

    @Test func videoAndAudioPayloads() throws {
        let video = VideoPayload.build(ptsUs: v.video.ptsUs, key: v.video.flags & 1 != 0, hevc: v.video.flags & 2 != 0,
                                       annexB: hex(v.video.annexB))
        #expect(video == hex(v.video.payload))
        let pv = try VideoPayload.parse(video)
        #expect(pv.ptsUs == v.video.ptsUs && pv.key && pv.hevc && !pv.tenBit && pv.annexB == hex(v.video.annexB))

        let audio = AudioPayload.build(ptsUs: v.audio.ptsUs, channels: v.audio.channels, pcm: hex(v.audio.pcm))
        #expect(audio == hex(v.audio.payload))
        let pa = try AudioPayload.parse(audio)
        #expect(pa.ptsUs == v.audio.ptsUs && pa.channels == 1 && pa.pcm.count == PCM.packetFrames * 2)
    }

    @Test func stateControlAndPingPayloads() throws {
        var state = PhoneState()
        state.activeLens = "wide"
        state.streaming = false
        #expect(try JSON.encode(state) == hex(v.frames[0].payload))
        #expect(try JSON.decode(PhoneState.self, hex(v.frames[0].payload)) == state)
        #expect(try JSON.decode(Ping.self, hex(v.frames[1].payload)).t == 1000)
        #expect(try ControlCommand.decode(hex(v.frames[4].payload)) == .demand(true))
    }

    @Test func beginModes() throws {
        #expect(MsgType.begin.rawValue == 0x05)
        #expect(try JSON.decode(Begin.self, Data(#"{"mode":"resume"}"#.utf8)) == Begin(mode: .resume))
        #expect(try JSON.decode(Begin.self, Data(#"{"mode":"pair"}"#.utf8)) == Begin(mode: .pair))
        #expect(try JSON.encode(Begin(mode: .pair)) == Data(#"{"mode":"pair"}"#.utf8))
        #expect(throws: ProtocolError.self) { try JSON.decode(Begin.self, Data(#"{"mode":"later"}"#.utf8)) }
    }
}
