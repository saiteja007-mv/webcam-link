import Foundation

public enum LensID: String, Codable, Sendable, CaseIterable {
    case ultra, wide, tele, front
}

public enum OrientationMode: String, Codable, Sendable, CaseIterable {
    case landscape, landscapeFlipped, portrait, auto
}

public enum RecordCodec: String, Codable, Sendable {
    case hevc, prores, hevcHdr
}

/// Focus and exposure share these modes; white balance has no `point`.
public enum ControlMode: String, Codable, Sendable {
    case auto, locked, manual, point
}

/// Control, PC → phone (§8). Missing fields are nil = "unchanged".
public enum ControlCommand: Equatable, Sendable {
    public struct Focus: Equatable, Sendable {
        public var mode: ControlMode?, position: Double?, x: Double?, y: Double?
        public init(mode: ControlMode?, position: Double? = nil, x: Double? = nil, y: Double? = nil) {
            self.mode = mode; self.position = position; self.x = x; self.y = y
        }
    }
    public struct Exposure: Equatable, Sendable {
        public var mode: ControlMode?, bias: Double?, iso: Double?, shutterUs: Double?, x: Double?, y: Double?
        public init(mode: ControlMode?, bias: Double? = nil, iso: Double? = nil, shutterUs: Double? = nil,
                    x: Double? = nil, y: Double? = nil) {
            self.mode = mode; self.bias = bias; self.iso = iso; self.shutterUs = shutterUs; self.x = x; self.y = y
        }
    }

    case demand(Bool)
    case mic(Bool)
    case format(VideoFormat)
    case lens(LensID)
    case zoom(Double)
    case focus(Focus)
    case exposure(Exposure)
    case whiteBalance(mode: ControlMode?, kelvin: Double?)
    case stabilization(Bool)
    case torch(on: Bool, level: Double?)
    case mirror(Bool)
    case orientation(OrientationMode)
    /// 0 = automatic.
    case bitrate(mbps: Double)
    case keyframe
    case voiceProcessing(Bool)
    case record(on: Bool, codec: RecordCodec?)
    case effect(blur: Double)
    case screenDim(Bool)
    /// Unknown `cmd`, or a known one missing a required field or carrying an unknown value: ignored.
    case unknown(String)

    private struct Raw: Decodable {
        var cmd: String
        var on: Bool?
        var w: Double?, h: Double?, fps: Double?
        var id: String?
        var factor: Double?
        var mode: String?
        var position: Double?, x: Double?, y: Double?
        var bias: Double?, iso: Double?, shutterUs: Double?
        var kelvin: Double?
        var level: Double?
        var mbps: Double?
        var codec: String?
        var blur: Double?
    }

    public static func decode(_ json: Data) throws -> ControlCommand {
        let r = try JSON.decode(Raw.self, json)
        let unknown = ControlCommand.unknown(r.cmd)
        // focus / exposure / whiteBalance: an unknown mode string is a bad value; a missing one means "unchanged".
        let mode = r.mode.flatMap(ControlMode.init(rawValue:))
        if r.mode != nil, mode == nil, ["focus", "exposure", "whiteBalance"].contains(r.cmd) { return unknown }
        switch r.cmd {
        case "demand": return r.on.map { .demand($0) } ?? unknown
        case "mic": return r.on.map { .mic($0) } ?? unknown
        case "format":
            guard let w = r.w, let h = r.h, let fps = r.fps, w > 0, h > 0, fps > 0 else { return unknown }
            return .format(VideoFormat(w: Int(w), h: Int(h), fps: Int(fps.rounded())))
        case "lens": return r.id.flatMap(LensID.init(rawValue:)).map { .lens($0) } ?? unknown
        case "zoom": return r.factor.map { .zoom($0) } ?? unknown
        case "focus": return .focus(Focus(mode: mode, position: r.position, x: r.x, y: r.y))
        case "exposure":
            return .exposure(Exposure(mode: mode, bias: r.bias, iso: r.iso, shutterUs: r.shutterUs, x: r.x, y: r.y))
        case "whiteBalance":
            if mode == .point { return unknown }
            return .whiteBalance(mode: mode, kelvin: r.kelvin)
        case "stabilization": return r.on.map { .stabilization($0) } ?? unknown
        case "torch": return r.on.map { .torch(on: $0, level: r.level) } ?? unknown
        case "mirror": return r.on.map { .mirror($0) } ?? unknown
        case "orientation":
            // `orientation` reuses the `mode` key with its own values.
            return r.mode.flatMap(OrientationMode.init(rawValue:)).map { .orientation($0) } ?? unknown
        case "bitrate": return r.mbps.map { .bitrate(mbps: max(0, $0)) } ?? unknown
        case "keyframe": return .keyframe
        case "voiceProcessing": return r.on.map { .voiceProcessing($0) } ?? unknown
        case "record":
            guard let on = r.on else { return unknown }
            if let c = r.codec, RecordCodec(rawValue: c) == nil { return unknown }
            return .record(on: on, codec: r.codec.flatMap(RecordCodec.init(rawValue:)))
        case "effect": return r.blur.map { .effect(blur: min(max($0, 0), 1)) } ?? unknown
        case "screenDim": return r.on.map { .screenDim($0) } ?? unknown
        default: return unknown
        }
    }
}
