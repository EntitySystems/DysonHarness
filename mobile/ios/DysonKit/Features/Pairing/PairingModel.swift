import Foundation
import Observation
import UIKit

/// S3 Pairing (F7-F10) over a `PairingClient`. States arrive in order through one stream. The token is saved before
/// `accepted` (the client's `save`), so the view may navigate as soon as it sees it.
@Observable @MainActor
final class PairingModel {
    let host: KnownHost
    var deviceName: String
    private(set) var state: PairingStateMachine.State = .idle
    /// Start of the current wait: S3.b elapsed time, or a rate-limited countdown.
    private(set) var since = Date()

    @ObservationIgnored private let env: AppEnvironment
    @ObservationIgnored private let clock: any AppClock
    @ObservationIgnored private var client: PairingClient?
    @ObservationIgnored private var listener: Task<Void, Never>?
    @ObservationIgnored private var feed: AsyncStream<PairingStateMachine.State>.Continuation?

    static var defaultDeviceName: String { "\(UIDevice.current.model) (Dyson Remote)" }

    init(env: AppEnvironment, host: KnownHost, deviceName: String? = nil, clock: any AppClock = SystemClock()) {
        self.env = env
        self.host = host
        self.deviceName = deviceName ?? Self.defaultDeviceName
        self.clock = clock
    }

    var isValidName: Bool { Contract.sanitizeDeviceName(deviceName) != nil }

    /// Requesting, or a rate-limited request that retries by itself.
    var isRequesting: Bool {
        switch state {
        case .requesting, .rateLimited: true
        default: false
        }
    }

    /// "Request access" and "Request again": a fresh client with the current device name.
    /// The guard and `state = .requesting` run before any await: a double tap, Go + button or a queued "Request again" sees
    /// the request in flight and makes no second ticket.
    func request() async {
        guard let name = Contract.sanitizeDeviceName(deviceName) else { return }
        switch state {
        case .requesting, .rateLimited, .waiting, .accepted: return
        default: break
        }
        listener?.cancel()
        feed?.finish()
        let old = client
        let (stream, continuation) = AsyncStream.makeStream(of: PairingStateMachine.State.self)
        feed = continuation
        let client = env.makePairingClient(host: host, deviceName: name, clock: clock) { continuation.yield($0) }
        self.client = client
        state = .requesting
        listener = Task { [weak self] in
            for await s in stream {
                guard !Task.isCancelled else { return } // a replaced client's buffered states are dropped
                self?.apply(s)
            }
        }
        await old?.cancel() // its ticket is deleted before the new one is created (no too_many_pending race)
        await client.start()
    }

    /// Retry after unreachable / failed: resumes the same ticket when there is one (C6).
    func retry() async { await client?.retry() }

    /// Back or Cancel while pending: the ticket is deleted (awaited). A no-op once the request is over.
    func leave() async { await client?.cancel() }

    private func apply(_ s: PairingStateMachine.State) {
        switch (state, s) {
        case (.waiting, .waiting): break
        case (_, .waiting), (_, .rateLimited): since = Date()
        default: break
        }
        state = s
    }

    /// "482913" -> "482 913" (LAYOUT S3.b).
    static func groupCode(_ code: String) -> String {
        code.count == 6 ? "\(code.prefix(3)) \(code.suffix(3))" : code
    }

    /// VoiceOver reads the code digit by digit.
    static func spokenCode(_ code: String) -> String { code.map(String.init).joined(separator: " ") }
}
