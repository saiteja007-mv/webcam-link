import SwiftUI

struct SettingsView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        @Bindable var model = model
        NavigationStack {
            Form {
                Section {
                    TextField("Phone name", text: $model.phoneName)
                        .textInputAutocapitalization(.words)
                        .autocorrectionDisabled()
                } header: {
                    Text("Name shown to PCs")
                }

                Section("Paired PCs") {
                    if model.pairedPCs.isEmpty {
                        Text("None yet. Pair from Webcam Link on Windows.")
                            .foregroundStyle(.secondary)
                    }
                    ForEach(model.pairedPCs) { pc in
                        HStack {
                            Text(pc.name)
                            if model.session?.pcId == pc.id {
                                Text("Connected").font(.footnote).foregroundStyle(.green)
                            }
                            Spacer()
                            Button("Forget", role: .destructive) { model.forget(pc) }
                        }
                    }
                }

                Section {
                    Toggle("Dim screen when idle", isOn: $model.screenDim)
                    Toggle("Voice processing", isOn: $model.voiceProcessing)
                } footer: {
                    Text("Voice processing removes echo and background noise from the microphone.")
                }

                Section {
                    Toggle("Test pattern", isOn: $model.testPattern)
                } footer: {
                    Text("Sends the phone clock and a white flash with a beep each second instead of the camera and mic, "
                         + "to measure delay and sync on the PC.")
                }

                Section {
                    if model.session != nil {
                        Button("Disconnect PC", role: .destructive) { model.server.disconnect() }
                    }
                    LabeledContent("Version", value: AppInfo.version)
                    LabeledContent("Phone ID", value: KeyStore.identity.id)
                        .font(.footnote.monospaced())
                }
            }
            .navigationTitle("Settings")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                Button("Done") { dismiss() }
            }
            .onAppear { model.pairedPCs = KeyStore.pairedPCs() }
        }
    }
}
