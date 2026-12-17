import SwiftUI

/// "Pair with BOBBY? Code 123456" — the same code shows on the PC.
struct PairingSheet: View {
    @Environment(AppModel.self) private var model
    let request: PairRequest

    var body: some View {
        VStack(spacing: 24) {
            Text("Pair with \(request.pcName)?")
                .font(.title2.bold())
                .multilineTextAlignment(.center)
            Text("Check that the PC shows the same code.")
                .foregroundStyle(.secondary)
            Text(spaced(request.code))
                .font(.system(size: 48, weight: .semibold, design: .monospaced))
                .accessibilityLabel("Code \(request.code.map(String.init).joined(separator: " "))")
            HStack(spacing: 16) {
                Button("Cancel", role: .cancel) { model.answerPairing(false) }
                    .buttonStyle(.bordered)
                Button("Pair") { model.answerPairing(true) }
                    .buttonStyle(.borderedProminent)
            }
            .controlSize(.large)
            Text(timerInterval: Date()...request.deadline, countsDown: true)
                .font(.footnote.monospacedDigit())
                .foregroundStyle(.secondary)
        }
        .padding(32)
        .presentationDetents([.medium])
    }

    private func spaced(_ code: String) -> String {
        guard code.count == 6 else { return code }
        return "\(code.prefix(3)) \(code.suffix(3))"
    }
}
