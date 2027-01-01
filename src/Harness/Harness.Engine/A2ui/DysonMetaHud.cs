using System.Text.Json;

namespace DysonHarness;

/// <summary>
/// The root Meta Agent session HUD: one persistent A2UI surface (<see cref="SurfaceId"/>) written with the
/// ordinary RenderA2ui tool. It lives on one DisplayInfo turn whose <c>AssistantText</c> is <see cref="TurnText"/>,
/// renders in a drawer above the chat (never as a bubble), never ages out of the surface window and is never trimmed.
/// Pure rules only; the session, chat window and UI call into these.
/// </summary>
public static class DysonMetaHud
{
    /// <summary>Reserved surface id. Underscores: the UAX #31 surfaceId check rejects hyphens.</summary>
    public const string SurfaceId = "meta_hud_surface";

    /// <summary>AssistantText marker of the hosting DisplayInfo turn. Survives deleteSurface and reloads.</summary>
    public const string TurnText = "[hud]";

    /// <summary>Drawer height cap in percent of the viewport (prompt, desktop CSS and both mobile apps).</summary>
    public const int MaxHeightPercent = 30;

    /// <summary>True for the DisplayInfo turn that hosts the HUD.</summary>
    public static bool IsHudTurn(DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        return turn.Kind == DysonAgentTurnKind.DisplayInfo && string.Equals(turn.AssistantText, TurnText, StringComparison.Ordinal);
    }

    /// <summary>The first HUD turn, or null.</summary>
    public static DysonAgentTurn? FindTurn(IReadOnlyList<DysonAgentTurn> turns)
    {
        ArgumentNullException.ThrowIfNull(turns);
        foreach (var turn in turns)
        {
            if (IsHudTurn(turn))
                return turn;
        }

        return null;
    }

    /// <summary>
    /// Each QuestionSlot id of the HUD <paramref name="surface"/> with the question of the DisplayInfo turn carrying it (null =
    /// withdrawn or unknown). Answered questions are returned (drawn as answered). A HUD slot never hides the question's chat
    /// card (<see cref="DysonA2uiFeedProjection.EmbeddedIds"/> skips the HUD) and is independent of chat-surface embedding.
    /// </summary>
    public static IReadOnlyDictionary<Guid, DysonUserQuestion?> EmbeddedQuestions(IReadOnlyList<DysonAgentTurn> turns, DysonA2uiSurface surface)
    {
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(surface);
        var ids = DysonA2uiSurfaces.QuestionSlotIds(surface);
        if (ids.Count == 0)
            return DysonA2uiFeedProjection.NoEmbeddedQuestions;

        var map = new Dictionary<Guid, DysonUserQuestion?>(ids.Count);
        foreach (var id in ids)
            map[id] = null;
        foreach (var turn in turns)
        {
            if (turn.Kind == DysonAgentTurnKind.DisplayInfo && turn.UserQuestion is { } q && map.ContainsKey(q.Id))
                map[q.Id] = q;
        }

        return map;
    }

    /// <summary>The HUD to draw, or null when there is none or it holds neither components nor an error.</summary>
    public static (Guid TurnId, DysonA2uiSurface Surface)? Find(IReadOnlyList<DysonAgentTurn> turns) =>
        FindTurn(turns) is { A2uiSurface: { } surface } turn && (surface.Components.Count > 0 || surface.LastError is not null)
            ? (turn.Id, surface)
            : null;

    /// <summary>
    /// UI auto-open rule. False on the first observation (<paramref name="seen"/> null) and on the same revision;
    /// true when the revision went up or the HUD was re-created on another turn.
    /// </summary>
    public static bool IsNewRevision((Guid TurnId, int Revision)? seen, (Guid TurnId, int Revision)? now) =>
        seen is { } s && now is { } n && (n.TurnId != s.TurnId || n.Revision > s.Revision);

    /// <summary>
    /// Drawer auto-open with the open mode (desktop: per session, <see cref="LoadManualAsync"/>; phones: per device): Auto (<paramref name="manual"/> false) opens on <see cref="IsNewRevision"/>;
    /// Manual never opens by itself (only the pull tab does).
    /// </summary>
    public static bool ShouldAutoOpen(bool manual, (Guid TurnId, int Revision)? seen, (Guid TurnId, int Revision)? now) =>
        !manual && IsNewRevision(seen, now);

    /// <summary>
    /// Desktop open mode of one session (<see cref="DysonSessionEntity.HudManual"/>; false = Auto, the default).
    /// Hops to the thread pool so a Blazor circuit never runs the DB work; never throws.
    /// </summary>
    public static async Task<Result<bool, string>> LoadManualAsync(IDysonSessionRepository sessions, Guid sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        try
        {
            return await Task.Run(() => sessions.GetHudManualAsync(sessionId)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Result<bool, string>.AsError($"Failed to load HUD mode: {ex.Message}");
        }
    }

    /// <summary>Saves the desktop open mode of one session; same thread-pool hop as <see cref="LoadManualAsync"/>.</summary>
    public static async Task<VoidResult<string>> SaveManualAsync(IDysonSessionRepository sessions, Guid sessionId, bool manual)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        try
        {
            return await Task.Run(() => sessions.SetHudManualAsync(sessionId, manual)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new VoidResult<string>($"Failed to save HUD mode: {ex.Message}");
        }
    }

    /// <summary>True when a RenderA2ui call targets the HUD (cheap peek at <c>messages[0].*.surfaceId</c>; false on bad JSON).</summary>
    public static bool IsHudCall(DysonToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!string.Equals(call.ToolName, "RenderA2ui", StringComparison.Ordinal))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("messages", out var messages)
                && IsHudMessages(messages);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsHudMessages(JsonElement messages)
    {
        if (messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() == 0)
            return false;
        var first = messages[0];
        if (first.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var property in first.EnumerateObject())
        {
            if (property.Name != "version"
                && property.Value.ValueKind == JsonValueKind.Object
                && property.Value.TryGetProperty("surfaceId", out var id)
                && id.ValueKind == JsonValueKind.String)
            {
                return string.Equals(id.GetString(), SurfaceId, StringComparison.Ordinal);
            }
        }

        return false;
    }
}
