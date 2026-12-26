import Foundation
import os

/// A typed topic. The name routes; `T` is the one payload type the topic carries. Only `Topics` creates them.
nonisolated struct Topic<T: Sendable>: Hashable, Sendable {
    let name: String
    let buffer: Int
    init(_ name: String, buffer: Int) { self.name = name; self.buffer = buffer }
}

/// The app-wide event bus (docs/mobile/README.md, App event bus). The bus says what just happened; an `@Observable` model says
/// what is true now, so read the model when you start. One `AsyncStream` per subscriber, `.bufferingNewest(topic.buffer)`,
/// no replay. A plain class, never a singleton: the app environment owns one, each test makes its own.
nonisolated final class AppEventBus: Sendable {
    private typealias Sink = @Sendable (any Sendable) -> Void
    private let sinks = OSAllocatedUnfairLock(initialState: [String: [UUID: Sink]]())

    init() {}

    /// Never suspends, never fails; safe from any thread. With no subscriber the event is dropped.
    func publish<T: Sendable>(_ topic: Topic<T>, _ event: T) {
        let targets = sinks.withLock { $0[topic.name].map { Array($0.values) } ?? [] }
        for sink in targets { sink(event) }
    }

    /// The subscription is registered when this call returns (not on first iteration), so subscribe before the action whose
    /// events you need. It is removed when the stream's consumer ends or is cancelled; the topic key goes with its last one.
    func subscribe<T: Sendable>(_ topic: Topic<T>) -> AsyncStream<T> {
        AsyncStream(bufferingPolicy: .bufferingNewest(topic.buffer)) { continuation in
            let id = UUID()
            let name = topic.name
            sinks.withLock { $0[name, default: [:]][id] = { event in if let e = event as? T { continuation.yield(e) } } }
            continuation.onTermination = { [sinks] _ in
                sinks.withLock {
                    $0[name]?[id] = nil
                    if $0[name]?.isEmpty == true { $0[name] = nil }
                }
            }
        }
    }

    func hasSubscribers(_ topic: Topic<some Sendable>) -> Bool { subscriberCount(topic) > 0 }

    func subscriberCount(_ topic: Topic<some Sendable>) -> Int { sinks.withLock { $0[topic.name]?.count ?? 0 } }
}
