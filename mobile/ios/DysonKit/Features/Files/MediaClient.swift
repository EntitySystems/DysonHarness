import Foundation
import UIKit

/// `GET /api/remote/media/{token}` (C32) through a pinned session with the bearer header. The only way media bytes leave the
/// phone's app: never hand the media URL to a platform player (it would do its own TLS without the pin). Non-2xx answers are
/// returned, not thrown; only transport failures (pin mismatch, timeout, offline) throw. The token is never logged.
nonisolated struct MediaClient: Sendable {
    /// The desktop may queue a rendition for 10 s and render it for 20 s; the default 10 s would fire first.
    static let timeout: TimeInterval = 40

    private let bearer: String
    private let transport: any HttpTransport
    private let http: HttpClient

    init(endpoint: HostEndpoint, bearer: String, transport: any HttpTransport) {
        self.bearer = bearer
        self.transport = transport
        self.http = HttpClient(address: endpoint.address, port: endpoint.port, transport: transport)
    }

    /// `range` becomes `Range: bytes=a-b`; `ifNoneMatch` is sent as given (include the quotes of a strong ETag).
    func get(mediaToken: String, range: ClosedRange<Int64>? = nil, ifNoneMatch: String? = nil) async throws -> (Data, HTTPURLResponse) {
        guard let url = http.url(["api", "remote", "media", mediaToken]) else { throw URLError(.badURL) }
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: Self.timeout)
        req.httpMethod = "GET"
        req.setValue(HttpClient.userAgent, forHTTPHeaderField: "User-Agent")
        req.setValue("Bearer \(bearer)", forHTTPHeaderField: "Authorization")
        if let range { req.setValue("bytes=\(range.lowerBound)-\(range.upperBound)", forHTTPHeaderField: "Range") }
        if let ifNoneMatch { req.setValue(ifNoneMatch, forHTTPHeaderField: "If-None-Match") }
        return try await transport.send(req)
    }

    /// Lets running requests finish, then frees a pinned session (it retains its delegate until invalidated).
    func invalidate() { (transport as? PinnedMediaTransport)?.session.finishTasksAndInvalidate() }

    /// A client over a session pinned to `endpoint.fingerprint`.
    static func live(endpoint: HostEndpoint, bearer: String) -> MediaClient {
        MediaClient(endpoint: endpoint, bearer: bearer, transport: PinnedMediaTransport(delegate: PinnedSessionDelegate(pin: endpoint.fingerprint)))
    }

    /// For `-DysonFakeMode`: every token answers with a generated 1080x720 JPEG (200 + ETag); tokens starting with "video" are 404.
    static func fake() -> MediaClient {
        MediaClient(
            endpoint: HostEndpoint(id: "fake", address: "fake.local", port: 1, fingerprint: String(repeating: "0", count: 64)),
            bearer: "fake", transport: FakeMediaTransport())
    }
}

/// Like `URLSessionTransport` but with the media timeout (that type fixes 10 s) and no cache.
private nonisolated struct PinnedMediaTransport: HttpTransport {
    let session: URLSession
    let delegate: PinnedSessionDelegate

    init(delegate: PinnedSessionDelegate) {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = MediaClient.timeout
        config.timeoutIntervalForResource = 120
        config.httpCookieStorage = nil
        config.urlCache = nil
        config.requestCachePolicy = .reloadIgnoringLocalCacheData
        // The session retains its delegate until `MediaClient.invalidate` (the supervisor calls it when it drops the client).
        self.session = URLSession(configuration: config, delegate: delegate, delegateQueue: nil)
        self.delegate = delegate
    }

    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        do {
            let (data, response) = try await session.data(for: request)
            guard let http = response as? HTTPURLResponse else { throw TransportError.notHttp }
            return (data, http)
        } catch {
            if delegate.consumeMismatch() { throw TransportError.pinMismatch }
            throw error
        }
    }
}

private nonisolated struct FakeMediaTransport: HttpTransport {
    static let jpeg: Data = {
        let format = UIGraphicsImageRendererFormat()
        format.scale = 1
        let size = CGSize(width: 1080, height: 720)
        return UIGraphicsImageRenderer(size: size, format: format).jpegData(withCompressionQuality: 0.8) { ctx in
            UIColor(red: 0.30, green: 0.55, blue: 0.96, alpha: 1).setFill()
            ctx.fill(CGRect(origin: .zero, size: size))
            UIColor(red: 0.16, green: 0.30, blue: 0.62, alpha: 1).setFill()
            ctx.cgContext.fillEllipse(in: CGRect(x: 640, y: 80, width: 360, height: 360))
            UIColor.white.withAlphaComponent(0.85).setFill()
            ctx.fill(CGRect(x: 80, y: 520, width: 520, height: 80))
        }
    }()

    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        guard let url = request.url else { throw URLError(.badURL) }
        func reply(_ status: Int, _ body: Data = Data(), _ headers: [String: String] = [:]) -> (Data, HTTPURLResponse) {
            (body, HTTPURLResponse(url: url, statusCode: status, httpVersion: "HTTP/1.1", headerFields: headers)!)
        }
        if url.lastPathComponent.hasPrefix("video") { return reply(404) }
        return reply(200, Self.jpeg, ["Content-Type": "image/jpeg", "ETag": "\"fake\""])
    }
}
