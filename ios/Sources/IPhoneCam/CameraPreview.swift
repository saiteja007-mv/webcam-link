import AVFoundation
import IPhoneCamCore
import SwiftUI

/// The live camera picture. Tap to focus and expose at that point.
struct CameraPreview: UIViewRepresentable {
    let session: AVCaptureSession
    let lens: LensID
    let onTap: (CGPoint) -> Void

    func makeUIView(context: Context) -> PreviewView {
        let view = PreviewView()
        view.previewLayer.session = session
        view.previewLayer.videoGravity = .resizeAspect
        view.onTap = onTap
        view.isAccessibilityElement = true
        view.accessibilityLabel = "Camera preview"
        view.accessibilityHint = "Tap to focus"
        return view
    }

    func updateUIView(_ view: PreviewView, context: Context) {
        view.onTap = onTap
        view.lensChanged(lens)
    }
}

final class PreviewView: UIView {
    override class var layerClass: AnyClass { AVCaptureVideoPreviewLayer.self }
    var previewLayer: AVCaptureVideoPreviewLayer { layer as! AVCaptureVideoPreviewLayer }
    var onTap: (CGPoint) -> Void = { _ in }
    private var lens: LensID?
    private var retry: Task<Void, Never>?
    private var geometryWatch: NSKeyValueObservation?

    override init(frame: CGRect) {
        super.init(frame: frame)
        addGestureRecognizer(UITapGestureRecognizer(target: self, action: #selector(tapped)))
    }

    required init?(coder: NSCoder) { fatalError("not used") }

    @objc private func tapped(_ g: UITapGestureRecognizer) {
        onTap(previewLayer.captureDevicePointConverted(fromLayerPoint: g.location(in: self)))
    }

    override func layoutSubviews() {
        super.layoutSubviews()
        applyAngle()
    }

    /// Landscape left ↔ right keeps the same bounds (no layout pass), so watch the scene's orientation itself.
    override func didMoveToWindow() {
        super.didMoveToWindow()
        geometryWatch = window?.windowScene?.observe(\.effectiveGeometry, options: [.initial, .new]) { [weak self] _, _ in
            Task { @MainActor in self?.applyAngle() }
        }
    }

    /// A lens switch makes a new preview connection (default angle) on the engine's queue: re-apply for ~3 s.
    func lensChanged(_ key: LensID) {
        guard key != lens else { return }
        lens = key
        retry?.cancel()
        retry = Task { [weak self] in
            for _ in 0..<20 {
                self?.applyAngle()
                try? await Task.sleep(for: .milliseconds(150))
            }
        }
    }

    /// The preview is upright for whoever looks at the screen: its angle follows the interface orientation
    /// (the camera and the screen turn together). The stream's angle is set separately by MediaEngine.
    private func applyAngle() {
        guard let c = previewLayer.connection else { return }
        let angle: CGFloat = switch window?.windowScene?.effectiveGeometry.interfaceOrientation ?? .portrait {
        case .landscapeRight: 0
        case .landscapeLeft: 180
        case .portraitUpsideDown: 270
        default: 90
        }
        if c.videoRotationAngle != angle, c.isVideoRotationAngleSupported(angle) { c.videoRotationAngle = angle }
    }
}
