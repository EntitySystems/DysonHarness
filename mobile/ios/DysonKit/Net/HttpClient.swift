import Foundation

/// Where a host lives and which certificate it must present. Always https; `id` is the TXT / info `id`.
nonisolated struct HostEndpoint: Equatable, Hashable, Codable, Sendable {
    var id: String
    var address: String
    var port: Int
    var fingerprint: String

    /// False for anything that cannot be an authority host ("http://x", "a b", "1.2.3.4/").
    static func isValidHost(_ host: String) -> Bool {
        guard !host.isEmpty, host.rangeOfCharacter(from: CharacterSet(charactersIn: " /?#@\\\t\n")) == nil else { return false }
        return URL(string: "https://\(authorityHost(host)):1/") != nil
    }

    static func authorityHost(_ h: String) -> String { h.contains(":") && !h.hasPrefix("[") ? "[\(h)]" : h }
}

/// Expected failures are values, never exceptions.
nonisolated enum ApiResult<T: Sendable>: Sendable {
    case ok(T)
    case httpError(code: Int, problem: ProblemDetails?)
    case rateLimited(retryAfterS: Int, tooManyPending: Bool)
    case notFound
    case serverError
    case unreachable
    case pinMismatch
    /// 401: `problem.title` is `revoked` or `invalid_token` (see `revoked`).
    case unauthorized(problem: ProblemDetails?)

    var value: T? { if case .ok(let v) = self { v } else { nil } }
    var revoked: Bool { if case .unauthorized(let p) = self { p?.title == ProblemDetails.revoked } else { false } }
}

nonisolated extension ApiResult: Equatable where T: Equatable {}

nonisolated enum TransportError: Error, Equatable, Sendable {
    case pinMismatch, notHttp
}

nonisolated protocol HttpTransport: Sendable {
    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse)
    /// Sends `file` as the request body (C33). `URLSessionTransport` streams it from disk.
    func upload(_ request: URLRequest, fromFile file: URL) async throws -> (Data, HTTPURLResponse)
}

nonisolated extension HttpTransport {
    /// ponytail: reads the whole file into memory; only scripted transports (tests, fake mode) use this default.
    func upload(_ request: URLRequest, fromFile file: URL) async throws -> (Data, HTTPURLResponse) {
        var r = request
        r.httpBody = try Data(contentsOf: file)
        return try await send(r)
    }
}

/// A `URLSession` whose delegate pins (or captures) the server certificate.
nonisolated struct URLSessionTransport: HttpTransport {
    let session: URLSession
    let delegate: PinnedSessionDelegate

    init(delegate: PinnedSessionDelegate) {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 10
        config.httpCookieStorage = nil
        config.urlCache = nil
        // ponytail: the session retains its delegate until the process ends; fine for a handful of hosts.
        self.session = URLSession(configuration: config, delegate: delegate, delegateQueue: nil)
        self.delegate = delegate
    }

    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        try await run { try await session.data(for: request) }
    }

    /// Streamed from disk (`upload(for:fromFile:)`): the share extension never holds a file in memory.
    func upload(_ request: URLRequest, fromFile file: URL) async throws -> (Data, HTTPURLResponse) {
        try await run { try await session.upload(for: request, fromFile: file) }
    }

    private func run(_ call: () async throws -> (Data, URLResponse)) async throws -> (Data, HTTPURLResponse) {
        do {
            let (data, response) = try await call()
            guard let http = response as? HTTPURLResponse else { throw TransportError.notHttp }
            return (data, http)
        } catch {
            if delegate.consumeMismatch() { throw TransportError.pinMismatch }
            throw error
        }
    }
}

