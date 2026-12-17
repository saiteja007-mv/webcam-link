import IPhoneCamCore
import Synchronization

/// The one PhoneState (§9), written by the app, the media engine and the server; listeners hear every change.
final class StateStore: Sendable {
    private let state = Mutex(PhoneState())
    private let listeners = Mutex<[@Sendable (PhoneState) -> Void]>([])

    var snapshot: PhoneState { state.withLock { $0 } }

    func update(_ change: (inout PhoneState) -> Void) {
        let (changed, now) = state.withLock { s -> (Bool, PhoneState) in
            let old = s
            change(&s)
            return (s != old, s)
        }
        guard changed else { return }
        for listener in listeners.withLock({ $0 }) { listener(now) }
    }

    func observe(_ listener: @escaping @Sendable (PhoneState) -> Void) {
        listeners.withLock { $0.append(listener) }
    }
}
