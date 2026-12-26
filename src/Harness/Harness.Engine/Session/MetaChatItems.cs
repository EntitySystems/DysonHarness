using System.IO;
using System.Text.Json.Nodes;

namespace DysonHarness;

public enum MetaChatRole
{
    User,
    Agent,
}

/// <summary>Image thumb on a meta user bubble. <see cref="Src"/> is a remote URL or a data URL.</summary>
public readonly record struct MetaChatThumb(string Src, string Alt);

/// <summary>One bubble in the Meta Agent simple chat (user, posted message, or queued prompt).</summary>
public readonly record struct MetaChatItem(
    string Key,
    MetaChatRole Role,
    string Text,
    bool Pending,
    Guid? QueuedId)
{
    /// <summary>User-image thumbs. Empty for comments, agent posts, and queued text.</summary>
    public IReadOnlyList<MetaChatThumb> Thumbs { get; init; } = [];

    /// <summary>File-name chips parsed from local paths. Never a directory or URL.</summary>
    public IReadOnlyList<string> FileNames { get; init; } = [];

    /// <summary>Buttons on an agent DisplayInfo bubble. Empty everywhere else.</summary>
    public IReadOnlyList<DysonConversationAction> Actions { get; init; } = [];

    /// <summary>Source turn for an agent DisplayInfo bubble. Null for user and queued rows.</summary>
    public Guid? TurnId { get; init; }

    /// <summary>Visualization opened from a DisplayInfo bubble. Null everywhere else.</summary>
    public Guid? VisualizationId { get; init; }

    /// <summary>Question card on a DisplayInfo bubble. Null everywhere else.</summary>
    public DysonUserQuestion? UserQuestion { get; init; }

    /// <summary>Secrets card on a DisplayInfo bubble. Null everywhere else. Never a value.</summary>
    public DysonSecureDataRequest? SecureDataRequest { get; init; }

    /// <summary>A2UI surface on a DisplayInfo bubble (may be a stub with only LastError). Null everywhere else.</summary>
    public DysonA2uiSurface? A2uiSurface { get; init; }

    /// <summary>
    /// Questions placed by this item's QuestionSlots, looked up in all turns. Null value: withdrawn or unknown.
    /// </summary>
    public IReadOnlyDictionary<Guid, DysonUserQuestion?> EmbeddedQuestions { get; init; } = MetaChatItems.NoEmbeddedQuestions;
}

/// <summary>Comment requested on one bubble. <see cref="Excerpt"/> is the quoted text, already through <c>FormatExcerpt</c>.</summary>
public readonly record struct MetaChatCommentRequest(Guid TurnId, bool FromAgent, string Excerpt);

/// <summary>Click on a meta-chat conversation action button. Index is into that turn's actions.</summary>
public readonly record struct MetaChatActionClick(Guid TurnId, int Index);

/// <summary>Click on an A2UI ActionButton. <see cref="Func"/> is a built-in key from the validated surface.</summary>
public readonly record struct MetaChatFuncClick(Guid TurnId, string Func);

/// <summary>
/// Button click on an A2UI surface. The host resolves it against the stored surface (or, for
/// <c>dyson_question_*</c>, the server-rebuilt card); only the component id and local model come from here.
/// </summary>
public readonly record struct MetaChatA2uiAction(Guid TurnId, string SurfaceId, string SourceComponentId, JsonObject LocalModel);

/// <summary>Per-surface busy flag and host error for A2UI actions in the meta feed, keyed by surface id.</summary>
public sealed class MetaChatA2uiState
{
    private readonly HashSet<string> _busy = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _errors = new(StringComparer.Ordinal);

    /// <summary>Bumps on every change so views holding this state know to re-render.</summary>
    public int Version { get; private set; }

    public bool IsBusy(string surfaceId) => _busy.Contains(surfaceId);

    public string? ErrorFor(string surfaceId) => _errors.GetValueOrDefault(surfaceId);

    /// <summary>Marks the surface busy and clears its error. False when it is already busy.</summary>
    public bool TryBegin(string surfaceId)
    {
        if (!_busy.Add(surfaceId))
            return false;
        _errors.Remove(surfaceId);
        Version++;
        return true;
    }

    public void End(string surfaceId)
    {
        if (_busy.Remove(surfaceId))
            Version++;
    }

    /// <summary>Empty clears the error.</summary>
    public void NoteError(string surfaceId, string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            _errors.Remove(surfaceId);
        else
            _errors[surfaceId] = error;
        Version++;
    }
}

