import Foundation

/// application/problem+json. Only `title` (the stable key) and `status` are relied on; `type` varies.
nonisolated struct ProblemDetails: Decodable, Equatable, Sendable {
    var type: String?
    var title: String?
    var status: Int?
    var detail: String?
    var traceId: String?

    static let invalidToken = "invalid_token"
    static let revoked = "revoked"
    static let tooManyPending = "too_many_pending"
    static let rateLimited = "rate_limited"
    static let serverError = "server_error"

    static func parse(_ data: Data) -> ProblemDetails? { try? JSONDecoder().decode(ProblemDetails.self, from: data) }
}
