import Foundation

/// A landscape capture format (w ≥ h for every format we offer).
public struct VideoFormat: Codable, Hashable, Sendable, CustomStringConvertible {
    public var w: Int
    public var h: Int
    public var fps: Int
    public init(w: Int, h: Int, fps: Int) { self.w = w; self.h = h; self.fps = fps }

    public static let hd720p30 = VideoFormat(w: 1280, h: 720, fps: 30)
    public static let hd1080p30 = VideoFormat(w: 1920, h: 1080, fps: 30)
    public static let hd1080p60 = VideoFormat(w: 1920, h: 1080, fps: 60)
    public static let uhd4kp30 = VideoFormat(w: 3840, h: 2160, fps: 30)
    public static let uhd4kp60 = VideoFormat(w: 3840, h: 2160, fps: 60)
    /// The formats the phone offers (§9), when the lens can do them.
    public static let offered: [VideoFormat] = [.hd720p30, .hd1080p30, .hd1080p60, .uhd4kp30, .uhd4kp60]

    public var description: String { "\(h)p\(fps)" }
}

public enum ThermalState: String, Codable, Sendable {
    case nominal, fair, serious, critical
}

/// State, phone → PC (§9). Every key is optional; nil keys are left out of the JSON.
public struct PhoneState: Codable, Equatable, Sendable {
    public struct Size: Codable, Equatable, Sendable {
        public var w: Int, h: Int
        public init(w: Int, h: Int) { self.w = w; self.h = h }
    }
    public struct Lens: Codable, Equatable, Sendable {
        public var id: String, name: String, minZoom: Double, maxZoom: Double
        public init(id: String, name: String, minZoom: Double, maxZoom: Double) {
            self.id = id; self.name = name; self.minZoom = minZoom; self.maxZoom = maxZoom
        }
    }
    public struct Focus: Codable, Equatable, Sendable {
        public var mode: String, position: Double?
        public init(mode: String, position: Double?) { self.mode = mode; self.position = position }
    }
    public struct Exposure: Codable, Equatable, Sendable {
        public var mode: String
        public var bias: Double?, iso: Double?, shutterUs: Double?
        public var minIso: Double?, maxIso: Double?, minShutterUs: Double?, maxShutterUs: Double?
        public var minBias: Double?, maxBias: Double?
        public init(mode: String) { self.mode = mode }
    }
    public struct WhiteBalance: Codable, Equatable, Sendable {
        public var mode: String, kelvin: Double?
        public init(mode: String, kelvin: Double?) { self.mode = mode; self.kelvin = kelvin }
    }
    public struct Torch: Codable, Equatable, Sendable {
        public var on: Bool, available: Bool
        public init(on: Bool, available: Bool) { self.on = on; self.available = available }
    }
    public struct Mic: Codable, Equatable, Sendable {
        public var channels: Int
        public init(channels: Int) { self.channels = channels }
    }
    public struct Recording: Codable, Equatable, Sendable {
        public var on: Bool, codec: String, seconds: Int
        /// Set when the asked-for codec was not available and another one is used.
        public var note: String?
        public init(on: Bool, codec: String, seconds: Int, note: String? = nil) {
            self.on = on; self.codec = codec; self.seconds = seconds; self.note = note
        }
    }
    public struct Effect: Codable, Equatable, Sendable {
        public var blur: Double
        public init(blur: Double) { self.blur = blur }
    }
    public struct StepDown: Codable, Equatable, Sendable {
        public var from: VideoFormat, to: VideoFormat?, reason: String
        public init(from: VideoFormat, to: VideoFormat?, reason: String) { self.from = from; self.to = to; self.reason = reason }
    }

    public var appVersion: String?
    public var streaming: Bool?
    public var codec: String?
    public var lenses: [Lens]?
    public var activeLens: String?
    public var formats: [VideoFormat]?
    public var activeFormat: VideoFormat?
    public var sentSize: Size?
    public var bitrateMbps: Double?
    public var zoom: Double?
    public var focus: Focus?
    public var exposure: Exposure?
    public var whiteBalance: WhiteBalance?
    public var stabilization: Bool?
    public var torch: Torch?
    public var mirror: Bool?
    public var orientation: String?
    public var voiceProcessing: Bool?
    public var mic: Mic?
    public var recording: Recording?
    public var effect: Effect?
    public var thermal: ThermalState?
    public var battery: Double?
    public var charging: Bool?
    public var paused: Bool?
    public var stepDown: StepDown?

    public init() {}
}
