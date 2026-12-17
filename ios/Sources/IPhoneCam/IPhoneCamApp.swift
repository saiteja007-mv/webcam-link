import SwiftUI

@main
struct IPhoneCamApp: App {
    @UIApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @State private var model = AppModel()
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup {
            MainView()
                .environment(model)
                .preferredColorScheme(.dark)
                .task { await model.start() }
        }
        .onChange(of: scenePhase) { _, phase in
            // .inactive (Control Center, a call banner) keeps the camera; only .background pauses.
            if phase == .background { model.scene(active: false) }
            if phase == .active { model.scene(active: true) }
        }
    }
}
