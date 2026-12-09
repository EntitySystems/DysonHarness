import Dispatch
import Foundation

/// Reconnect schedule: full jitter, `min(30 s, 2^attempt s) x random`. Pure; `random` is injectable (0..<1).
nonisolated enum Backoff {
    static let cap: TimeInterval = 30

    static func delay(attempt: Int, random: () -> Double = { Double.random(in: 0..<1) }) -> TimeInterval {
        let ceiling = attempt >= 5 ? cap : min(cap, Double(1 << max(0, attempt)))
        return ceiling * random()
    }
}

/// Monotonic time and sleeping, injectable so pairing and reconnect loops run on virtual time in tests.
nonisolated protocol AppClock: Sendable {
    func nowMs() -> Int
    func sleep(ms: Int) async throws
}

nonisolated struct SystemClock: AppClock {
    func nowMs() -> Int { Int(DispatchTime.now().uptimeNanoseconds / 1_000_000) }
    func sleep(ms: Int) async throws { try await Task.sleep(for: .milliseconds(max(0, ms))) }
}
