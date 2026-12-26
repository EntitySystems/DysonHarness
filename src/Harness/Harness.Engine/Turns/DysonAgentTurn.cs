using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

namespace DysonHarness;

public sealed class DysonToolCallStatusChangedEventArgs : EventArgs
{
    public required DysonTrackedToolCall Tracked { get; init; }
    public required DysonToolCallStatus PreviousStatus { get; init; }
    public required DysonToolCallStatus NewStatus { get; init; }
}

public sealed class DysonAgentTurn
{
    private readonly List<DysonTrackedToolCall> _tracked = [];
    private readonly object _trackedGate = new();

    /// <summary>Stable turn identity for persistence / UI binding.</summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Harness / user instruction for this turn (may be trimmed after completion for history hygiene).</summary>
    public string? Instruction { get; set; }

    /// <summary>
    /// Model-only local paths for files that were not uploaded. Not shown in chat.
    /// </summary>
    public string? HiddenInstruction { get; set; }
    public DysonAgentTurnKind Kind { get; init; }

    /// <summary>
    /// Host/runtime prompt-queue policy. False for TaskEndReflect (never a pending action).
    /// Session EnqueuePendingTurn is not gated by this.
    /// </summary>
    public bool AllowEnqueue => DysonAgentTurnKindRules.AllowsEnqueue(Kind);

    /// <summary>
    /// Set on the one fresh compaction continuation a successful summary re-queues.
    /// A summary clear keeps a Continuation carrying it and drops every older resume, so the
    /// continuation the summary just wrote is not cancelled by the same clear.
    /// </summary>
    public bool AfterSummaryResume { get; init; }

    /// <summary>Queued by the StartNewTurn tool. A successful summary drops it (a composer prompt never has it).</summary>
    public bool FromStartNewTurn { get; set; }

    /// <summary>
    /// False once this turn started a SubmitSubagentReport call, and for every
    /// <see cref="DysonAgentTurnKind.RethinkToolUsage"/> turn from creation: no compaction trip, safe-point
    /// pause, 80% notice or summary runs for it. A pending trip stays recorded and compacts before the next
    /// real prompt. In-memory only; <see cref="DysonToolCallScheduler"/> restores it when a report call
    /// fails, except on a rethink turn.
    /// </summary>
    public bool CanTriggerSummarize { get; set; } = true;

    /// <summary>
    /// Report generation stamped by <see cref="DysonAgentSession.EnqueuePendingTurn"/> (null: never queued
    /// there). An automatic turn whose stamp is older than the session's current generation is stale: an
    /// accepted report (or a deliberate reopen after one) happened after it was queued, so it never starts.
    /// </summary>
    internal int? ReportGeneration { get; set; }

    private int _continuationClaimed;

    /// <summary>
    /// Exactly-once claim for the one continuation a rethink turn may queue (<c>ResumeCurrentTask</c>).
    /// True for the first caller only.
    /// </summary>
    internal bool TryClaimContinuation() => Interlocked.Exchange(ref _continuationClaimed, 1) == 0;

    /// <summary>
    /// Workspace-relative plan path for <see cref="DysonAgentTurnKind.PlanResult"/> /
    /// <see cref="DysonAgentTurnKind.BeginBuildPlan"/> turns
    /// (forward slashes, e.g. <c>.dyson/plans/slug-hash.md</c>).
    /// </summary>
    public string? PlanRelativePath { get; set; }

    /// <summary>
    /// Agent-generated Markdown H1 title for this turn (without leading #), when the reply is agent-authored.
    /// </summary>
    public string? AgentTitle { get; set; }

    /// <summary>Assistant body text after title parse (persistence / UI).</summary>
    public string? AssistantText { get; set; }

    /// <summary>
    /// Denormalized join of Thought segments only (UI + persistence / search; not sent back in transcripts).
    /// Prefer <see cref="ReasoningLog"/> for ordered history including InterimText.
    /// </summary>
    public string? ReasoningText { get; set; }

    private readonly List<DysonReasoningSegment> _reasoningLog = [];
    // ponytail: List is not thread-safe; Blazor enumerates while the stream thread Appends/Restores.
    private readonly object _reasoningLogGate = new();

