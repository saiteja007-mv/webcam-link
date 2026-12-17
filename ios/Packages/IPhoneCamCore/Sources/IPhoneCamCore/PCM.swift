import Foundation

public enum PCM {
    public static let sampleRate = 48_000
    /// 10 ms packets (§7).
    public static let packetFrames = 480

    /// Float −1…1 → signed 16-bit, clamped and rounded.
    public static func s16(_ samples: UnsafeBufferPointer<Float>) -> [Int16] {
        samples.map { Int16((min(max($0, -1), 1) * 32767).rounded()) }
    }

    /// Little-endian bytes of the samples.
    public static func bytes(_ samples: ArraySlice<Int16>) -> Data {
        var d = Data(capacity: samples.count * 2)
        for s in samples { Swift.withUnsafeBytes(of: s.littleEndian) { d.append(contentsOf: $0) } }
        return d
    }
}

/// Cuts a stream of sample buffers of any size into exact 480-frame packets, carrying the rest into the next push.
/// Packet times follow the first sample of the run, so they stay sample-accurate across pushes.
public struct PCMChunker: Sendable {
    public let channels: Int
    private var carry: [Int16] = []
    /// Time of the first sample of the current run and how many frames of it went out already.
    private var runStartUs: Int64 = 0
    private var runFramesOut: Int64 = 0

    public init(channels: Int = 1) { self.channels = channels }

    /// `samples` interleaved, `ptsUs` = time of its first frame. A jump of more than 20 ms from the expected time
    /// (a gap or a restart) drops the partial packet and starts a new run.
    public mutating func push(_ samples: [Int16], ptsUs: Int64) -> [(ptsUs: Int64, pcm: Data)] {
        let expected = runStartUs + Self.us(runFramesOut + Int64(carry.count / channels))
        if carry.isEmpty && runFramesOut == 0 || abs(ptsUs - expected) > 20_000 {
            carry.removeAll(keepingCapacity: true)
            runStartUs = ptsUs
            runFramesOut = 0
        }
        carry.append(contentsOf: samples)
        let packet = PCM.packetFrames * channels
        var out: [(Int64, Data)] = []
        var i = 0
        while carry.count - i >= packet {
            out.append((runStartUs + Self.us(runFramesOut), PCM.bytes(carry[i..<(i + packet)])))
            runFramesOut += Int64(PCM.packetFrames)
            i += packet
        }
        carry.removeFirst(i)
        return out
    }

    private static func us(_ frames: Int64) -> Int64 { frames * 1_000_000 / Int64(PCM.sampleRate) }
}