/// <summary>
/// Plain-text Meta Agent transcript: user instructions, injected comments, and DisplayInfo posts.
/// Tool calls, reasoning, and harness turns stay out. Root Meta history shows the newest
/// <see cref="DysonMetaChatWindow.MaxInteractions"/> bubbles; queued prompts follow outside the cap.
/// </summary>
public static class MetaChatItems
{
    public static readonly IReadOnlyDictionary<Guid, DysonUserQuestion?> NoEmbeddedQuestions =
        DysonA2uiFeedProjection.NoEmbeddedQuestions;

    /// <summary>
    /// Turn id and side of a commentable bubble key: <c>u:{guid}</c> and <c>c:{guid}:{n}</c> are the user,
    /// <c>a:{guid}</c> is the Meta Agent. Queued (<c>q:</c>) and malformed keys are not commentable.
    /// </summary>
    public static bool TryParseCommentKey(string? key, out Guid turnId, out bool fromAgent)
    {
        turnId = Guid.Empty;
        fromAgent = false;
        if (key is null || key.Length < 3 || key[1] != ':')
            return false;

        var rest = key.AsSpan(2);
        switch (key[0])
        {
            case 'u':
            case 'a':
                if (!Guid.TryParseExact(rest, "D", out turnId))
                    return false;
                fromAgent = key[0] == 'a';
                return true;
            case 'c':
                var sep = rest.IndexOf(':');
                if (sep < 0 || !int.TryParse(rest[(sep + 1)..], out var n) || n < 0)
                    return false;
                return Guid.TryParseExact(rest[..sep], "D", out turnId);
            default:
                return false;
        }
    }

    public static IReadOnlyList<MetaChatItem> Build(
        IReadOnlyList<DysonAgentTurn> turns,
        IReadOnlyList<QueuedPrompt> queued)
    {
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(queued);

        var start = DysonMetaChatWindow.DisplayStart(turns);
        var items = new List<MetaChatItem>(turns.Count - start + queued.Count);
        // Surface window and QuestionSlot embedding: one rule shared with the remote feed (DysonA2uiFeedProjection).
        var projection = DysonA2uiFeedProjection.Build(turns, start);
        for (var t = start; t < turns.Count; t++)
        {
            var turn = turns[t];
            // One visible-turn rule, shared with the remote projection (DysonRemoteSessionFacade).
            if (!DysonMetaChatWindow.IsVisible(turn))
                continue;

            // Automatic CI/CD batches are the model's context, not a user bubble.
            if (DysonMetaChatWindow.ShowsInstruction(turn))
            {
                var text = turn.Instruction ?? "";
                var thumbs = ThumbsFrom(turn);
                var fileNames = FileNamesFromHiddenInstruction(turn.HiddenInstruction);
                if (!string.IsNullOrWhiteSpace(text)
                    || thumbs.Count > 0
                    || !string.IsNullOrWhiteSpace(turn.HiddenInstruction))
                {
                    items.Add(new MetaChatItem(
                        $"u:{turn.Id:D}",
                        MetaChatRole.User,
                        text,
                        Pending: false,
                        QueuedId: null)
                    {
                        Thumbs = thumbs,
                        FileNames = fileNames,
                    });
                }
            }

            var commentIndex = 0;
            foreach (var segment in turn.ReasoningLog)
            {
                if (!DysonMetaChatWindow.IsChatComment(segment))
                    continue;

                items.Add(new MetaChatItem(
                    $"c:{turn.Id:D}:{commentIndex}",
                    MetaChatRole.User,
                    segment.Text,
                    Pending: false,
                    QueuedId: null));
                commentIndex++;
            }

            if (turn.Kind == DysonAgentTurnKind.DisplayInfo
                && !string.IsNullOrWhiteSpace(turn.AssistantText))
            {
                // A voice utterance is the user's bubble. The prefix is stored on the turn, so reload keeps the side.
                var voiceInput = DysonVoiceMode.IsVoiceInputDisplay(turn);
                // A question placed by a QuestionSlot shows only inside that layout; its own card (and any
                // surface bound to it) hides here. Derived, so deleting the layout brings the card back.
                var embeddedHere = projection.IsEmbedded(turn);
                // A surface forwarding that embedded question hides with it; the slot draws the derived card.
                // An aged-out surface hides too: its question-bound turn then shows the standalone card, which answers.
                var surface = projection.SurfaceFor(turn, t, voiceInput);
                var rendered = surface is { Components.Count: > 0 };
                items.Add(new MetaChatItem(
                    voiceInput ? $"u:{turn.Id:D}" : $"a:{turn.Id:D}",
                    voiceInput ? MetaChatRole.User : MetaChatRole.Agent,
                    turn.AssistantText,
                    Pending: false,
                    QueuedId: null)
                {
                    // The surface wins: a rendered surface's ActionButtons are the actions.
                    Actions = voiceInput || rendered ? [] : turn.ConversationActions,
                    TurnId = voiceInput ? null : turn.Id,
                    VisualizationId = voiceInput ? null : turn.VisualizationId,
                    UserQuestion = voiceInput || embeddedHere ? null : turn.UserQuestion,
                    SecureDataRequest = voiceInput ? null : turn.SecureDataRequest,
                    A2uiSurface = surface,
                    EmbeddedQuestions = rendered ? projection.EmbeddedFor(surface!) : NoEmbeddedQuestions,
                });
            }
        }

        // The window's oldest turn can carry several bubbles; drop its extras past the cap.
        if (items.Count > DysonMetaChatWindow.MaxInteractions)
            items.RemoveRange(0, items.Count - DysonMetaChatWindow.MaxInteractions);

        foreach (var queuedPrompt in queued)
        {
            if (!QueuedRowVisible(queuedPrompt))
                continue;

            items.Add(new MetaChatItem(
                $"q:{queuedPrompt.Id:D}",
                MetaChatRole.User,
                queuedPrompt.Text ?? "",
                Pending: true,
                queuedPrompt.Id));
        }

        return items;
    }

