import IPhoneCamCore
import SwiftUI

/// Controls while the camera runs: lens, zoom, record, blur, torch, orientation. Portrait: a row along the bottom.
/// Landscape (`vertical`): columns along the side, with the zoom slider placed separately at the bottom.
struct ControlsBar: View {
    @Environment(AppModel.self) private var model
    var vertical = false

    var body: some View {
        let outer = vertical ? AnyLayout(HStackLayout(spacing: 12)) : AnyLayout(VStackLayout(spacing: 10))
        let lensStack = vertical ? AnyLayout(VStackLayout(spacing: 6)) : AnyLayout(HStackLayout(spacing: 6))
        let buttonStack = vertical ? AnyLayout(VStackLayout(spacing: 12)) : AnyLayout(HStackLayout(spacing: 18))
        outer {
            if !vertical { ZoomSlider() }
            lensStack {
                ForEach(lenses, id: \.self) { id in
                    Button(label(id)) { model.apply(.lens(id)) }
                        .font(.footnote.bold())
                        .frame(minWidth: 44, minHeight: 36)
                        .background(model.lens == id ? .white.opacity(0.25) : .clear, in: .capsule)
                        .accessibilityLabel(accessibilityName(id))
                        .accessibilityAddTraits(model.lens == id ? .isSelected : [])
                }
            }
            .padding(4)
            .background(.ultraThinMaterial, in: .capsule)

            buttonStack {
                round("Background blur", model.blurOn ? "person.crop.rectangle.fill" : "person.crop.rectangle",
                      on: model.blurOn) { model.apply(.effect(blur: model.blurOn ? 0 : 0.7)) }
                round("Torch", model.torchOn ? "flashlight.on.fill" : "flashlight.off.fill", on: model.torchOn) {
                    model.apply(.torch(on: !model.torchOn, level: nil))
                }
                .disabled(!(model.state.torch?.available ?? false))
                RecordButton()
                round("Orientation: \(model.orientation.rawValue)", orientationIcon, on: model.orientation != .auto) {
                    model.apply(.orientation(nextOrientation))
                }
                if model.localPreview && !model.live {
                    round("Stop preview", "xmark", on: false) { model.localPreview = false }
                } else if !vertical {
                    Color.clear.frame(width: 44, height: 44) // keeps the record button centred in the row
                }
            }
        }
        .padding(vertical ? .trailing : .horizontal)
    }

    private var lenses: [LensID] {
        let available = Set(model.state.lenses?.map(\.id) ?? ["wide", "front"])
        return LensID.allCases.filter { available.contains($0.rawValue) }
    }

    private func label(_ id: LensID) -> String {
        switch id {
        case .ultra: "0.5x"
        case .wide: "1x"
        case .tele: "5x"
        case .front: "Front"
        }
    }

    private func accessibilityName(_ id: LensID) -> String {
        model.state.lenses?.first { $0.id == id.rawValue }?.name ?? label(id)
    }

    private var orientationIcon: String {
        switch model.orientation {
        case .landscape: "rectangle"
        case .landscapeFlipped: "rectangle.landscape.rotate"
        case .portrait: "rectangle.portrait"
        case .auto: "arrow.triangle.2.circlepath"
        }
    }

    private var nextOrientation: OrientationMode {
        let all = OrientationMode.allCases
        return all[(all.firstIndex(of: model.orientation)! + 1) % all.count]
    }

    private func round(_ title: String, _ icon: String, on: Bool, action: @escaping () -> Void) -> some View {
        Button(title, systemImage: icon, action: action)
            .labelStyle(.iconOnly)
            .font(.title3)
            .frame(width: 44, height: 44)
            .background(on ? .white.opacity(0.3) : .white.opacity(0.08), in: .circle)
    }
}

struct ZoomSlider: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        if let range, range.upperBound > range.lowerBound {
            Slider(value: Binding { model.zoom } set: { model.apply(.zoom($0)) }, in: range) { Text("Zoom") }
                .frame(maxWidth: 360)
                .accessibilityValue(String(format: "%.1f times", model.zoom))
        }
    }

    private var range: ClosedRange<Double>? {
        guard let l = model.state.lenses?.first(where: { $0.id == model.lens.rawValue }) else { return nil }
        return l.minZoom...max(l.minZoom, min(l.maxZoom, 6))
    }
}

private struct RecordButton: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        VStack(spacing: 4) {
            Button(model.recording ? "Stop recording" : "Record", systemImage: model.recording ? "stop.fill" : "circle.fill") {
                model.setRecording(!model.recording)
            }
            .labelStyle(.iconOnly)
            .font(.title)
            .foregroundStyle(.red)
            .frame(width: 64, height: 64)
            .background(.white.opacity(0.15), in: .circle)
            if let start = model.recordStarted {
                Text(timerInterval: start...Date.distantFuture, countsDown: false)
                    .font(.caption.monospacedDigit())
            }
        }
    }
}
