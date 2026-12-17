import SwiftUI

/// Shown while the camera is off: how to reach this phone from the PC.
struct StatusScreen: View {
    @Environment(AppModel.self) private var model
    @Environment(\.verticalSizeClass) private var verticalSizeClass

    /// iPhone landscape: text on the left, connection details on the right.
    private var landscape: Bool { verticalSizeClass == .compact }

    var body: some View {
        // Very large text sizes may not fit: scroll (below the status pill) instead of clipping.
        ViewThatFits(in: .vertical) {
            content
            ScrollView { content.padding(.top, 56) }
        }
    }

    private var content: some View {
        let layout = landscape ? AnyLayout(HStackLayout(spacing: 32)) : AnyLayout(VStackLayout(spacing: 20))
        return layout {
            VStack(spacing: 20) {
                if !landscape {
                    Image(systemName: model.session == nil ? "web.camera" : "checkmark.circle")
                        .font(.system(size: 64, weight: .light))
                        .foregroundStyle(.secondary)
                        .accessibilityHidden(true)
                }
                Text(model.session.map { "Connected to \($0.pcName)" } ?? "Waiting for your PC")
                    .font(.title.bold())
                    .multilineTextAlignment(.center)
                Text(model.session == nil
                     ? "Open Webcam Link on Windows and pick this phone."
                     : "The camera turns on when an app on the PC uses it.")
                    .font(.body)
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.center)
                if landscape { previewButton }
            }

            VStack(spacing: 6) {
                LabeledContent("Name", value: model.phoneName)
                ForEach(model.addresses, id: \.self) { ip in
                    LabeledContent("Address", value: "\(ip):\(PeerServer.port)")
                }
                if model.addresses.isEmpty {
                    LabeledContent("Address", value: "No Wi-Fi (USB still works)")
                }
                if !model.listening {
                    warning("Not listening yet.")
                } else if !model.advertised {
                    warning("Not visible on Wi-Fi yet. Allow Local Network for Webcam Link in Settings, "
                            + "Privacy & Security. USB still works.")
                }
            }
            .font(.callout.monospacedDigit())
            .padding()
            .background(.white.opacity(0.06), in: .rect(cornerRadius: 14))
            .frame(maxWidth: 420)

            if !landscape { previewButton }
        }
        .padding()
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private var previewButton: some View {
        Button("Preview camera", systemImage: "eye") { model.localPreview = true }
            .buttonStyle(.bordered)
    }

    private func warning(_ text: String) -> some View {
        Text(text)
            .font(.footnote)
            .foregroundStyle(.orange)
            .multilineTextAlignment(.center)
    }
}
