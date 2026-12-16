namespace DysonHarness;

/// <summary>
/// Which A2UI surfaces and QuestionSlot-embedded questions a Meta root transcript draws. One rule for the desktop chat
/// (<c>MetaChatItems.Build</c>) and the phone feed (<c>DysonRemoteSessionFacade</c>, C34): derived from the turn list on
/// each build, nothing cached across builds, so a live and a reloaded session agree.
/// </summary>
public sealed class DysonA2uiFeedProjection
{
    public static readonly IReadOnlyDictionary<Guid, DysonUserQuestion?> NoEmbeddedQuestions =
        new Dictionary<Guid, DysonUserQuestion?>();

    private readonly IReadOnlyList<DysonAgentTurn> _turns;
    private readonly Dictionary<Guid, DysonUserQuestion>? _questions;
    private Dictionary<Guid, int>? _index;

    private DysonA2uiFeedProjection(
        IReadOnlyList<DysonAgentTurn> turns,
        int firstSurface,
        HashSet<Guid> embeddedIds,
        Dictionary<Guid, DysonUserQuestion>? questions)
    {
        _turns = turns;
        FirstSurface = firstSurface;
        EmbeddedIds = embeddedIds;
        _questions = questions;
    }

    /// <summary>Index of the oldest turn whose live surface renders (the newest-50 window); earlier surfaces are hidden.</summary>
    public int FirstSurface { get; }

    /// <summary>QuestionSlot question ids of every rendered chat surface from the window start on (the HUD is excluded).</summary>
    public HashSet<Guid> EmbeddedIds { get; }

    /// <param name="displayStart">First turn of the chat display window (desktop: <c>DysonMetaChatWindow.DisplayStart</c>); the phone pages all history, so 0.</param>
    public static DysonA2uiFeedProjection Build(IReadOnlyList<DysonAgentTurn> turns, int displayStart = 0)
    {
        ArgumentNullException.ThrowIfNull(turns);

        // Surfaces older than the newest MaxRenderedSurfaces are not drawn (their turn text still is).
        var first = DysonA2uiSurfaceWindow.FirstRenderedIndex(turns);
        var embedded = new HashSet<Guid>();
        for (var t = Math.Max(displayStart, first); t < turns.Count; t++)
        {
            // The HUD drawer is collapsible: its QuestionSlots never hide a question's chat card (see DysonMetaHud.EmbeddedQuestions).
            if (turns[t].Kind == DysonAgentTurnKind.DisplayInfo && turns[t].A2uiSurface is { Components.Count: > 0 } surface
                && !DysonMetaHud.IsHudTurn(turns[t]))
                embedded.UnionWith(DysonA2uiSurfaces.QuestionSlotIds(surface));
        }

        // All turns, not just the window: an embedded question may be older than the display window.
        Dictionary<Guid, DysonUserQuestion>? questions = null;
        if (embedded.Count > 0)
        {
            questions = [];
            foreach (var turn in turns)
            {
                if (turn.Kind == DysonAgentTurnKind.DisplayInfo && turn.UserQuestion is { } question)
                    questions[question.Id] = question;
            }
        }

        return new DysonA2uiFeedProjection(turns, first, embedded, questions);
    }

    /// <summary>A question placed by a QuestionSlot shows only inside that layout; its own card hides.</summary>
    public bool IsEmbedded(DysonAgentTurn turn) => turn.UserQuestion is { } own && EmbeddedIds.Contains(own.Id);

    /// <summary>Position of <paramref name="turn"/> in the turn list this projection was built from; -1 when absent.</summary>
    public int IndexOf(DysonAgentTurn turn)
    {
        if (_index is null)
        {
            var map = new Dictionary<Guid, int>(_turns.Count);
            for (var i = 0; i < _turns.Count; i++)
                map[_turns[i].Id] = i;
            _index = map;
        }

        return _index.GetValueOrDefault(turn.Id, -1);
    }

    /// <summary>
    /// The surface to draw on <paramref name="turn"/> at <paramref name="index"/>, or null: a voice utterance, an aged-out
    /// surface (its question-bound turn then shows the standalone card), and a surface forwarding an embedded question
    /// (the slot draws the derived card).
    /// </summary>
    public DysonA2uiSurface? SurfaceFor(DysonAgentTurn turn, int index, bool voiceInput) =>
        voiceInput
        || index < FirstSurface
        || (IsEmbedded(turn) && turn.A2uiSurface?.QuestionId == turn.UserQuestion!.Id)
            ? null
            : turn.A2uiSurface;

    /// <summary>
    /// The host-derived question card (C34c) the phone draws on <paramref name="turn"/>, or null: a voice utterance, an embedded
    /// question, no question, a build failure, or a rendered bound form (that form is the card). A stub (failed bound create)
    /// keeps its <see cref="DysonA2uiSurface.LastError"/> on the derived card, as the desktop shows it.
    /// </summary>
    public DysonA2uiSurface? QuestionCardFor(DysonAgentTurn turn, int index, bool voiceInput)
    {
        if (voiceInput || turn.UserQuestion is not { } question || IsEmbedded(turn)
            || SurfaceFor(turn, index, voiceInput) is { Components.Count: > 0 })
        {
            return null;
        }

        var built = DysonA2uiQuestionCard.Build(question);
        if (built.IsError)
            return null;
        return turn.A2uiSurface is { LastError: { } error } ? built.Value with { LastError = error } : built.Value;
    }

    /// <summary>Each QuestionSlot id of <paramref name="surface"/> with its question; null means withdrawn or unknown.</summary>
    public IReadOnlyDictionary<Guid, DysonUserQuestion?> EmbeddedFor(DysonA2uiSurface surface)
    {
        var ids = DysonA2uiSurfaces.QuestionSlotIds(surface);
        if (ids.Count == 0 || _questions is null)
            return NoEmbeddedQuestions;

        var map = new Dictionary<Guid, DysonUserQuestion?>(ids.Count);
        foreach (var id in ids)
            map[id] = _questions.GetValueOrDefault(id);
        return map;
    }
}
