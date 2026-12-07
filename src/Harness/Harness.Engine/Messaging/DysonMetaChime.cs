namespace DysonHarness;

/// <summary>
/// Decides which newly added turns make the desktop chime: a visible Meta chat bubble on a root Meta Agent
/// session (post, question, secure-data request, new A2UI surface). Voice echoes, A2UI error stubs, drones and
/// non-Meta sessions stay silent.
/// </summary>
public static class DysonMetaChime
{
    /// <summary>Harness voice notices ("[voice] switched the screen…") happen while the user is talking: no chime.</summary>
    public const string VoiceNoticePrefix = "[voice] ";

    public static bool Applies(DysonAgentSession session, DysonAgentTurn turn) =>
        DysonRemoteSessionFacade.IsMetaRoot(session)
        && turn.Kind == DysonAgentTurnKind.DisplayInfo
        && DysonRemoteSessionFacade.IsRemoteVisible(turn)
        && !DysonVoiceMode.IsVoiceInputDisplay(turn)
        && !(turn.AssistantText?.StartsWith(VoiceNoticePrefix, StringComparison.Ordinal) ?? false)
        && !(turn.A2uiSurface is { Revision: 0, LastError: not null });
}

/// <summary>
/// Lock-free "at most one per window" gate. <see cref="TryEnter"/> returns true for the first caller in a
/// window; later calls inside the window return false.
/// </summary>
public sealed class DysonChimeThrottle(TimeSpan window)
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(3);

    private readonly long _windowTicks = window.Ticks;
    private long _lastTicks = long.MinValue;

    public bool TryEnter(DateTimeOffset now)
    {
        var nowTicks = now.UtcTicks;
        while (true)
        {
            var last = Interlocked.Read(ref _lastTicks);
            // A clock stepped backwards (negative delta) re-opens the gate instead of muting until it catches up.
            var delta = nowTicks - last;
            if (last != long.MinValue && delta >= 0 && delta < _windowTicks)
                return false;

            if (Interlocked.CompareExchange(ref _lastTicks, nowTicks, last) == last)
                return true;
        }
    }
}
