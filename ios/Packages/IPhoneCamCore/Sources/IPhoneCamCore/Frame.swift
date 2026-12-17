import Foundation

/// Message type byte, docs/PROTOCOL.md §3.
public enum MsgType: UInt8, Sendable {
    case helloPc = 0x01, helloPhone = 0x02, pairConfirm = 0x03, error = 0x04, begin = 0x05
    case video = 0x10, audio = 0x11, state = 0x12, control = 0x13, ping = 0x14, pong = 0x15
}

public enum ProtocolError: Error, Equatable, Sendable {
    case frameTooLarge(UInt32)
    case malformed(String)
    /// Bad tag, replay or skipped frame (§2).
    case openFailed
}

/// Frame = u32 BE length ‖ body (§2).
public enum Frame {
    public static let maxLength = 8 << 20

    /// Plaintext frame (handshake only): length ‖ type ‖ JSON.
    public static func encodePlain(_ type: MsgType, _ payload: Data) -> Data {
        var d = Data(capacity: 5 + payload.count)
        d.appendBE(UInt32(1 + payload.count))
        d.append(type.rawValue)
        d.append(payload)
        return d
    }

    /// Plaintext body (bytes after the length header) → type byte and payload.
    public static func decodePlain(_ body: Data) throws -> (type: UInt8, payload: Data) {
        guard let type = body.first else { throw ProtocolError.malformed("empty frame") }
        return (type, Data(body.dropFirst()))
    }
}

/// Incremental reader: append received bytes, get complete frame bodies (the bytes after each length header).
public struct FrameParser: Sendable {
    private var buf: [UInt8] = []
    private var start = 0

    public init() {}

    /// Throws `frameTooLarge` as soon as a header announces more than `Frame.maxLength`; the caller closes.
    public mutating func append(_ data: Data) throws -> [Data] {
        buf.append(contentsOf: data)
        var bodies: [Data] = []
        while buf.count - start >= 4 {
            let n = UInt32(buf[start]) << 24 | UInt32(buf[start + 1]) << 16 | UInt32(buf[start + 2]) << 8 | UInt32(buf[start + 3])
            guard n <= Frame.maxLength else { throw ProtocolError.frameTooLarge(n) }
            let end = start + 4 + Int(n)
            guard buf.count >= end else { break }
            bodies.append(Data(buf[(start + 4)..<end]))
            start = end
        }
        if start == buf.count {
            buf.removeAll(keepingCapacity: true)
            start = 0
        } else if start > buf.count / 2 {
            buf.removeFirst(start)
            start = 0
        }
        return bodies
    }
}

extension Data {
    mutating func appendBE(_ v: UInt32) { Swift.withUnsafeBytes(of: v.bigEndian) { append(contentsOf: $0) } }
    mutating func appendBE(_ v: UInt64) { Swift.withUnsafeBytes(of: v.bigEndian) { append(contentsOf: $0) } }

    /// Big-endian integer at `offset` from the start of this Data (slice-safe).
    func readBE<T: FixedWidthInteger>(_: T.Type, at offset: Int) -> T {
        var v: T = 0
        for i in 0..<MemoryLayout<T>.size { v = v << 8 | T(self[startIndex + offset + i]) }
        return v
    }
}
