import Foundation
import Observation

/// PipelineRun (C36) snapshot state and its poll loop (port of Android `PipelineRunView`'s effect). One snapshot now, then one every
/// 10 s while the last snapshot says the pipeline is active. A failed fetch keeps the previous snapshot and polls on. The view runs
/// `poll` in `.task(id:)`, so leaving the screen (or a surface update that points the component elsewhere) cancels it.
@Observable @MainActor
final class PipelineCardModel {
    /// Desktop: 10 s.
    static let interval: Duration = .seconds(10)

    /// The latest snapshot; nil until the first one arrived.
    private(set) var card: PipelineCardDto?

    /// Whether another fetch follows a result: only an `ok` snapshot with `isActive == false` ends the loop.
    nonisolated static func shouldPoll(after result: Result<PipelineCardDto, Error>) -> Bool {
        if case .success(let c) = result { return c.isActive }
        return true
    }

    /// Runs until an inactive snapshot arrives or the task is cancelled. `sleep` is injectable for tests.
    func poll(
        fetch: @MainActor () async throws -> PipelineCardDto,
        sleep: @MainActor (Duration) async throws -> Void = { try await Task.sleep(for: $0) }
    ) async {
        while !Task.isCancelled {
            let result: Result<PipelineCardDto, Error>
            do { result = .success(try await fetch()) } catch { result = .failure(error) }
            if Task.isCancelled { return }
            if case .success(let c) = result { card = c }
            guard Self.shouldPoll(after: result) else { return }
            do { try await sleep(Self.interval) } catch { return }
        }
    }
}
