import CoreMotion
import UIKit

/// Turns the interface to match how the phone is physically held: portrait, landscape left or landscape right
/// (never upside down). Reads gravity from the accelerometer, so it also works with Portrait Orientation Lock on,
/// which otherwise keeps a phone on a landscape stand in the portrait layout. The app allows only the chosen
/// orientation (AppDelegate below), so the system can't turn it back. The outgoing stream's rotation is set
/// separately (MediaEngine) and is not affected.
@MainActor
final class InterfaceRotator {
    static var allowed: UIInterfaceOrientationMask = [.portrait, .landscapeLeft, .landscapeRight]
    private let motion = CMMotionManager()

    func start() {
        guard motion.isAccelerometerAvailable, !motion.isAccelerometerActive else { return }
        motion.accelerometerUpdateInterval = 0.25
        motion.startAccelerometerUpdates(to: .main) { [weak self] data, _ in
            guard let a = data?.acceleration else { return }
            MainActor.assumeIsolated { self?.update(x: a.x, y: a.y) }
        }
    }

    /// Gravity in device axes (g): upright portrait reads y ≈ −1; top of the phone to the left reads x ≈ −1, which is
    /// UIDeviceOrientation.landscapeLeft = interface .landscapeRight. Flat, upside down or in between keeps the current one.
    private func update(x: Double, y: Double) {
        let want: UIInterfaceOrientation
        if abs(x) > 0.6, abs(x) > abs(y) + 0.3 {
            want = x < 0 ? .landscapeRight : .landscapeLeft
        } else if y < -0.6, abs(y) > abs(x) + 0.3 {
            want = .portrait
        } else {
            return
        }
        let mask: UIInterfaceOrientationMask = switch want {
        case .landscapeRight: .landscapeRight
        case .landscapeLeft: .landscapeLeft
        default: .portrait
        }
        let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
        if mask != Self.allowed {
            Self.allowed = mask
            for scene in scenes {
                scene.windows.first?.rootViewController?.setNeedsUpdateOfSupportedInterfaceOrientations()
            }
        }
        for scene in scenes where scene.effectiveGeometry.interfaceOrientation != want {
            scene.requestGeometryUpdate(.iOS(interfaceOrientations: mask)) { _ in }
        }
    }
}

final class AppDelegate: NSObject, UIApplicationDelegate {
    func application(_ application: UIApplication,
                     supportedInterfaceOrientationsFor window: UIWindow?) -> UIInterfaceOrientationMask {
        InterfaceRotator.allowed
    }
}