    /// <summary>
    /// Words come from <see cref="QueuedPrompt.Text"/>. <see cref="QueuedPrompt.HasAttachments"/>
    /// keeps an attachment-only queue row (empty text) visible.
    /// </summary>
    private static bool QueuedRowVisible(QueuedPrompt queuedPrompt) =>
        !DysonInjectedUserComments.IsPipelineText(queuedPrompt.Text)
        && (!string.IsNullOrWhiteSpace(queuedPrompt.Text) || queuedPrompt.HasAttachments);

    private static IReadOnlyList<MetaChatThumb> ThumbsFrom(DysonAgentTurn turn)
    {
        if (turn.UserImages.Count == 0)
            return [];

        var thumbs = new List<MetaChatThumb>(turn.UserImages.Count);
        foreach (var image in turn.UserImages)
        {
            string? src = null;
            if (!string.IsNullOrWhiteSpace(image.RemoteUrl))
                src = image.RemoteUrl;
            else if (!string.IsNullOrWhiteSpace(image.Base64Data))
                src = $"data:{image.MimeType};base64,{image.Base64Data}";

            if (src is null)
                continue;

            thumbs.Add(new MetaChatThumb(src, image.FileName));
        }

        return thumbs;
    }

    /// <summary>
    /// File-name chips from the <c>Attached paths:</c> block. Stops at a later
    /// <c>Attached …:</c> header so a URL block is never a chip.
    /// </summary>
    private static IReadOnlyList<string> FileNamesFromHiddenInstruction(string? hidden)
    {
        if (string.IsNullOrWhiteSpace(hidden))
            return [];

        var names = new List<string>();
        var inPaths = false;
        foreach (var raw in hidden.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0)
                continue;

            if (line.StartsWith("Attached ", StringComparison.OrdinalIgnoreCase)
                && line.EndsWith(':'))
            {
                inPaths = line.Equals("Attached paths:", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inPaths || !line.StartsWith("- ", StringComparison.Ordinal))
                continue;

            var path = line[2..].Trim();
            if (path.Length == 0)
                continue;

            var name = Path.GetFileName(path.Replace('/', Path.DirectorySeparatorChar));
            names.Add(string.IsNullOrWhiteSpace(name) ? path : name);
        }

        return names;
    }
}

/// <summary>
/// Queued composer prompt preview for the active session.
/// <paramref name="Text"/> is the typed words only (never paths or URLs).
/// <paramref name="HasAttachments"/> is true when the turn has images or a non-empty
/// <see cref="DysonAgentTurn.HiddenInstruction"/>, so an attachment-only row still renders.
/// </summary>
public readonly record struct QueuedPrompt(
    Guid Id,
    string FirstLine,
    string Text,
    bool HasAttachments = false);