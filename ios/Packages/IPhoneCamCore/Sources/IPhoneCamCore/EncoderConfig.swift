import Foundation

public struct EncoderConfig: Equatable, Sendable {
    /// Average bit rate, bits per second.
    public var bitrate: Int
    /// Frames between keyframes (a keyframe every 2 s).
    public var keyframeInterval: Int

    /// Bit rate per format; portrait sizes (w < h) use the landscape row. Formats outside the table get about
    /// 0.12 bit per pixel per frame.
    public static func forFormat(w: Int, h: Int, fps: Int) -> EncoderConfig {
        let long = max(w, h), short = min(w, h)
        let mbps: Double = switch (long, short, fps) {
        case (1280, 720, 30): 4
        case (1920, 1080, 30): 8
        case (1920, 1080, 60): 12
        case (3840, 2160, 30): 30
        case (3840, 2160, 60): 45
        default: max(1, (Double(long * short * fps) * 0.12 / 1e6 * 2).rounded() / 2)
        }
        return EncoderConfig(bitrate: Int(mbps * 1_000_000), keyframeInterval: max(1, fps * 2))
    }

    /// The `bitrate` command: 0 = automatic (the table).
    public static func forFormat(w: Int, h: Int, fps: Int, overrideMbps: Double) -> EncoderConfig {
        var c = forFormat(w: w, h: h, fps: fps)
        if overrideMbps > 0 { c.bitrate = Int(overrideMbps * 1_000_000) }
        return c
    }
}
