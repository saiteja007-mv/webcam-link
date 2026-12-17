import Foundation

/// Maps a point in the sent picture (0–1, top-left origin) to the camera's point-of-interest space (0–1 in the
/// unrotated sensor image). `rotation` is the connection's clockwise videoRotationAngle; the mirror is applied after it.
public enum SensorPoint {
    public static func fromPicture(x: Double, y: Double, rotation: Int, mirrored: Bool) -> (x: Double, y: Double) {
        let px = mirrored ? 1 - x : x, py = y
        let p: (Double, Double) = switch ((rotation % 360) + 360) % 360 {
        case 90: (py, 1 - px)
        case 180: (1 - px, 1 - py)
        case 270: (1 - py, px)
        default: (px, py)
        }
        return (min(max(p.0, 0), 1), min(max(p.1, 0), 1))
    }
}
