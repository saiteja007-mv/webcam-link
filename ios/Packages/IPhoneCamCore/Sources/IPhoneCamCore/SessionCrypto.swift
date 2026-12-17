#if canImport(CryptoKit)
import CryptoKit
#else
import Crypto
#endif
import Foundation

/// Per-session AES-256-GCM framing (§2, §4). One value per connection; seal and send in the same serial order.
public struct SessionCrypto: Sendable {
    private let sendKey: Data
    private let recvKey: Data
    private var sendCounter: UInt64 = 0
    private var recvCounter: UInt64 = 0

    public init(pairKey: Data, nonceC: Data, nonceP: Data, isPC: Bool) {
        let keys = Self.deriveKeys(pairKey: pairKey, nonceC: nonceC, nonceP: nonceP)
        sendKey = isPC ? keys.c2p : keys.p2c
        recvKey = isPC ? keys.p2c : keys.c2p
    }

    public static func deriveKeys(pairKey: Data, nonceC: Data, nonceP: Data) -> (c2p: Data, p2c: Data) {
        let ikm = SymmetricKey(data: pairKey)
        let salt = nonceC + nonceP
        func key(_ info: String) -> Data {
            HKDF<SHA256>.deriveKey(inputKeyMaterial: ikm, salt: salt, info: Data(info.utf8), outputByteCount: 32)
                .withUnsafeBytes { Data($0) }
        }
        return (key("c2p"), key("p2c"))
    }

    /// Whole frame including its length header.
    public mutating func seal(_ type: MsgType, _ payload: Data) throws -> Data {
        let n = 1 + payload.count + 16
        guard n <= Frame.maxLength else { throw ProtocolError.malformed("payload too large") }
        var header = Data(capacity: 4)
        header.appendBE(UInt32(n))
        var plain = Data(capacity: 1 + payload.count)
        plain.append(type.rawValue)
        plain.append(payload)
        let box = try AES.GCM.seal(plain, using: SymmetricKey(data: sendKey),
                                   nonce: try AES.GCM.Nonce(data: Self.nonce(sendCounter)), authenticating: header)
        sendCounter += 1
        var frame = Data(capacity: 4 + n)
        frame.append(header)
        frame.append(box.ciphertext)
        frame.append(box.tag)
        return frame
    }

    /// Opens a frame body (the bytes after the length header). Only an exact next counter opens.
    public mutating func open(_ body: Data) throws -> (type: UInt8, payload: Data) {
        guard body.count >= 17 else { throw ProtocolError.malformed("encrypted frame too short") }
        let body = Data(body) // zero-based indices
        var header = Data(capacity: 4)
        header.appendBE(UInt32(body.count))
        let plain: Data
        do {
            let box = try AES.GCM.SealedBox(nonce: AES.GCM.Nonce(data: Self.nonce(recvCounter)),
                                            ciphertext: body.prefix(body.count - 16), tag: body.suffix(16))
            plain = try AES.GCM.open(box, using: SymmetricKey(data: recvKey), authenticating: header)
        } catch {
            throw ProtocolError.openFailed
        }
        recvCounter += 1
        guard let type = plain.first else { throw ProtocolError.malformed("empty frame") }
        return (type, Data(plain.dropFirst()))
    }

    /// 4 zero bytes ‖ u64 BE counter.
    private static func nonce(_ counter: UInt64) -> Data {
        var n = Data(count: 4)
        n.appendBE(counter)
        return n
    }
}
