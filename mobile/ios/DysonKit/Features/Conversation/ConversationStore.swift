import Foundation

/// S6.d5 / S6.d6: a prompt shown before the server echoes its turn.
nonisolated struct PendingSend: Equatable, Sendable, Identifiable {
    var clientMessageId: String
    var text: String
    var queued = false
    var turnId: String?
    var failed = false
    /// Kept so a failed send can be retried and the bubble can show its image chip.
    var images: [PreparedImage] = []
    var id: String { clientMessageId }
}

/// The turns of one conversation (oldest first) plus the optimistic sends. A value type: every rule is testable without a hub.
nonisolated struct ConversationStore: Equatable, Sendable {
    var turns: [TurnDto] = []
    var pending: [PendingSend] = []
    var hasMore = false

    /// Replace by id, else insert by `startedUtc` (a new newest turn lands at the end). Idempotent. Drops the pending sends the
    /// turn reconciles: by `turnId`, or by the echoed `clientMessageId`.
    mutating func apply(_ turn: TurnDto) {
        // Searches from the end: pushes almost always touch the newest turns, so this is O(1) in practice.
        if let i = turns.lastIndex(where: { $0.id == turn.id }) {
            turns[i] = turn
        } else if let at = DysonDate.parse(turn.startedUtc) {
            var pos = turns.count
            while pos > 0, (DysonDate.parse(turns[pos - 1].startedUtc) ?? .distantPast) > at { pos -= 1 }
            turns.insert(turn, at: pos)
        } else {
            turns.append(turn)
        }
        pending.removeAll { $0.turnId == turn.id || (turn.clientMessageId != nil && $0.clientMessageId == turn.clientMessageId) }
    }

    mutating func apply(_ list: [TurnDto]) { for t in list { apply(t) } }

    /// An older page (`beforeTurnId`): merged by id like any other turns, so overlapping pages never duplicate.
    mutating func prepend(older: [TurnDto], hasMore more: Bool) {
        apply(older)
        hasMore = more
    }

    /// Replaces everything held (the `unknown_turn` reload); pending sends stay.
    mutating func replace(with list: [TurnDto], hasMore more: Bool) {
        turns = []
        apply(list)
        hasMore = more
    }

    /// Where a reconnect catch-up starts (`GetConversation(sinceTurnId:)`, inclusive): the oldest unfinished turn, else the newest.
    var catchUpCursor: String? { (turns.first { $0.completedUtc == nil } ?? turns.last)?.id }

    // MARK: Optimistic sends

    mutating func addPending(_ p: PendingSend) { pending.append(p) }

    mutating func removePending(_ clientMessageId: String) { pending.removeAll { $0.clientMessageId == clientMessageId } }

    mutating func markFailed(_ clientMessageId: String) {
        if let i = pending.firstIndex(where: { $0.clientMessageId == clientMessageId }) { pending[i].failed = true }
    }

    /// The hub accepted the send: the bubble goes when its turn is already here (echo or turnId), else it learns its turn id.
    mutating func markAccepted(_ clientMessageId: String, _ r: SendPromptResult) {
        let echoed = turns.contains { $0.id == r.turnId || $0.clientMessageId == clientMessageId }
        if echoed { removePending(clientMessageId); return }
        if let i = pending.firstIndex(where: { $0.clientMessageId == clientMessageId }) {
            pending[i].turnId = r.turnId
            pending[i].queued = r.queued
        }
    }

    /// Shows an answer at once (the next `TurnUpserted` carries the server's copy).
    mutating func setAnswer(_ answer: QuestionAnswerDto, questionId: String) {
        for i in turns.indices where turns[i].question?.id == questionId { turns[i].question?.answer = answer }
    }

    func turnHolding(questionId: String) -> TurnDto? { turns.first { $0.question?.id == questionId } }
}
