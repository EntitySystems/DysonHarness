import Foundation
import os
import Security

/// Certificate pinning for every `URLSession` (REST, WebSocket, media): the SHA-256 of the presented leaf DER must equal the
/// pin (case-insensitive, constant time). No hostname or CA check; the pin is the trust (C2). A mismatch cancels the
/// challenge, so nothing is sent. `.capture` accepts any certificate and records the leaf hash (manual probe, TOFU).
nonisolated final class PinnedSessionDelegate: NSObject, URLSessionDelegate, @unchecked Sendable {
    enum Mode: Equatable, Sendable {
        case pin(String)
        case capture
    }

    private struct Seen { var leafHash: String?; var mismatched = false }

    let mode: Mode
    private let seen = OSAllocatedUnfairLock(initialState: Seen())

    init(mode: Mode) { self.mode = mode }
    convenience init(pin: String) { self.init(mode: .pin(pin)) }

    /// The leaf hash of the most recent handshake (both modes).
    var capturedLeafHash: String? { seen.withLock { $0.leafHash } }

    /// True once if a handshake was rejected since the last call. The cancelled challenge surfaces as `URLError.cancelled`,
    /// so callers ask this to tell a pin mismatch from an ordinary cancellation.
    func consumeMismatch() -> Bool { seen.withLock { let m = $0.mismatched; $0.mismatched = false; return m } }

    static func leafDER(of trust: SecTrust) -> Data? {
        guard let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate], let leaf = chain.first else { return nil }
        return SecCertificateCopyData(leaf) as Data
    }

    /// Accept or reject a server trust (the whole decision; the delegate callback only maps it to a disposition).
    func accepts(trust: SecTrust) -> Bool { accepts(leafDER: Self.leafDER(of: trust)) }

    func accepts(leafDER: Data?) -> Bool {
        let hash = leafDER.map(Fingerprint.sha256Hex)
        let ok: Bool
        switch mode {
        case .capture: ok = hash != nil
        case .pin(let pin): ok = hash.map { Fingerprint.matches($0, pin) } ?? false
        }
        seen.withLock {
            $0.leafHash = hash
            if !ok { $0.mismatched = true }
        }
        return ok
    }

    func urlSession(
        _ session: URLSession,
        didReceive challenge: URLAuthenticationChallenge,
        completionHandler: @escaping @Sendable (URLSession.AuthChallengeDisposition, URLCredential?) -> Void
    ) {
        guard challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              let trust = challenge.protectionSpace.serverTrust
        else { return completionHandler(.performDefaultHandling, nil) }
        if accepts(trust: trust) {
            completionHandler(.useCredential, URLCredential(trust: trust))
        } else {
            completionHandler(.cancelAuthenticationChallenge, nil)
        }
    }
}
