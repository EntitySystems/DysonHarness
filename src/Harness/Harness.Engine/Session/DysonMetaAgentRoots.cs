using System.Collections.Concurrent;

namespace DysonHarness;

/// <summary>
/// Which root Meta Agent a work directory uses, and find-or-create for it. Old duplicate roots are
/// never deleted or merged: <see cref="SelectCurrent"/> picks one deterministically for everyone
/// (desktop page, voice, remote list). New duplicates are prevented by an in-process gate here plus
/// the storage guard (<see cref="DysonSessionPolicy.MetaRootExistsMessage"/>) across processes.
/// </summary>
public static class DysonMetaAgentRoots
{
    // ponytail: one gate per work directory id for the process lifetime (a few bytes each). A work
    // directory belongs to exactly one subject, so the id alone isolates subjects. Upgrade: evict on delete.
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();

    /// <summary>
    /// Current root Meta Agent: newest <see cref="DysonSessionSummary.LastActivityUtc"/>, then newest
    /// <see cref="DysonSessionSummary.CreatedUtc"/>, then highest <see cref="DysonSessionSummary.Id"/>
    /// (stable on equal timestamps). Children and non-Meta rows are ignored; null when none.
    /// </summary>
    public static DysonSessionSummary? SelectCurrent(IReadOnlyList<DysonSessionSummary> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);

        DysonSessionSummary? best = null;
        foreach (var session in sessions)
        {
            if (session.ParentSessionId is not null || !DysonSessionPolicy.IsMetaAgent(session.AgentMode))
                continue;

            if (best is null || Compare(session, best) < 0)
                best = session;
        }

        return best;
    }

    public static IComparer<DysonSessionSummary> Comparer { get; } = Comparer<DysonSessionSummary>.Create(Compare);

    /// <summary>Newest first: activity, then created, then id (all descending).</summary>
    public static int Compare(DysonSessionSummary a, DysonSessionSummary b)
    {
        var byActivity = b.LastActivityUtc.CompareTo(a.LastActivityUtc);
        if (byActivity != 0)
            return byActivity;

        var byCreated = b.CreatedUtc.CompareTo(a.CreatedUtc);
        return byCreated != 0 ? byCreated : b.Id.CompareTo(a.Id);
    }

    /// <summary>
    /// Returns the current root Meta Agent of <paramref name="workDirectoryId"/>, creating it with
    /// <paramref name="create"/> only when none exists. Callers in this process queue on one async gate;
    /// another process that wins the insert makes storage answer
    /// <see cref="DysonSessionPolicy.MetaRootExistsMessage"/>, in which case the winner is returned.
    /// <paramref name="create"/> must not call back into this method. Cancellation while queued throws.
    /// </summary>
    public static async Task<Result<(Guid Id, bool Created), string>> GetOrCreateAsync(
        IDysonSessionRepository sessions,
        Guid workDirectoryId,
        Func<CancellationToken, Task<Result<Guid, string>>> create,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(create);
        if (workDirectoryId == Guid.Empty)
            return Result<(Guid Id, bool Created), string>.AsError("Select a work directory before opening the Meta Agent.");

        var gate = Gates.GetOrAdd(workDirectoryId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var found = await FindAsync(sessions, workDirectoryId, cancellationToken).ConfigureAwait(false);
            if (found.IsError)
                return Result<(Guid Id, bool Created), string>.AsError(found.Error);
            if (found.Value is { } existing)
                return Result<(Guid Id, bool Created), string>.AsValue((existing.Id, false));

            var created = await create(cancellationToken).ConfigureAwait(false);
            if (created.IsSuccess)
                return Result<(Guid Id, bool Created), string>.AsValue((created.Value, true));

            if (created.Error?.Contains(DysonSessionPolicy.MetaRootExistsMessage, StringComparison.Ordinal) == true)
            {
                var winner = await FindAsync(sessions, workDirectoryId, cancellationToken).ConfigureAwait(false);
                if (winner.IsSuccess && winner.Value is { } other)
                    return Result<(Guid Id, bool Created), string>.AsValue((other.Id, false));
            }

            return Result<(Guid Id, bool Created), string>.AsError(created.Error ?? "Could not create the Meta Agent session.");
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<Result<DysonSessionSummary?, string>> FindAsync(
        IDysonSessionRepository sessions,
        Guid workDirectoryId,
        CancellationToken cancellationToken)
    {
        var list = await sessions.ListSessionsAsync(workDirectoryId, rootsOnly: true, cancellationToken)
            .ConfigureAwait(false);
        return list.IsError
            ? Result<DysonSessionSummary?, string>.AsError(list.Error)
            : Result<DysonSessionSummary?, string>.AsValue(SelectCurrent(list.Value));
    }
}
