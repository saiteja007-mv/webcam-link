import SwiftUI

/// What the phone shows while the test pattern streams: the same host-clock milliseconds the frames carry.
struct TestPatternView: View {
    var body: some View {
        TimelineView(.animation) { _ in
            let ms = HostClock.nowUs() / 1000
            VStack(spacing: 12) {
                Text("Test pattern")
                    .font(.headline)
                    .foregroundStyle(.secondary)
                Text(String(format: "%d.%03d", Int(ms / 1000 % 100_000), Int(ms % 1000)))
                    .font(.system(size: 56, weight: .bold, design: .monospaced))
                    .minimumScaleFactor(0.5)
            }
        }
        .accessibilityElement(children: .combine)
    }
}
