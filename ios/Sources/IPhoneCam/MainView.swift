import SwiftUI

struct MainView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.verticalSizeClass) private var verticalSizeClass
    @State private var showSettings = false

    /// iPhone landscape has a compact height: controls move to the side.
    private var landscape: Bool { verticalSizeClass == .compact }
    private var showControls: Bool { model.cameraRunning || model.recording }

    private enum ActiveSheet: Identifiable {
        case settings
        case pairing(PairRequest)
        var id: UUID? { if case let .pairing(r) = self { r.id } else { nil } }
    }

    private var sheet: Binding<ActiveSheet?> {
        Binding {
            if let request = model.pairing { return .pairing(request) }
            return showSettings ? .settings : nil
        } set: { if $0 == nil { showSettings = false } }
    }

    var body: some View {
        ZStack {
            Color.black.ignoresSafeArea()
            if model.testPattern && (model.live || model.localPreview) {
                TestPatternView()
            } else if model.cameraRunning {
                CameraPreview(session: model.engine.session, lens: model.lens) { model.focus(devicePoint: $0) }
                    .ignoresSafeArea()
            } else {
                StatusScreen()
            }
        }
        .overlay(alignment: .top) {
            HStack(alignment: .top) {
                StatusPill()
                Spacer()
                Button("Settings", systemImage: "gearshape.fill") { showSettings = true }
                    .labelStyle(.iconOnly)
                    .font(.title3)
                    .padding(10)
                    .background(.ultraThinMaterial, in: .circle)
            }
            .padding(.horizontal)
            .padding(.top, 8)
        }
        .overlay(alignment: .bottom) {
            VStack(spacing: 12) {
                if let notice = model.notice {
                    Text(notice)
                        .font(.callout)
                        .padding(.horizontal, 14)
                        .padding(.vertical, 8)
                        .background(.ultraThinMaterial, in: .capsule)
                        .transition(.opacity)
                }
                if showControls {
                    if landscape { ZoomSlider().padding(.horizontal, 120) } else { ControlsBar() }
                }
            }
            .padding(.bottom, 12)
            .animation(.default, value: model.notice)
        }
        // Landscape: controls along the side, bottom-aligned so they clear the Settings button above.
        .overlay(alignment: .bottomTrailing) {
            if landscape && showControls { ControlsBar(vertical: true).padding(.bottom, 12) }
        }
        // One sheet: a pairing request replaces Settings instead of waiting behind it until the 60 s run out.
        .sheet(item: sheet) { sheet in
            switch sheet {
            case .settings: SettingsView()
            case let .pairing(request): PairingSheet(request: request).interactiveDismissDisabled()
            }
        }
        .statusBarHidden()
        .persistentSystemOverlays(.hidden)
        .task {
            while !Task.isCancelled {
                model.dimmer.tick(active: model.foreground)
                try? await Task.sleep(for: .seconds(5))
            }
        }
    }
}
