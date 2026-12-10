import SwiftUI

/// S2 (sheet over S1): address step S2.a, then fingerprint step S2.b. `onDone` gets the next route; nothing is saved on cancel.
struct ManualHostSheet: View {
    @State private var model: ManualHostModel
    let onDone: (Route) -> Void
    @Environment(\.dismiss) private var dismiss

    init(env: AppEnvironment, onDone: @escaping (Route) -> Void) {
        _model = State(initialValue: ManualHostModel(env: env))
        self.onDone = onDone
    }

    var body: some View {
        NavigationStack {
            Group {
                if let found = model.found { fingerprintStep(found) } else { addressStep }
            }
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(L("common_cancel")) { dismiss() }
                        .disabled(model.loading)
                        .accessibilityIdentifier("S2.a.cancel")
                }
            }
        }
        .presentationDetents([.large])
        .interactiveDismissDisabled(model.loading)
    }

    private var addressStep: some View {
        Form {
            Section {
                LabeledContent(L("manual_host")) {
                    TextField(L("manual_host"), text: $model.host, prompt: Text(L("manual_host_hint")))
                        .keyboardType(.URL)
                        .textContentType(.URL)
                        .textInputAutocapitalization(.never)
                        .autocorrectionDisabled()
                        .multilineTextAlignment(.trailing)
                        .submitLabel(.go)
                        .onSubmit(connect)
                        .accessibilityIdentifier("S2.a.host")
                }
                LabeledContent(L("manual_port")) {
                    TextField(L("manual_port"), text: $model.port)
                        .keyboardType(.numberPad)
                        .multilineTextAlignment(.trailing)
                        .accessibilityIdentifier("S2.a.port")
                }
            } footer: {
                if let error = model.error {
                    Label(error, systemImage: "exclamationmark.triangle.fill")
                        .foregroundStyle(.red)
                        .accessibilityIdentifier("S2.a.error")
                }
            }
            .disabled(model.loading)
        }
        .safeAreaInset(edge: .bottom) {
            Button(action: connect) {
                ZStack {
                    Text(L("manual_connect")).opacity(model.loading ? 0 : 1)
                    if model.loading { ProgressView() }
                }
                .frame(maxWidth: .infinity)
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.large)
            .disabled(!model.canConnect)
            .padding()
            .accessibilityIdentifier("S2.a.connect")
        }
        .navigationTitle(L("manual_title"))
        .sensoryFeedback(.error, trigger: model.error) { _, new in new != nil }
        .region("S2.a")
    }

    private func fingerprintStep(_ found: ManualHostModel.Found) -> some View {
        Form {
            Section {
                Text(L("manual_fp_body"))
            }
            Section {
                LabeledContent(found.info.name, value: found.info.ver)
                VStack(alignment: .leading, spacing: 4) {
                    ForEach(Fingerprint.groupedLines(found.fingerprint), id: \.self) { line in
                        Text(line)
                    }
                }
                .font(.body.monospaced())
                .textSelection(.enabled)
                .accessibilityElement(children: .combine)
                .accessibilityIdentifier("S2.b.fingerprint")
            }
        }
        .safeAreaInset(edge: .bottom) {
            VStack(spacing: 8) {
                Button {
                    if let route = model.confirm() { onDone(route) }
                } label: {
                    Text(L("manual_fp_matches")).frame(maxWidth: .infinity)
                }
                .buttonStyle(.borderedProminent)
                .controlSize(.large)
                .accessibilityIdentifier("S2.b.matches")
                Button(L("manual_fp_no_match")) { dismiss() }
                    .controlSize(.large)
                    .accessibilityIdentifier("S2.b.nomatch")
            }
            .padding()
        }
        .navigationTitle(L("manual_fp_title"))
        .region("S2.b")
    }

    private func connect() {
        guard model.canConnect else { return }
        Task { await model.connect() }
    }
}
