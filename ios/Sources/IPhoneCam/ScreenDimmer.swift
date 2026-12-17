import UIKit

/// Dims the screen to its minimum after 30 s without a touch (saves power and heat while the phone is a webcam),
/// restores it on the next touch and when the app leaves the foreground.
@MainActor
final class ScreenDimmer {
    var enabled = true { didSet { if !enabled { restore() } } }
    private var saved: CGFloat?
    private var lastTouch = Date()
    private weak var window: UIWindow?

    /// Called every few seconds by the UI.
    func tick(active: Bool) {
        installIfNeeded()
        guard enabled, active, saved == nil, Date().timeIntervalSince(lastTouch) > 30, let screen else { return }
        saved = screen.brightness
        screen.brightness = 0
    }

    func touched() {
        lastTouch = Date()
        restore()
    }

    func restore() {
        guard let b = saved else { return }
        saved = nil
        screen?.brightness = b
    }

    private var screen: UIScreen? { window?.windowScene?.screen }

    private func installIfNeeded() {
        guard window == nil else { return }
        let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
        guard let w = scenes.flatMap(\.windows).first(where: \.isKeyWindow) ?? scenes.first?.windows.first else { return }
        let watcher = TouchWatcher { [weak self] in self?.touched() }
        w.addGestureRecognizer(watcher)
        window = w
    }
}

/// Sees every touch in the window without taking part in gesture handling.
private final class TouchWatcher: UIGestureRecognizer, UIGestureRecognizerDelegate {
    private let onTouch: @MainActor () -> Void

    init(onTouch: @escaping @MainActor () -> Void) {
        self.onTouch = onTouch
        super.init(target: nil, action: nil)
        cancelsTouchesInView = false
        delaysTouchesBegan = false
        delaysTouchesEnded = false
        delegate = self
    }

    override func touchesBegan(_ touches: Set<UITouch>, with event: UIEvent) {
        onTouch()
        state = .failed
    }

    func gestureRecognizer(_ g: UIGestureRecognizer, shouldRecognizeSimultaneouslyWith other: UIGestureRecognizer) -> Bool {
        true
    }
}
