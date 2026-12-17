import Foundation

/// One device format, reduced to what the choice needs.
public struct FormatCandidate: Equatable, Sendable {
    public var w: Int, h: Int, maxFps: Double
    public init(w: Int, h: Int, maxFps: Double) { self.w = w; self.h = h; self.maxFps = maxFps }
}

public enum FormatChooser {
    /// Index of the best candidate for `wanted` ("the closest it can do", §8 `format`), nil if there are none.
    /// Order of preference: exact size, then enough fps, then 16:9, then the nearest pixel count; among equals, the
    /// smallest max fps that is enough (the unbinned one, usually), else the highest max fps.
    public static func choose(_ wanted: VideoFormat, from candidates: [FormatCandidate]) -> Int? {
        let fps = Double(wanted.fps), area = Double(wanted.w * wanted.h)
        func key(_ c: FormatCandidate) -> (Int, Double, Double) {
            let exact = c.w == wanted.w && c.h == wanted.h
            let enough = c.maxFps >= fps - 0.5
            let wide = c.w * 9 == c.h * 16
            let rank = (exact ? 0 : 4) + (enough ? 0 : 2) + (wide ? 0 : 1)
            return (rank, abs(Double(c.w * c.h) - area), enough ? c.maxFps : -c.maxFps)
        }
        return candidates.indices.min { key(candidates[$0]) < key(candidates[$1]) }
    }

    /// The offered formats (§9) this device can deliver at full size and frame rate.
    public static func supported(_ candidates: [FormatCandidate]) -> [VideoFormat] {
        VideoFormat.offered.filter { f in
            candidates.contains { $0.w == f.w && $0.h == f.h && $0.maxFps >= Double(f.fps) - 0.5 }
        }
    }
}
