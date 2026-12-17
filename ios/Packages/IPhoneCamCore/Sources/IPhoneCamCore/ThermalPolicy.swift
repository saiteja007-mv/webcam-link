import Foundation

/// §9 step-down, phone side. Never steps up by itself.
public enum ThermalPolicy {
    /// The format to run at this thermal state, or nil to stop the camera (critical).
    /// serious: 4K60 → 4K30, 4K30 → 1080p30, 1080p60 → 1080p30; everything else unchanged.
    public static func next(_ current: VideoFormat, thermal: ThermalState) -> VideoFormat? {
        switch thermal {
        case .nominal, .fair:
            return current
        case .critical:
            return nil
        case .serious:
            switch (current.w, current.h, current.fps) {
            case (3840, 2160, 60): return .uhd4kp30
            case (3840, 2160, 30): return .hd1080p30
            case (1920, 1080, 60): return .hd1080p30
            default: return current
            }
        }
    }
}
