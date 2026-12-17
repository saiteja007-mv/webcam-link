import Foundation
import IPhoneCamCore
import Security

struct PairedPC: Codable, Identifiable, Hashable, Sendable {
    var id: String
    var name: String
    var key: Data
}

/// Identity key and pair keys in the Keychain (generic passwords, after first unlock, this device only).
enum KeyStore {
    // Keychain label only, kept from the "iPhone Cam" name on purpose. Items are also scoped to the app's bundle
    // ID, so the renamed app (com.saiteja.webcamlink) starts with a new identity and its PCs pair once more;
    // the old app's items can't be read from here, whatever this string says.
    private static let service = "com.saiteja.iphonecam"
    private static let pcPrefix = "pc."

    /// Loaded once; created and saved on first launch. A Keychain that can't be read or written stops the app:
    /// carrying on with a fresh identity would silently break every pairing.
    static let identity: Identity = {
        let (raw, status) = read("identity")
        if let raw {
            guard let id = try? Identity(rawPrivate: raw) else { fatalError("Keychain identity is corrupt") }
            return id
        }
        guard status == errSecItemNotFound else { fatalError("Keychain read failed: \(status)") }
        let id = Identity.create()
        let saved = write("identity", id.rawPrivate)
        guard saved == errSecSuccess else { fatalError("Keychain could not store the identity: \(saved)") }
        return id
    }()

    static func pairedPC(_ pcId: String) -> PairedPC? {
        read(pcPrefix + pcId).data.flatMap { try? JSONDecoder().decode(PairedPC.self, from: $0) }
    }

    /// Replaces any old key for that PC. False when the Keychain refused it.
    @discardableResult
    static func save(_ pc: PairedPC) -> Bool {
        guard let data = try? JSONEncoder().encode(pc) else { return false }
        return write(pcPrefix + pc.id, data) == errSecSuccess
    }

    static func forget(_ pcId: String) { delete(pcPrefix + pcId) }

    static func pairedPCs() -> [PairedPC] {
        let query: [CFString: Any] = [kSecClass: kSecClassGenericPassword, kSecAttrService: service,
                                      kSecMatchLimit: kSecMatchLimitAll, kSecReturnAttributes: true, kSecReturnData: true]
        var result: CFTypeRef?
        guard SecItemCopyMatching(query as CFDictionary, &result) == errSecSuccess,
              let items = result as? [[CFString: Any]] else { return [] }
        return items.compactMap { item in
            guard let account = item[kSecAttrAccount] as? String, account.hasPrefix(pcPrefix),
                  let data = item[kSecValueData] as? Data else { return nil }
            return try? JSONDecoder().decode(PairedPC.self, from: data)
        }.sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    private static func base(_ account: String) -> [CFString: Any] {
        [kSecClass: kSecClassGenericPassword, kSecAttrService: service, kSecAttrAccount: account]
    }

    private static func read(_ account: String) -> (data: Data?, status: OSStatus) {
        var q = base(account)
        q[kSecReturnData] = true
        q[kSecMatchLimit] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(q as CFDictionary, &result)
        return (status == errSecSuccess ? result as? Data : nil, status)
    }

    private static func write(_ account: String, _ data: Data) -> OSStatus {
        let attrs: [CFString: Any] = [kSecValueData: data,
                                      kSecAttrAccessible: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly]
        let status = SecItemUpdate(base(account) as CFDictionary, attrs as CFDictionary)
        guard status == errSecItemNotFound else { return status }
        return SecItemAdd(base(account).merging(attrs) { $1 } as CFDictionary, nil)
    }

    private static func delete(_ account: String) { SecItemDelete(base(account) as CFDictionary) }
}
