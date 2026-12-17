import SwiftUI

/// "Connected to BOBBY · USB · Live" or "Not connected".
struct StatusPill: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        HStack(spacing: 8) {
            Circle()
                .fill(color)
                .frame(width: 9, height: 9)
                .accessibilityHidden(true)
            Text(text)
                .font(.footnote.weight(.medium))
                .lineLimit(1)
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8)
        .background(.ultraThinMaterial, in: .capsule)
        .accessibilityElement(children: .combine)
    }

    private var text: String {
        guard let s = model.session else {
            return model.localPreview ? "Preview · not connected" : "Not connected"
        }
        var parts = ["Connected to \(s.pcName)", s.usb ? "USB" : "Wi-Fi", model.live ? "Live" : "Idle"]
        if model.thermal == .serious || model.thermal == .critical { parts.append("Hot") }
        return parts.joined(separator: " · ")
    }

    private var color: Color {
        if model.session == nil { return .gray }
        if model.thermal == .critical { return .red }
        return model.live ? .green : .yellow
    }
}
