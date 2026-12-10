import SwiftUI

/// S3: request (S3.a), waiting (S3.b), outcomes (S3.c). Leaving while pending deletes the ticket.
struct PairingView: View {
    @State private var model: PairingModel
    let autoStart: Bool
    let onAccepted: () -> Void
    let onBlocked: (BlockReason) -> Void
    let onBack: () -> Void

    init(
        env: AppEnvironment, host: KnownHost, autoStart: Bool,
        onAccepted: @escaping () -> Void, onBlocked: @escaping (BlockReason) -> Void, onBack: @escaping () -> Void
    ) {
        _model = State(initialValue: PairingModel(env: env, host: host))
        self.autoStart = autoStart
        self.onAccepted = onAccepted
        self.onBlocked = onBlocked
        self.onBack = onBack
    }

    var body: some View {
        content
            .navigationTitle(L("pair_title", model.host.name))
            .navigationBarTitleDisplayMode(.inline)
            .sensoryFeedback(trigger: model.state) { _, new in
                switch new {
                case .accepted: .success
                case .denied, .expired, .ended, .unreachable, .failed: .error
                default: nil
                }
            }
            .onChange(of: model.state) { _, state in
                switch state {
                case .accepted: onAccepted()
                case .identityChanged: onBlocked(.identityChanged)
                default: break
                }
            }
            .task {
                if autoStart && model.state == .idle { await model.request() }
            }
            .onDisappear {
                let model = model
                Task { await model.leave() }
            }
    }

    @ViewBuilder private var content: some View {
        switch model.state {
        case .idle, .requesting, .rateLimited, .cancelled: requestStep
        case .waiting(let code, let rateLimitedInS): waitingStep(code: code, rateLimitedInS: rateLimitedInS)
        case .accepted, .identityChanged: ProgressView().frame(maxWidth: .infinity, maxHeight: .infinity)
        case .denied, .expired, .ended, .unreachable, .failed: outcome(model.state)
        }
    }

    // MARK: S3.a

    private var requestStep: some View {
        Form {
            Section {
                TextField(L("pair_device_name"), text: $model.deviceName)
                    .textInputAutocapitalization(.words)
                    .autocorrectionDisabled()
                    .submitLabel(.go)
                    .onSubmit { Task { await model.request() } }
                    .disabled(model.isRequesting)
                    .accessibilityIdentifier("S3.a.name")
            } header: {
                Text(L("pair_device_name"))
            } footer: {
                Text(L("pair_device_name_help"))
            }
        }
        .safeAreaInset(edge: .bottom) {
            VStack(spacing: 12) {
                if case .rateLimited(let s, let tooMany) = model.state {
                    TimelineView(.periodic(from: model.since, by: 1)) { context in
                        let left = max(0, s - Int(context.date.timeIntervalSince(model.since)))
                        Text(L(tooMany ? "pair_too_many_pending" : "pair_rate_limited", String(left)))
                    }
                    .font(.footnote)
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.center)
                    .accessibilityIdentifier("S3.a.rate")
                }
                Button {
                    Task { await model.request() }
                } label: {
                    HStack(spacing: 8) {
                        if model.isRequesting { ProgressView() }
                        Text(model.isRequesting ? L("pair_requesting") : L("pair_request"))
                    }
                    .frame(maxWidth: .infinity)
                }
                .buttonStyle(.borderedProminent)
                .controlSize(.large)
                .disabled(model.isRequesting || !model.isValidName)
                .accessibilityIdentifier("S3.a.request")
            }
            .padding()
        }
        .region("S3.a")
    }

    // MARK: S3.b

    private func waitingStep(code: String, rateLimitedInS: Int?) -> some View {
        ScrollView {
            VStack(spacing: 24) {
                Text(L("pair_waiting_title", model.host.name))
                    .font(.title2.bold())
                    .multilineTextAlignment(.center)
                    .accessibilityAddTraits(.isHeader)
                VStack(spacing: 8) {
                    Text(L("pair_code_label"))
                        .font(.subheadline)
                        .foregroundStyle(.secondary)
                    Text(PairingModel.groupCode(code))
                        .font(.system(.largeTitle, design: .monospaced, weight: .semibold))
                        .monospacedDigit()
                        .textSelection(.enabled)
                        .accessibilityLabel(PairingModel.spokenCode(code))
                        .accessibilityIdentifier("S3.b.code")
                    Text(L("pair_code_hint"))
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                        .multilineTextAlignment(.center)
                }
                .padding(20)
                .frame(maxWidth: .infinity)
                .background(.fill.tertiary, in: RoundedRectangle(cornerRadius: 16, style: .continuous))
                .accessibilityElement(children: .contain)
                HStack(spacing: 10) {
                    ProgressView()
                    TimelineView(.periodic(from: model.since, by: 1)) { context in
                        Text(L("pair_elapsed", String(max(0, Int(context.date.timeIntervalSince(model.since))))))
                            .monospacedDigit()
                            .foregroundStyle(.secondary)
                    }
                }
                .region("S3.b.elapsed")
                if let s = rateLimitedInS {
                    Text(L("pair_rate_limited", String(s)))
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                        .multilineTextAlignment(.center)
                        .accessibilityIdentifier("S3.b.rate")
                }
            }
            .padding(24)
        }
        .safeAreaInset(edge: .bottom) {
            Button(action: onBack) {
                Text(L("common_cancel")).frame(maxWidth: .infinity)
            }
            .buttonStyle(.bordered)
            .controlSize(.large)
            .padding()
            .accessibilityIdentifier("S3.b.cancel")
        }
        .region("S3.b")
    }

    // MARK: S3.c

    private func outcome(_ state: PairingStateMachine.State) -> some View {
        let retry = state == .unreachable || state == .failed
        let (icon, title, message): (String, String, String) = switch state {
        case .denied: ("hand.raised", L("pair_denied_title"), L("pair_denied_body"))
        case .expired: ("clock", L("pair_expired_title"), L("pair_expired_body"))
        case .ended: ("xmark.circle", L("pair_ended_title"), L("pair_ended_body"))
        case .unreachable: ("wifi.exclamationmark", L("pair_unreachable_title", model.host.name), L("pair_unreachable_body"))
        default: ("exclamationmark.triangle", L("pair_error_title"), L("common_server_error"))
        }
        return EmptyStateView(id: "S3.c", systemImage: icon, title: title, message: message) {
            VStack(spacing: 8) {
                Button {
                    Task { if retry { await model.retry() } else { await model.request() } }
                } label: {
                    Text(retry ? L("common_retry") : L("pair_request_again"))
                }
                .buttonStyle(.borderedProminent)
                .controlSize(.large)
                .accessibilityIdentifier("S3.c.primary")
                Button(L("common_back"), action: onBack)
                    .controlSize(.large)
                    .accessibilityIdentifier("S3.c.secondary")
            }
        }
    }
}