    /// <summary>
    /// Ordered thought + interim-text + user-comment segments for this turn.
    /// Thought/InterimText are UI + DB only (omitted from transcripts).
    /// UserComment is re-emitted as user-role history via
    /// <see cref="DysonInjectedUserComments"/>.
    /// Returns a snapshot so UI enumeration cannot race Append/Restore mutations.
    /// </summary>
    public IReadOnlyList<DysonReasoningSegment> ReasoningLog
    {
        get
        {
            lock (_reasoningLogGate)
                return _reasoningLog.ToArray();
        }
    }

    private readonly List<DysonContextFileEntry> _contextFiles = [];
    private readonly List<DysonBinaryAttachment> _userImages = [];
    private readonly List<DysonConversationAction> _conversationActions = [];

    /// <summary>
    /// Context files attached this turn (slash / <c>LoadSkill</c> skills, or StartSubagent
    /// <c>contextFiles</c> workspace files). Injected into provider transcripts + UI chip/modal.
    /// </summary>
    public IReadOnlyList<DysonContextFileEntry> ContextFiles => _contextFiles;

    /// <summary>
    /// User-attached images for this turn (composer). Persist across history and re-emit in
    /// provider multimodal transcripts (unlike one-shot tool <see cref="DysonToolCallResult.BinaryAttachment"/>).
    /// </summary>
    public IReadOnlyList<DysonBinaryAttachment> UserImages => _userImages;

    /// <summary>
    /// Meta-chat buttons for a DisplayInfo post (name + func key). Empty for every other turn.
    /// The delegate map is not on the turn.
    /// </summary>
    public IReadOnlyList<DysonConversationAction> ConversationActions => _conversationActions;

    /// <summary>
    /// Visualization opened by a DisplayInfo bubble. Null on every other turn.
    /// The visualization body stays on the render turn's tool result.
    /// </summary>
    public Guid? VisualizationId { get; set; }

    /// <summary>
    /// Question card on a DisplayInfo bubble. Null on every other turn.
    /// Answer is stored on the same object; a non-null answer locks the card.
    /// </summary>
    public DysonUserQuestion? UserQuestion { get; set; }

    /// <summary>
    /// RequestSecureData card on a DisplayInfo bubble (keys, descriptions, outcome). Never a value.
    /// Null on every other turn.
    /// </summary>
    public DysonSecureDataRequest? SecureDataRequest { get; set; }

    /// <summary>
    /// Validated A2UI surface on a DisplayInfo bubble (RenderA2ui). Null on every other turn.
    /// Mutated in place by <see cref="DysonAgentSession.TryApplyA2ui"/>.
    /// </summary>
    public DysonA2uiSurface? A2uiSurface { get; set; }

    /// <summary>UTC when this turn began (live create or restored from persistence).</summary>
    public DateTime StartedUtc { get; set; }

    /// <summary>UTC when this turn finished (null while streaming / in progress).</summary>
    public DateTime? CompletedUtc { get; set; }

    private readonly StringBuilder _streamingPreview = new();
    private readonly StringBuilder _reasoningPreview = new();
    // ponytail: StringBuilder is not thread-safe; Blazor renders while the stream thread Appends.
    private readonly object _previewGate = new();

    /// <summary>Live streaming preview (transient; not persisted).</summary>
    public string? StreamingPreview
    {
        get
        {
            lock (_previewGate)
                return _streamingPreview.Length == 0 ? null : _streamingPreview.ToString();
        }
    }

    /// <summary>True while assistant text is streaming into <see cref="StreamingPreview"/>.</summary>
    public bool IsStreaming { get; private set; }

    /// <summary>Live reasoning preview (transient; not persisted).</summary>
    public string? ReasoningStreamingPreview
    {
        get
        {
            lock (_previewGate)
                return _reasoningPreview.Length == 0 ? null : _reasoningPreview.ToString();
        }
    }

    /// <summary>True while reasoning text is streaming into <see cref="ReasoningStreamingPreview"/>.</summary>
    public bool IsReasoningStreaming { get; private set; }

    /// <summary>Raised when streaming preview or finalized assistant/reasoning text changes.</summary>
    public event EventHandler? AssistantTextChanged;