/// REST client for one host (C3-C7, C17 and the generic bearer calls the hub client needs). All requests go through a pinned
/// session; there is no unpinned client.
nonisolated final class HttpClient: Sendable {
    static let userAgent = "DysonRemote-iOS"

    let address: String
    let port: Int
    private let transport: HttpTransport

    init(address: String, port: Int, transport: HttpTransport) {
        self.address = address
        self.port = port
        self.transport = transport
    }

    convenience init(endpoint: HostEndpoint) {
        self.init(
            address: endpoint.address, port: endpoint.port,
            transport: URLSessionTransport(delegate: PinnedSessionDelegate(pin: endpoint.fingerprint)))
    }

    /// A client that trusts anything and records the leaf hash it saw; only for the manual `/info` probe.
    static func capturing(address: String, port: Int) -> (client: HttpClient, capture: PinnedSessionDelegate) {
        let delegate = PinnedSessionDelegate(mode: .capture)
        return (HttpClient(address: address, port: port, transport: URLSessionTransport(delegate: delegate)), delegate)
    }

    func url(_ path: [String], query: [URLQueryItem] = []) -> URL? {
        guard HostEndpoint.isValidHost(address) else { return nil }
        guard var c = URLComponents(string: "https://\(HostEndpoint.authorityHost(address)):\(port)") else { return nil }
        c.percentEncodedPath = "/" + path.map { $0.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? $0 }.joined(separator: "/")
        if !query.isEmpty { c.queryItems = query }
        return c.url
    }

    /// Runs one request and maps the outcome. `decode` turns a 2xx body into the result.
    func request<T: Sendable>(
        _ method: String = "GET", _ path: [String], query: [URLQueryItem] = [], token: String? = nil, body: Data? = nil,
        timeout: TimeInterval = 10, decode: @Sendable (Data) throws -> T
    ) async -> ApiResult<T> {
        guard let url = url(path, query: query) else { return .unreachable }
        var req = URLRequest(url: url, timeoutInterval: timeout)
        req.httpMethod = method
        req.setValue(Self.userAgent, forHTTPHeaderField: "User-Agent")
        if let token { req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization") }
        if let body {
            req.httpBody = body
            req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        }
        do {
            let (data, http) = try await transport.send(req)
            return Self.map(status: http.statusCode, retryAfter: http.value(forHTTPHeaderField: "Retry-After"), body: data, decode: decode)
        } catch TransportError.pinMismatch {
            return .pinMismatch
        } catch {
            return .unreachable
        }
    }

    func json<T: Decodable & Sendable>(
        _ method: String = "GET", _ path: [String], query: [URLQueryItem] = [], token: String? = nil, body: Data? = nil,
        timeout: TimeInterval = 10, as type: T.Type = T.self
    ) async -> ApiResult<T> {
        await request(method, path, query: query, token: token, body: body, timeout: timeout) { try JSONDecoder().decode(T.self, from: $0) }
    }

    func empty(_ method: String, _ path: [String], token: String? = nil, timeout: TimeInterval = 10) async -> ApiResult<Void> {
        await request(method, path, token: token, timeout: timeout) { _ in () }
    }

    // MARK: Mapping

    private static let defaultRetryTooManyPendingS = 30
    private static let defaultRetryS = 5

    /// Maps a finished response. A 429 is never `unauthorized`; Retry-After is seconds (1...3600), defaulting to 30 s for
    /// `too_many_pending` and 5 s otherwise.
    static func map<T: Sendable>(status: Int, retryAfter: String?, body: Data, decode: (Data) throws -> T) -> ApiResult<T> {
        if (200...299).contains(status) {
            do { return .ok(try decode(body)) } catch { return .serverError }
        }
        let problem = ProblemDetails.parse(body)
        switch status {
        case 401: return .unauthorized(problem: problem)
        case 404: return .notFound
        case 429:
            let pending = problem?.title == ProblemDetails.tooManyPending
            let seconds = retryAfter.flatMap { Int($0.trimmingCharacters(in: .whitespaces)) }.map { min(max($0, 1), 3600) }
            return .rateLimited(retryAfterS: seconds ?? (pending ? defaultRetryTooManyPendingS : defaultRetryS), tooManyPending: pending)
        case 500...: return .serverError
        default: return .httpError(code: status, problem: problem)
        }
    }

    // MARK: Pairing and identity calls

    /// `GET /api/remote/info` (unauthenticated).
    func info(timeout: TimeInterval = 10) async -> ApiResult<InfoDto> {
        await json("GET", ["api", "remote", "info"], timeout: timeout)
    }

    func createAuthRequest(deviceName: String, appVersion: String) async -> ApiResult<AuthRequestCreated> {
        guard let body = try? JSONEncoder().encode(AuthRequestBody(deviceName: deviceName, appVersion: appVersion)) else { return .unreachable }
        return await json("POST", ["api", "remote", "auth", "requests"], body: body)
    }

    func pollAuthRequest(ticketId: String) async -> ApiResult<AuthPoll> {
        await json("GET", ["api", "remote", "auth", "requests", ticketId])
    }

    func cancelAuthRequest(ticketId: String) async -> ApiResult<Void> {
        await empty("DELETE", ["api", "remote", "auth", "requests", ticketId])
    }

    func me(token: String) async -> ApiResult<MeDto> {
        await json("GET", ["api", "remote", "me"], token: token)
    }

    /// The device unpairs itself (revokes its token).
    func deleteMe(token: String, timeout: TimeInterval = 10) async -> ApiResult<Void> {
        await empty("DELETE", ["api", "remote", "me"], token: token, timeout: timeout)
    }

    // MARK: Share uploads (C33)

    /// `POST /api/remote/uploads?fileName=<leaf>`: the file streamed as `application/octet-stream`, `201 { uploadId, fileName, size }`.
    /// An old desktop answers `404` (`.notFound`). The desktop reads the whole body before it answers, so the timeout is long.
    func upload(fileURL: URL, fileName: String, token: String, timeout: TimeInterval = 120) async -> ApiResult<UploadDto> {
        guard let base = url(["api", "remote", "uploads"]), var c = URLComponents(url: base, resolvingAgainstBaseURL: false) else {
            return .unreachable
        }
        let allowed = CharacterSet.alphanumerics.union(CharacterSet(charactersIn: "-._~")) // `+`, `&`, `=` and spaces are encoded
        c.percentEncodedQuery = "fileName=" + (fileName.addingPercentEncoding(withAllowedCharacters: allowed) ?? fileName)
        guard let target = c.url else { return .unreachable }
        var req = URLRequest(url: target, timeoutInterval: timeout)
        req.httpMethod = "POST"
        req.setValue(Self.userAgent, forHTTPHeaderField: "User-Agent")
        req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        req.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        do {
            let (data, http) = try await transport.upload(req, fromFile: fileURL)
            return Self.map(status: http.statusCode, retryAfter: http.value(forHTTPHeaderField: "Retry-After"), body: data) {
                try JSONDecoder().decode(UploadDto.self, from: $0)
            }
        } catch TransportError.pinMismatch {
            return .pinMismatch
        } catch {
            return .unreachable
        }
    }
}
