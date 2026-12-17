#if canImport(CryptoKit)
import CryptoKit
#else
import Crypto
#endif
import Foundation

/// A device's P-256 key-agreement key (§4). Holds only bytes so it is trivially Sendable.
public struct Identity: Sendable, Equatable {
    public let rawPrivate: Data
    /// X9.63 uncompressed point, 65 bytes (`04 ‖ X ‖ Y`).
    public let publicX963: Data
    public let id: String

    public init(rawPrivate: Data) throws {
        self.init(key: try P256.KeyAgreement.PrivateKey(rawRepresentation: rawPrivate))
    }

    public static func create() -> Identity { Identity(key: P256.KeyAgreement.PrivateKey()) }

    private init(key: P256.KeyAgreement.PrivateKey) {
        rawPrivate = key.rawRepresentation
        publicX963 = key.publicKey.x963Representation
        id = Identity.deviceId(publicX963)
    }

    /// Lowercase hex of the first 8 bytes of SHA-256(public key).
    public static func deviceId(_ publicX963: Data) -> String {
        SHA256.hash(data: publicX963).prefix(8).hex
    }

    /// Raw ECDH shared secret Z (32-byte x-coordinate).
    public func agree(_ peerX963: Data) throws -> Data {
        guard peerX963.count == 65, peerX963.first == 0x04 else { throw ProtocolError.malformed("bad public key") }
        let key = try P256.KeyAgreement.PrivateKey(rawRepresentation: rawPrivate)
        let peer = try P256.KeyAgreement.PublicKey(x963Representation: peerX963)
        return try key.sharedSecretFromKeyAgreement(with: peer).withUnsafeBytes { Data($0) }
    }
}

public enum Pairing {
    /// Six-digit code both sides show: (u32 BE of SHA-256(phonePub ‖ pcPub)[0..4]) mod 1 000 000.
    public static func code(phonePub: Data, pcPub: Data) -> String {
        let h = Array(SHA256.hash(data: phonePub + pcPub))
        let v = UInt32(h[0]) << 24 | UInt32(h[1]) << 16 | UInt32(h[2]) << 8 | UInt32(h[3])
        let s = String(v % 1_000_000)
        return String(repeating: "0", count: 6 - s.count) + s
    }

    /// HKDF-SHA256(ikm = Z, salt = "iphonecam-pair-v1", info = phonePub ‖ pcPub, 32 bytes).
    public static func pairKey(z: Data, phonePub: Data, pcPub: Data) -> Data {
        HKDF<SHA256>.deriveKey(inputKeyMaterial: SymmetricKey(data: z), salt: Data("iphonecam-pair-v1".utf8),
                               info: phonePub + pcPub, outputByteCount: 32).withUnsafeBytes { Data($0) }
    }
}

extension Sequence where Element == UInt8 {
    var hex: String {
        let digits = Array("0123456789abcdef".utf8)
        var out: [UInt8] = []
        for b in self { out.append(digits[Int(b >> 4)]); out.append(digits[Int(b & 0xF)]) }
        return String(decoding: out, as: UTF8.self)
    }
}