    // ponytail: two nested 75ms coalesce windows (this engine-level one + DysonUiHost's circuit-level
    // one) is a deliberate ceiling, not an oversight — see rules_engine_ui.md. Upgrade path: drop the
    // host-level window once every host relies on this engine-level one.
    // DysonAgentTurn is not IDisposable and has no explicit end-of-life hook, so we do not give the
    // coalescer one either. A coalesced delta can leave at most one pending 75ms trailing timer; every
    // terminal call below cancels it via Flush(). If a turn is ever abandoned without reaching a
    // terminal call, that lone timer self-fires within 75ms and is done — never "forever".
    private readonly DysonNotifyCoalescer _assistantTextCoalescer;

    public DysonAgentTurn()
    {
        _assistantTextCoalescer = new DysonNotifyCoalescer(_ => AssistantTextChanged?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>Source tool calls for this turn (stage + name + args).</summary>
    public List<DysonToolCall> ToolCalls { get; } = [];

    /// <summary>
    /// Tool-call counts per model round, in send order. Empty on legacy turns.
    /// Persisted inside tool-state JSON (not its own column).
    /// </summary>
    public List<int> ToolRoundCallCounts { get; } = [];

    /// <summary>
    /// Raw Responses reasoning items per tool round, index-aligned with <see cref="ToolRoundCallCounts"/>
    /// (null = none; shorter on legacy turns). Persisted inside tool-state JSON.
    /// </summary>
    public List<IReadOnlyList<JsonObject>?> ToolRoundReasoningItems { get; } = [];

    /// <summary>Reasoning items of the final no-tool round; replayed right before the assistant message.</summary>
    public IReadOnlyList<JsonObject>? FinalReasoningItems { get; set; }

    /// <summary>
    /// <see cref="OpenAiCompatibleAgentProvider.ReasoningSourceTag"/> that produced the stored reasoning items.
    /// Replay drops them when the session's current tag differs; null (older rows) matches only a null tag.
    /// </summary>
    public string? ReasoningItemsSource { get; set; }

    /// <summary>
    /// Stores one round's reasoning items: a tool round (call right after the matching
    /// <see cref="ToolRoundCallCounts"/> add) or the final no-tool round. Non-empty items retag
    /// <see cref="ReasoningItemsSource"/>.
    /// </summary>
    public void RecordReasoningItems(IReadOnlyList<JsonObject> items, string? sourceTag, bool finalRound)
    {
        ArgumentNullException.ThrowIfNull(items);
        var stored = items.Count > 0 ? items : null;
        if (finalRound)
            FinalReasoningItems = stored;
        else
            ToolRoundReasoningItems.Add(stored);
        if (stored is not null)
            ReasoningItemsSource = sourceTag;
    }

    /// <summary>
    /// Tools called this turn with live status (Queued → Working → Completed|Failed).
    /// UI hooks <see cref="ToolCallStatusChanged"/>.
    /// </summary>
    public IReadOnlyList<DysonTrackedToolCall> TrackedToolCalls => _tracked;

    /// <summary>Raised on every status transition (thread-safe invoke; UI may marshal).</summary>
    public event EventHandler<DysonToolCallStatusChangedEventArgs>? ToolCallStatusChanged;

    /// <summary>Append-only as each call completes (includes ToolName + CallId).</summary>
    public ConcurrentQueue<DysonToolCallResult> ResponseLog { get; } = new();

    private const int MaxUserCommentLength = 16 * 1024;
    private readonly ConcurrentQueue<string> _pendingUserComments = new();
    private bool _commentIntakeClosed;

    /// <summary>Error returned by <see cref="EnqueueUserComment"/> once intake is closed.</summary>
    public const string CommentIntakeClosedError = "Turn is no longer accepting comments.";

    /// <summary>
    /// When true, tool history for this turn has been compacted and must not be rewritten
    /// (stable bytes for prompt-cache friendliness).
    /// </summary>
    public bool ToolHistoryOptimized { get; set; }

    /// <summary>
    /// Compacted tool-call block used when serializing context after optimization.
    /// </summary>
    public string? CompactToolHistory { get; set; }

    /// <summary>
    /// When true, provider transcripts omit this turn (UI still shows it; restore clears the flag).
    /// </summary>
    public bool IsExcludedFromContext { get; set; }

    /// <summary>
    /// When set, provider transcripts emit this compact stub instead of full instruction/tools/assistant
    /// (UI still shows the original turn). Clear to restore full emission.
    /// </summary>
    public string? ContextSummary { get; set; }

    /// <summary>
    /// When set, this turn was finalized by interruption/recovery rather than a normal completion.
    /// Presentation-only; omitted from provider transcripts.
    /// </summary>
    public string? InterruptionReason { get; set; }

    public string FormatResponseLog()
    {
        var sb = new StringBuilder();
        foreach (var entry in ResponseLog)
        {
            sb.Append(entry.ToolName);
            sb.Append(" [");
            sb.Append(entry.CallId);
            sb.Append("]: ");
            sb.AppendLine(entry.Content);
        }

        return sb.ToString();
    }

    /// <summary>
    /// If <paramref name="assistantText"/> starts with a Markdown H1 ("# …"), returns the title
    /// (without leading #) and the remainder as body. System instruction turns do not require this;
    /// agent replies should.
    /// </summary>
    public static Result<(string? Title, string Body), string> TryParseAgentTitle(string assistantText)
    {
        ArgumentNullException.ThrowIfNull(assistantText);

        var newlineIndex = assistantText.AsSpan().IndexOfAny("\r\n");
        ReadOnlySpan<char> firstLine;
        string body;
        if (newlineIndex < 0)
        {
            firstLine = assistantText.AsSpan();
            body = "";
        }
        else
        {
            firstLine = assistantText.AsSpan(0, newlineIndex);
            var bodyStart = newlineIndex;
            if (assistantText[bodyStart] == '\r'
                && bodyStart + 1 < assistantText.Length
                && assistantText[bodyStart + 1] == '\n')
            {
                bodyStart += 2;
            }
            else
            {
                bodyStart += 1;
            }

            body = assistantText[bodyStart..];
        }

        // CommonMark ATX H1: single '#', then whitespace, then title text.
        if (firstLine.Length < 2
            || firstLine[0] != '#'
            || firstLine[1] == '#'
            || !char.IsWhiteSpace(firstLine[1]))
        {
            return Result<(string? Title, string Body), string>.AsError(
                "Agent reply must start with a Markdown H1 title.");
        }

        var title = firstLine[1..].Trim().ToString();
        return Result<(string? Title, string Body), string>.AsValue((title, body));
    }

    /// <summary>Build TrackedToolCalls from ToolCalls (Queued). Call before RunStagedAsync.</summary>
    public void PrepareTrackedCalls()
    {
        List<DysonTrackedToolCall> added = [];
        lock (_trackedGate)
        {
            _tracked.Clear();
            foreach (var call in ToolCalls)
            {
                var tracked = new DysonTrackedToolCall { Call = call };
                tracked.Attach(this);
                _tracked.Add(tracked);
                added.Add(tracked);
            }
        }

        foreach (var tracked in added)
            NotifyStatusChanged(tracked, DysonToolCallStatus.Queued);
    }

    /// <summary>Thread-safe copy of <see cref="TrackedToolCalls"/> for readers off the scheduler thread (remote projection).</summary>
    public DysonTrackedToolCall[] SnapshotTrackedToolCalls()
    {
        lock (_trackedGate)
            return [.. _tracked];
    }

    /// <summary>
    /// Tracks any <see cref="ToolCalls"/> not yet in <see cref="TrackedToolCalls"/> (Queued).
    /// Used for multi-round tool loops within one turn; does not clear existing rows.
    /// </summary>
    public void PrepareAdditionalTrackedCalls()
    {
        List<DysonTrackedToolCall> added = [];
        lock (_trackedGate)
        {
            var existing = _tracked
                .Select(t => t.Call.CallId)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var call in ToolCalls)
            {
                if (string.IsNullOrEmpty(call.CallId) || existing.Contains(call.CallId))
                    continue;

                var tracked = new DysonTrackedToolCall { Call = call };
                tracked.Attach(this);
                _tracked.Add(tracked);
                added.Add(tracked);
                existing.Add(call.CallId);
            }
        }

        foreach (var tracked in added)
            NotifyStatusChanged(tracked, DysonToolCallStatus.Queued);
    }

    /// <summary>Restores tracked rows from a persisted tool-state snapshot (no status events).</summary>
    public void RestoreTrackedCalls(IEnumerable<DysonPersistedTrackedToolCall> trackedRows)
    {
        ArgumentNullException.ThrowIfNull(trackedRows);

        var byId = ToolCalls.ToDictionary(c => c.CallId, StringComparer.Ordinal);
        lock (_trackedGate)
        {
            _tracked.Clear();
            foreach (var row in trackedRows)
            {
                if (!byId.TryGetValue(row.CallId, out var call))
                    continue;

                var tracked = new DysonTrackedToolCall { Call = call };
                tracked.Attach(this);
                tracked.RestoreState(row.Status, row.Result, row.StartedUtc);
                _tracked.Add(tracked);
            }
        }
    }

    /// <summary>Replaces <see cref="ResponseLog"/> from a persisted snapshot.</summary>
    public void RestoreResponseLog(IEnumerable<DysonToolCallResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        while (ResponseLog.TryDequeue(out _))
        {
        }

        foreach (var result in results)
            ResponseLog.Enqueue(result);
    }

    /// <summary>Replaces <see cref="ReasoningLog"/> from a persisted / synthesized snapshot.</summary>
    public void RestoreReasoningLog(IEnumerable<DysonReasoningSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);

        lock (_reasoningLogGate)
        {
            _reasoningLog.Clear();
            _reasoningLog.AddRange(segments);
            ReasoningText = DysonReasoningLogSerializer.JoinThoughtTexts(_reasoningLog);
        }
    }

