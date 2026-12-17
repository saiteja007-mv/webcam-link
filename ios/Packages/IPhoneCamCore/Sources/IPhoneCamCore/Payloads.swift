import Foundation

/// §6: u64 BE ptsUs ‖ u8 flags ‖ Annex-B access unit. flags: bit 0 keyframe, bit 1 HEVC, bit 2 10-bit.
public enum VideoPayload {
    public static func build(ptsUs: Int64, key: Bool, hevc: Bool, annexB: Data) -> Data {
        var d = Data(capacity: 9 + annexB.count)
        d.appendBE(UInt64(bitPattern: ptsUs))
        d.append((key ? 1 : 0) | (hevc ? 2 : 0))
        d.append(annexB)
        return d
    }

    public static func parse(_ p: Data) throws -> (ptsUs: Int64, key: Bool, hevc: Bool, tenBit: Bool, annexB: Data) {
        guard p.count >= 9 else { throw ProtocolError.malformed("video payload too short") }
        let flags = p[p.startIndex + 8]
        return (Int64(bitPattern: p.readBE(UInt64.self, at: 0)), flags & 1 != 0, flags & 2 != 0, flags & 4 != 0,
                Data(p.dropFirst(9)))
    }
}

/// §7: u64 BE ptsUs ‖ u8 channels ‖ s16le PCM, 48 kHz, interleaved.
public enum AudioPayload {
    public static func build(ptsUs: Int64, channels: Int, pcm: Data) -> Data {
        var d = Data(capacity: 9 + pcm.count)
        d.appendBE(UInt64(bitPattern: ptsUs))
        d.append(UInt8(channels))
        d.append(pcm)
        return d
    }

    public static func parse(_ p: Data) throws -> (ptsUs: Int64, channels: Int, pcm: Data) {
        guard p.count >= 9 else { throw ProtocolError.malformed("audio payload too short") }
        let ch = Int(p[p.startIndex + 8])
        guard (1...2).contains(ch) else { throw ProtocolError.malformed("bad channel count") }
        return (Int64(bitPattern: p.readBE(UInt64.self, at: 0)), ch, Data(p.dropFirst(9)))
    }
}
