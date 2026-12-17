import Foundation

/// PC → phone, plaintext (§4 step 1).
public struct HelloPc: Codable, Sendable, Equatable {
    public var v: Int
    public var pcId: String
    public var pcName: String
    public var nonce: String
    public var pub: String
}

/// Phone → PC, plaintext (§4 step 2).
public struct HelloPhone: Codable, Sendable, Equatable {
    public var v: Int
    public var sender: String
    public var phoneId: String
    public var phoneName: String
    public var model: String
    public var appVersion: String
    public var nonce: String
    public var pub: String
    public var paired: Bool

    public init(v: Int = 1, sender: String = "ios", phoneId: String, phoneName: String, model: String,
                appVersion: String, nonce: String, pub: String, paired: Bool) {
        self.v = v; self.sender = sender; self.phoneId = phoneId; self.phoneName = phoneName; self.model = model
        self.appVersion = appVersion; self.nonce = nonce; self.pub = pub; self.paired = paired
    }
}

/// PC → phone, plaintext, after HelloPhone (§4 step 3): resume with the stored pair key, or pair again.
public struct Begin: Codable, Sendable, Equatable {
    public enum Mode: String, Codable, Sendable { case resume, pair }
    public var mode: Mode
    public init(mode: Mode) { self.mode = mode }
}

public struct PairConfirm: Codable, Sendable, Equatable {
    public var ok: Bool
    public init(ok: Bool) { self.ok = ok }
}

/// §10. Codes: busy, version, identity, pair_rejected, protocol, internal.
public struct ErrorMsg: Codable, Sendable, Equatable {
    public var code: String
    public var text: String?
    public init(code: String, text: String) { self.code = code; self.text = text }
}

public struct Ping: Codable, Sendable, Equatable {
    public var t: Int64
}

public struct Pong: Codable, Sendable, Equatable {
    public var t: Int64
    public var phoneT: Int64
    public init(t: Int64, phoneT: Int64) { self.t = t; self.phoneT = phoneT }
}

/// camelCase JSON; unknown keys are ignored by the synthesized decoders (§3).
public enum JSON {
    public static func encode<T: Encodable>(_ value: T) throws -> Data {
        let e = JSONEncoder()
        e.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        return try e.encode(value)
    }

    public static func decode<T: Decodable>(_ type: T.Type, _ data: Data) throws -> T {
        do { return try JSONDecoder().decode(type, from: data) } catch {
            throw ProtocolError.malformed("bad \(T.self) JSON")
        }
    }
}