    /// <summary>Appends a context file used on this turn (slash / <c>LoadSkill</c> or StartSubagent files).</summary>
    public void AddContextFile(DysonContextFileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _contextFiles.Add(entry);
    }

    /// <summary>Replaces <see cref="ContextFiles"/> from a persisted snapshot.</summary>
    public void RestoreContextFiles(IEnumerable<DysonContextFileEntry> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        _contextFiles.Clear();
        _contextFiles.AddRange(files);
    }

    /// <summary>Replaces <see cref="ConversationActions"/> from a persisted snapshot.</summary>
    public void RestoreConversationActions(IEnumerable<DysonConversationAction> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);

        _conversationActions.Clear();
        foreach (var action in actions)
        {
            if (action is null)
                continue;
            _conversationActions.Add(action);
        }
    }

    /// <summary>Appends a user-attached image for this turn (composer).</summary>
    public void AddUserImage(DysonBinaryAttachment image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!image.IsImage)
            throw new ArgumentException("User image attachment must have an image/* MimeType.", nameof(image));

        _userImages.Add(image);
    }

    /// <summary>Replaces <see cref="UserImages"/> from a persisted snapshot.</summary>
    public void RestoreUserImages(IEnumerable<DysonBinaryAttachment> images)
    {
        ArgumentNullException.ThrowIfNull(images);

        _userImages.Clear();
        foreach (var image in images)
        {
            if (image.IsImage)
                _userImages.Add(image);
        }
    }

    /// <summary>
    /// Maps a loaded skill/file onto a <see cref="DysonContextFileEntry"/> and appends it.
    /// File entries use <see cref="DysonLoadedSkill.ResolvedPath"/> as <see cref="DysonContextFileEntry.DisplayName"/>.
    /// </summary>
    public DysonContextFileEntry AttachContextFile(DysonLoadedSkill loaded, DysonContextFileKind kind)
    {
        ArgumentNullException.ThrowIfNull(loaded);

        var entry = new DysonContextFileEntry
        {
            Id = loaded.Id,
            DisplayName = kind == DysonContextFileKind.File ? loaded.ResolvedPath : loaded.DisplayName,
            MarkdownContent = loaded.Markdown,
            ResolvedPath = loaded.ResolvedPath,
            LoadIndexOnly = loaded.LoadIndexOnly,
            PluginId = loaded.PluginId,
            PluginPackageRelativePath = loaded.PluginPackageRelativePath,
            UsedUtc = DateTime.UtcNow,
            Kind = kind,
        };
        AddContextFile(entry);
        return entry;
    }

    /// <summary>
    /// Appends Thought (and optional InterimText) for a tool-loop round, refreshes denormalized
    /// <see cref="ReasoningText"/>, and raises <see cref="AssistantTextChanged"/>.
    /// Does not invent empty segments.
    /// </summary>
    public void AppendReasoningRound(
        int roundIndex,
        string? thoughtText,
        string? interimText,
        bool includeInterimText)
    {
        var added = false;

        lock (_reasoningLogGate)
        {
            if (!string.IsNullOrWhiteSpace(thoughtText))
            {
                _reasoningLog.Add(new DysonReasoningSegment(
                    DysonReasoningSegmentKind.Thought,
                    thoughtText.Trim(),
                    roundIndex));
                added = true;
            }

            if (includeInterimText && !string.IsNullOrWhiteSpace(interimText))
            {
                _reasoningLog.Add(new DysonReasoningSegment(
                    DysonReasoningSegmentKind.InterimText,
                    interimText.Trim(),
                    roundIndex));
                added = true;
            }

            if (added)
                ReasoningText = DysonReasoningLogSerializer.JoinThoughtTexts(_reasoningLog);
        }

        // Settles one tool-loop round (not a per-SSE-delta stream) — flush so the round's text lands immediately.
        if (added)
            FlushAssistantTextChanged();
    }

    /// <summary>
    /// Validates, queues, and records a mid-turn user comment. Does not mutate
    /// <see cref="Instruction"/> or <see cref="ReasoningText"/>.
    /// </summary>
    public VoidResult<string> EnqueueUserComment(string comment, string? marker = null)
    {
        if (string.IsNullOrWhiteSpace(comment))
            return VoidResult<string>.AsError("Comment cannot be empty.");

        var trimmed = comment.Trim();
        if (trimmed.Length > MaxUserCommentLength)
            return VoidResult<string>.AsError($"Comment exceeds the {MaxUserCommentLength} character limit.");

        var storedMarker = string.IsNullOrWhiteSpace(marker) ? null : marker.Trim();

        // Queue + segment under one gate so a concurrent drain always finds the segment to stamp.
        lock (_reasoningLogGate)
        {
            // Closed: caller (PromptOrInjectAsync) falls back to a queued new prompt turn.
            if (_commentIntakeClosed)
                return VoidResult<string>.AsError(CommentIntakeClosedError);

            _pendingUserComments.Enqueue(trimmed);
            var roundIndex = _reasoningLog.Count > 0 ? _reasoningLog[^1].RoundIndex : 0;
            _reasoningLog.Add(new DysonReasoningSegment(
                DysonReasoningSegmentKind.UserComment,
                trimmed,
                roundIndex,
                Marker: storedMarker));
        }

        FlushAssistantTextChanged();
        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Records a delivered <see cref="DysonReasoningSegmentKind.HarnessNotice"/> anchored at the current
    /// <see cref="ToolCalls"/> count (callers append at a round start). Never queues and never keeps intake open.
    /// </summary>
    public void AppendHarnessNotice(string marker, string text)
    {
        lock (_reasoningLogGate)
        {
            var roundIndex = _reasoningLog.Count > 0 ? _reasoningLog[^1].RoundIndex : 0;
            _reasoningLog.Add(new DysonReasoningSegment(
                DysonReasoningSegmentKind.HarnessNotice,
                text,
                roundIndex,
                DeliveredAfterToolCalls: ToolCalls.Count,
                Marker: marker));
        }

        FlushAssistantTextChanged();
    }

    /// <summary>
    /// Drains the in-memory comment queue and stamps each drained UserComment segment with
    /// <see cref="DysonReasoningSegment.DeliveredAfterToolCalls"/> = current
    /// <see cref="ToolCalls"/> count (the tool loop drains at a round start, so this is a round
    /// boundary). ReasoningLog segments remain; transcripts replay them at that anchor.
    /// </summary>
    public string[] TryDequeueUserComments()
    {
        lock (_reasoningLogGate)
        {
            if (_pendingUserComments.IsEmpty)
                return [];

            var drained = new List<string>();
            while (_pendingUserComments.TryDequeue(out var comment))
                drained.Add(comment);

            // FIFO queue and log append order match (both under this gate): stamp the oldest
            // undelivered UserComment segments, one per drained comment.
            var anchor = ToolCalls.Count;
            var toStamp = drained.Count;
            for (var i = 0; i < _reasoningLog.Count && toStamp > 0; i++)
            {
                var segment = _reasoningLog[i];
                if (segment.Kind != DysonReasoningSegmentKind.UserComment
                    || segment.DeliveredAfterToolCalls is not null)
                    continue;

                _reasoningLog[i] = segment with { DeliveredAfterToolCalls = anchor };
                toStamp--;
            }

            return [.. drained];
        }
    }

    /// <summary>True when at least one injected comment is still waiting to drain into the tool loop.</summary>
    public bool HasPendingUserComments => !_pendingUserComments.IsEmpty;

    /// <summary>
    /// Closes comment intake before the turn finalizes, atomically with the pending check:
    /// false (intake stays open) when a comment is still pending, so the loop runs another round
    /// to deliver it. After a true return every <see cref="EnqueueUserComment"/> fails with
    /// <see cref="CommentIntakeClosedError"/>.
    /// </summary>
    public bool TryCloseCommentIntake()
    {
        lock (_reasoningLogGate)
        {
            if (!_pendingUserComments.IsEmpty)
                return false;

            _commentIntakeClosed = true;
            return true;
        }
    }

    /// <summary>
    /// Unconditional close when the prompt ends any other way (end-turn tool, error, cancel).
    /// Accepted-but-undelivered comments stay in <see cref="ReasoningLog"/> with a null anchor
    /// and replay after the turn's tools in later requests.
    /// </summary>
    public void CloseCommentIntake()
    {
        lock (_reasoningLogGate)
            _commentIntakeClosed = true;
    }

    /// <summary>
    /// After the model has seen them: keep slim RemoteUrl image attachments (JPEG bytes dropped),
    /// otherwise drop the attachment (ack <see cref="DysonToolCallResult.Content"/> kept).
    /// </summary>
    public void ClearBinaryAttachments()
    {
        var stripped = false;
        var results = ResponseLog.ToArray();
        foreach (var result in results)
        {
            if (result.BinaryAttachment is not null)
            {
                stripped = true;
                break;
            }
        }

        if (!stripped)
        {
            foreach (var tracked in _tracked)
            {
                if (tracked.Result?.BinaryAttachment is not null)
                {
                    stripped = true;
                    break;
                }
            }
        }

        if (!stripped)
            return;

        while (ResponseLog.TryDequeue(out _))
        {
        }

        foreach (var result in results)
            ResponseLog.Enqueue(result.ForPersistence());

        foreach (var tracked in _tracked)
        {
            if (tracked.Result?.BinaryAttachment is null)
                continue;
            tracked.ReplaceResult(tracked.Result.ForPersistence());
        }
    }

    /// <summary>
    /// Marks Queued/Working tools (and any <see cref="ToolCalls"/> without a ResponseLog row)
    /// as Failed with <paramref name="reason"/>, enqueueing synthetic results so transcripts stay paired.
    /// </summary>
    public void FinalizeIncompleteTools(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var loggedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in ResponseLog)
        {
            if (!string.IsNullOrEmpty(entry.CallId))
                loggedIds.Add(entry.CallId);
        }

        foreach (var tracked in _tracked)
        {
            if (tracked.Status is DysonToolCallStatus.Completed or DysonToolCallStatus.Failed)
                continue;

            var result = new DysonToolCallResult
            {
                CallId = tracked.Call.CallId,
                ToolName = tracked.Call.ToolName,
                Stage = tracked.Call.Stage,
                IsError = true,
                Content = reason,
            };
            tracked.SetFailed(result);
            if (loggedIds.Add(tracked.Call.CallId))
                ResponseLog.Enqueue(result);
        }

        var trackedIds = _tracked
            .Select(t => t.Call.CallId)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var call in ToolCalls)
        {
            if (string.IsNullOrEmpty(call.CallId) || loggedIds.Contains(call.CallId))
                continue;

            if (!trackedIds.Contains(call.CallId))
            {
                var tracked = new DysonTrackedToolCall { Call = call };
                tracked.Attach(this);
                lock (_trackedGate)
                    _tracked.Add(tracked);
                trackedIds.Add(call.CallId);
                NotifyStatusChanged(tracked, DysonToolCallStatus.Queued);

                var result = new DysonToolCallResult
                {
                    CallId = call.CallId,
                    ToolName = call.ToolName,
                    Stage = call.Stage,
                    IsError = true,
                    Content = reason,
                };
                tracked.SetFailed(result);
                ResponseLog.Enqueue(result);
                loggedIds.Add(call.CallId);
                continue;
            }

            // Tracked terminal but missing ResponseLog (restore skew) — pad log only.
            ResponseLog.Enqueue(new DysonToolCallResult
            {
                CallId = call.CallId,
                ToolName = call.ToolName,
                Stage = call.Stage,
                IsError = true,
                Content = reason,
            });
            loggedIds.Add(call.CallId);
        }
    }

    internal void NotifyStatusChanged(DysonTrackedToolCall tracked, DysonToolCallStatus previousStatus)
    {
        ArgumentNullException.ThrowIfNull(tracked);

        var handler = ToolCallStatusChanged;
        handler?.Invoke(
            this,
            new DysonToolCallStatusChangedEventArgs
            {
                Tracked = tracked,
                PreviousStatus = previousStatus,
                NewStatus = tracked.Status,
            });
    }

    /// <summary>Append a streaming text delta and mark the turn as streaming.</summary>
    public void AppendStreamingDelta(string delta)
    {
        ArgumentNullException.ThrowIfNull(delta);
        if (delta.Length == 0)
            return;

        lock (_previewGate)
        {
            _streamingPreview.Append(delta);
            IsStreaming = true;
        }

        NotifyAssistantTextChanged();
    }

    /// <summary>Clear transient streaming preview (e.g. before tool execution or on error).</summary>
    public void ClearStreamingPreview()
    {
        lock (_previewGate)
        {
            if (_streamingPreview.Length == 0 && !IsStreaming)
                return;

            _streamingPreview.Clear();
            IsStreaming = false;
        }

        FlushAssistantTextChanged();
    }

    /// <summary>
    /// End streaming after <see cref="AssistantText"/> has been set.
    /// Clears preview and raises one change so UI can hand off to Markdig.
    /// Image attachments with a RemoteUrl stay slim (bytes dropped); others are cleared
    /// (legacy one-shot vision) once the turn has assistant output.
    /// </summary>
    public void FinishStreaming()
    {
        if (!string.IsNullOrEmpty(AssistantText))
            ClearBinaryAttachments();

        lock (_previewGate)
        {
            if (_streamingPreview.Length == 0 && !IsStreaming)
                return;

            _streamingPreview.Clear();
            IsStreaming = false;
        }

        FlushAssistantTextChanged();
    }

    /// <summary>Append a reasoning / thinking delta and mark reasoning as streaming.</summary>
    public void AppendReasoningDelta(string delta)
    {
        ArgumentNullException.ThrowIfNull(delta);
        if (delta.Length == 0)
            return;

        lock (_previewGate)
        {
            _reasoningPreview.Append(delta);
            IsReasoningStreaming = true;
        }

        NotifyAssistantTextChanged();
    }

    /// <summary>Clear transient reasoning preview (same paths as <see cref="ClearStreamingPreview"/>).</summary>
    public void ClearReasoningPreview()
    {
        lock (_previewGate)
        {
            if (_reasoningPreview.Length == 0 && !IsReasoningStreaming)
                return;

            _reasoningPreview.Clear();
            IsReasoningStreaming = false;
        }

        FlushAssistantTextChanged();
    }

    /// <summary>
    /// End reasoning streaming after <see cref="ReasoningText"/> has been set.
    /// Clears preview and raises one change so UI can hand off to Markdig / collapse.
    /// </summary>
    public void FinishReasoningStreaming()
    {
        lock (_previewGate)
        {
            if (_reasoningPreview.Length == 0 && !IsReasoningStreaming)
                return;

            _reasoningPreview.Clear();
            IsReasoningStreaming = false;
        }

        FlushAssistantTextChanged();
    }

    /// <summary>Streaming-delta path: coalesced (≤~13/s) so a provider token firehose cannot flood the host.</summary>
    private void NotifyAssistantTextChanged() => _assistantTextCoalescer.Notify();

    /// <summary>Terminal/settle path: bypasses the coalesce window so the final text lands immediately.</summary>
    private void FlushAssistantTextChanged() => _assistantTextCoalescer.Flush();
}
