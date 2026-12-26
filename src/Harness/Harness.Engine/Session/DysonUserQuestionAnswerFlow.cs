namespace DysonHarness;

/// <summary>Normal turn built from a recorded question answer, plus the answer so a failed send can clear it.</summary>
public sealed record DysonUserQuestionAnswerTurn(DysonAgentTurn Turn, DysonUserQuestionAnswer Answer);

/// <summary>
/// Engine core of answering a Meta <c>PostUserQuestion</c> card: record the answer on the card, find the
/// card, look up the pending row id and build the Normal answer turn with its hidden instruction.
/// Hosts then queue or start the turn, clear the answer on failure
/// (<see cref="DysonAgentSession.TryClearUserQuestionAnswer"/>) and delete the pending row on success
/// (<see cref="DysonPendingUserQuestionHooks.DeleteAnsweredAsync"/>).
/// </summary>
public static class DysonUserQuestionAnswerFlow
{
    /// <summary>
    /// Records the answer and builds the turn. Any error leaves the card unanswered (the answer is cleared here).
    /// Parked parent-event reminders are a host concern and are not appended here.
    /// </summary>
    public static async Task<Result<DysonUserQuestionAnswerTurn, string>> BuildAnswerTurnAsync(
        DysonAgentSession session,
        Guid questionId,
        IReadOnlyList<string> selected,
        string? customText,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(selected);

        var recorded = session.TryRecordUserQuestionAnswer(questionId, selected, customText);
        if (recorded.IsError)
            return Result<DysonUserQuestionAnswerTurn, string>.AsError(recorded.Error);

        var answer = recorded.Value;
        DysonUserQuestion? question = null;
        foreach (var candidate in session.Turns)
        {
            if (candidate.Kind == DysonAgentTurnKind.DisplayInfo
                && candidate.UserQuestion is { } posted
                && posted.Id == questionId)
            {
                question = posted;
                break;
            }
        }

        if (question?.Answer is null)
        {
            session.TryClearUserQuestionAnswer(questionId, answer.AnsweredUtc);
            return Result<DysonUserQuestionAnswerTurn, string>.AsError("PostUserQuestion: not found.");
        }

        if (session.PersistenceId == Guid.Empty)
        {
            session.TryClearUserQuestionAnswer(questionId, answer.AnsweredUtc);
            return Result<DysonUserQuestionAnswerTurn, string>.AsError("Session is not persisted.");
        }

        var pendingId = await DysonPendingUserQuestionHooks.FindPendingIdAsync(session, questionId, cancellationToken)
            .ConfigureAwait(false);
        var turn = DysonAgentSession.CreateNormalTurn(DysonUserQuestion.FormatAnswerPrompt(question, pendingId));
        turn.HiddenInstruction = DysonUserQuestion.FormatHiddenInstruction(question);
        return Result<DysonUserQuestionAnswerTurn, string>.AsValue(new DysonUserQuestionAnswerTurn(turn, answer));
    }
}
