using System.Text.Json;
using System.Text.Json.Nodes;

namespace DysonHarness;

/// <summary>
/// One <c>@media</c> entry of a pushed A2UI surface (C37): the token for <c>GET /api/remote/media/{token}</c>, reached from the
/// UI only through the loopback proxy <c>/__dyson/remote-media/{peerId}/{token}</c>.
/// </summary>
public sealed record DysonRemoteMediaRef(
    string Token,
    string? ContentType,
    long? Size,
    string? Kind,
    string? Etag,
    int? Width,
    int? Height);

/// <summary>
/// The wire-only media decoration of one surface, taken off the components before the desktop validator sees them.
/// Keys are the component id (a gallery's items add the path string: <see cref="Key"/>).
/// </summary>
public sealed record DysonRemoteSurfaceMedia(
    IReadOnlyDictionary<string, DysonRemoteMediaRef> Media,
    IReadOnlyDictionary<string, string> Errors)
{
    public static readonly DysonRemoteSurfaceMedia Empty = new(
        new Dictionary<string, DysonRemoteMediaRef>(), new Dictionary<string, string>());

    /// <summary>Single-file components use the id; <c>ImageGallery</c> items use <c>{id}|{path}</c>.</summary>
    public static string Key(string componentId, string? path = null) => path is null ? componentId : componentId + "|" + path;
}

/// <summary>
/// A Meta root's HUD (C45) back in the desktop model: the hosting turn, its surface, the QuestionSlot targets and the C37 media
/// decoration (both wire-only, taken off the surface like <see cref="DysonRemoteTurnMapper.MapTurn"/> does for chat surfaces).
/// </summary>
public sealed record DysonRemoteMetaHud(Guid TurnId, DysonA2uiSurface Surface)
{
    public IReadOnlyDictionary<Guid, DysonUserQuestion?> EmbeddedQuestions { get; init; } = MetaChatItems.NoEmbeddedQuestions;

    public DysonRemoteSurfaceMedia Media { get; init; } = DysonRemoteSurfaceMedia.Empty;
}

/// <summary>The bubbles of one remote turn and its surface media.</summary>
public sealed record DysonRemoteMappedTurn(IReadOnlyList<MetaChatItem> Items, DysonRemoteSurfaceMedia Media);

/// <summary>One line of an agent log (plan section 4): interim text or a tool call, in execution order.</summary>
public sealed record DysonRemoteLogRow(
    int Round,
    bool IsText,
    string Text,
    string? CallId = null,
    string? Name = null,
    string? Status = null,
    bool IsError = false);

/// <summary>
/// Pure projection of wire <see cref="TurnDto"/>s into the desktop Meta chat model, so the remote feed renders with the same
/// components as local. Keys and text match <see cref="MetaChatItems.Build"/> for the same turns.
/// </summary>
public static class DysonRemoteTurnMapper
{
    public static IReadOnlyList<MetaChatItem> Map(IEnumerable<TurnDto> turns) =>
        Mapped(turns).SelectMany(m => m.Items).ToList();

    /// <summary>Items plus the media of each turn (keyed by turn id; turns without media are absent).</summary>
    public static (IReadOnlyList<MetaChatItem> Items, IReadOnlyDictionary<Guid, DysonRemoteSurfaceMedia> Media) MapWithMedia(
        IEnumerable<TurnDto> turns)
    {
        var items = new List<MetaChatItem>();
        var media = new Dictionary<Guid, DysonRemoteSurfaceMedia>();
        foreach (var turn in turns)
        {
            var mapped = MapTurn(turn);
            items.AddRange(mapped.Items);
            if (mapped.Media.Media.Count > 0 || mapped.Media.Errors.Count > 0)
                media[turn.Id] = mapped.Media;
        }

        return (items, media);
    }

    public static DysonRemoteMappedTurn MapTurn(TurnDto turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        var items = new List<MetaChatItem>();

        var thumbs = turn.Images?
            .Where(i => !string.IsNullOrWhiteSpace(i.Url))
            .Select(i => new MetaChatThumb(i.Url!, i.FileName))
            .ToList() ?? [];
        if (!string.IsNullOrWhiteSpace(turn.Instruction) || thumbs.Count > 0)
        {
            items.Add(new MetaChatItem($"u:{turn.Id:D}", MetaChatRole.User, turn.Instruction ?? "", Pending: false, QueuedId: null)
            {
                Thumbs = thumbs,
            });
        }

        var commentIndex = 0;
        foreach (var comment in turn.Comments ?? [])
        {
            items.Add(new MetaChatItem($"c:{turn.Id:D}:{commentIndex}", MetaChatRole.User, comment, Pending: false, QueuedId: null));
            commentIndex++;
        }

        var media = DysonRemoteSurfaceMedia.Empty;
        if (!string.IsNullOrWhiteSpace(turn.AssistantText))
        {
            DysonA2uiSurface? surface = null;
            IReadOnlyDictionary<Guid, DysonUserQuestion?> embedded = MetaChatItems.NoEmbeddedQuestions;
            // C34c: a derived question card is the phone's drawing of `question`; the desktop derives its own card from it.
            if (turn.A2ui is { } wire
                && wire["surfaceId"]?.GetValue<string>()?.StartsWith(DysonA2uiProtocol.QuestionSurfacePrefix, StringComparison.Ordinal) != true)
                (surface, embedded, media) = ReadSurface(wire);

            var rendered = surface is { Components.Count: > 0 };
            items.Add(new MetaChatItem($"a:{turn.Id:D}", MetaChatRole.Agent, turn.AssistantText, Pending: false, QueuedId: null)
            {
                // The surface wins over buttons, as on the desktop (the wire already omits actions then).
                Actions = rendered ? [] : (turn.Actions ?? [])
                    .Select(a => new DysonConversationAction(a.Label, a.Func))
                    .ToList(),
                TurnId = turn.Id,
                // QuestionEmbedded: the card is drawn inside a QuestionSlot; the wire already drops the standalone question.
                UserQuestion = turn.Question is { } q && turn.QuestionEmbedded != true ? ToQuestion(q) : null,
                A2uiSurface = surface,
                EmbeddedQuestions = rendered ? embedded : MetaChatItems.NoEmbeddedQuestions,
            });
        }

        return new DysonRemoteMappedTurn(items, media);
    }

    /// <summary>C45 wire HUD back into the desktop model. Null for no HUD or a surface the desktop validator rejects.</summary>
    public static DysonRemoteMetaHud? MapHud(MetaHudDto? dto)
    {
        if (dto is null)
            return null;
        var (surface, embedded, media) = ReadSurface(dto.Surface);
        return surface is null ? null : new DysonRemoteMetaHud(dto.TurnId, surface) { EmbeddedQuestions = embedded, Media = media };
    }

    /// <summary>Tool calls and interim texts of a classic turn as one list: by round, text before that round's calls, calls by stage.</summary>
    public static IReadOnlyList<DysonRemoteLogRow> LogRows(TurnDto turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        var rows = new List<(int Round, int Order, int Stage, DysonRemoteLogRow Row)>();
        foreach (var text in turn.InterimTexts ?? [])
            rows.Add((text.Round, 0, 0, new DysonRemoteLogRow(text.Round, true, text.Text)));
        foreach (var call in turn.ToolCalls ?? [])
        {
            rows.Add((call.Round, 1, call.Stage, new DysonRemoteLogRow(
                call.Round, false, call.Summary ?? call.Name, call.CallId, call.Name, call.Status, call.IsError == true)));
        }

        return rows.OrderBy(r => r.Round).ThenBy(r => r.Order).ThenBy(r => r.Stage).Select(r => r.Row).ToList();
    }

    /// <summary>C36 card back into the desktop card the PipelineRun component draws (reverse of the facade's projection).</summary>
    public static DysonA2uiPipelineRunCard ToPipelineCard(PipelineCardDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        return new DysonA2uiPipelineRunCard(
            dto.Message,
            dto.Groups.Select(g => new DysonA2uiPipelineGroup(
                g.Run is { } r
                    ? new DysonA2uiPipelineRunLine(r.RunId, r.Header, r.Title, r.Meta, r.StateLabel, r.StateClass, r.IsRunning, r.IsActive, r.OpenFunc)
                    : null,
                g.Jobs.Select(j => new DysonA2uiPipelineJobLine(
                    j.Id, j.Name, j.StateLabel, j.StateClass, j.IsRunning, j.IsActive, j.Duration, j.OpenFunc, j.Message)).ToList(),
                g.HiddenJobs)).ToList());
    }

    /// <summary>localStorage <c>dyson-workdir-remote</c> value: <c>{peerId}:{workDirectoryId}</c>.</summary>
    public static string FormatRestoreKey(Guid peerId, Guid workDirectoryId) => $"{peerId:D}:{workDirectoryId:D}";

    /// <summary>Parses <see cref="FormatRestoreKey"/>; null for blank or malformed values.</summary>
    public static (Guid PeerId, Guid WorkDirectoryId)? ParseRestoreKey(string? value)
    {
        var parts = value?.Split(':');
        return parts is { Length: 2 } && Guid.TryParse(parts[0], out var peer) && Guid.TryParse(parts[1], out var wd)
            && peer != Guid.Empty && wd != Guid.Empty
            ? (peer, wd)
            : null;
    }

    /// <summary>
    /// The prompt for one composer send. Images (C23) and uploads (C33) are never mixed in one request: with any upload the
    /// caller uploads the images too and <paramref name="images"/> is ignored. Null for an empty send.
    /// </summary>
    public static DysonMetaPromptRequest? BuildPrompt(
        string? text, IReadOnlyList<PromptImageDto> images, IReadOnlyList<Guid> uploadIds, string? clientMessageId = null)
    {
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0 && images.Count == 0 && uploadIds.Count == 0)
            return null;
        return uploadIds.Count > 0
            ? new DysonMetaPromptRequest(trimmed, clientMessageId, null, uploadIds)
            : new DysonMetaPromptRequest(trimmed, clientMessageId, images.Count > 0 ? images : null);
    }

    /// <summary>
    /// True for the bubble of a secure-data request (<see cref="DysonSecureDataRequest.FormatBubbleMessage"/>): secrets are
    /// answered on the host PC only, so a remote client shows a note instead of a card.
    /// </summary>
    public static bool IsSecureDataBubble(string? text) =>
        text is not null
        && (text == DysonSecureDataRequest.PendingTitle
            || text.StartsWith(DysonSecureDataRequest.PendingTitle + "\n", StringComparison.Ordinal));

    public static DysonUserQuestion ToQuestion(QuestionDto q) => new(
        q.Id,
        q.Question,
        q.Choices,
        q.MultiSelect,
        q.AllowCustomAnswer,
        q.Answer is { } a ? new DysonUserQuestionAnswer(a.Selected, a.CustomText, a.AnsweredUtc) : null);

    private static IEnumerable<DysonRemoteMappedTurn> Mapped(IEnumerable<TurnDto> turns) => turns.Select(MapTurn);

    // The wire surface is the desktop serializer shape plus wire-only extras the desktop validator rejects: @media / @mediaError
    // on components and a surface-level embeddedQuestions. Work on a copy, take the extras off, then validate as usual.
    private static (DysonA2uiSurface? Surface, IReadOnlyDictionary<Guid, DysonUserQuestion?> Embedded, DysonRemoteSurfaceMedia Media)
        ReadSurface(JsonObject wire)
    {
        var copy = (JsonObject)wire.DeepClone();
        var embedded = new Dictionary<Guid, DysonUserQuestion?>();
        if (copy["embeddedQuestions"] is JsonArray list)
        {
            foreach (var node in list)
            {
                if (node is not JsonObject item)
                    continue;
                if (item["withdrawn"]?.GetValue<bool>() == true || item["question"] is null && item["choices"] is null)
                {
                    if (Guid.TryParse(item["id"]?.GetValue<string>(), out var gone))
                        embedded[gone] = null;
                    continue;
                }

                // `card` (C34c) is not a QuestionDto member and is ignored: the desktop derives the same card itself.
                var dto = item.Deserialize<QuestionDto>(Options);
                if (dto is not null)
                    embedded[dto.Id] = ToQuestion(dto);
            }
        }

        copy.Remove("embeddedQuestions");

        var media = new Dictionary<string, DysonRemoteMediaRef>();
        var errors = new Dictionary<string, string>();
        if (copy["components"] is JsonArray components)
        {
            foreach (var node in components)
            {
                if (node is not JsonObject component)
                    continue;
                var id = component["id"]?.GetValue<string>() ?? "";
                var wireMedia = component["@media"];
                var wireError = component["@mediaError"];
                component.Remove("@media");
                component.Remove("@mediaError");
                Collect(id, wireMedia, wireError, media, errors);
            }
        }

        var surface = DysonA2uiSurfaceSerializer.Deserialize(copy.ToJsonString());
        return (surface, embedded, new DysonRemoteSurfaceMedia(media, errors));
    }

    private static void Collect(
        string id,
        JsonNode? wireMedia,
        JsonNode? wireError,
        Dictionary<string, DysonRemoteMediaRef> media,
        Dictionary<string, string> errors)
    {
        // Single file: {token, ...}; ImageGallery: {path: {token, ...}}.
        if (wireMedia is JsonObject m)
        {
            if (m["token"] is not null)
            {
                if (ToRef(m) is { } single)
                    media[DysonRemoteSurfaceMedia.Key(id)] = single;
            }
            else
            {
                foreach (var (path, value) in m)
                {
                    if (value is JsonObject o && ToRef(o) is { } item)
                        media[DysonRemoteSurfaceMedia.Key(id, path)] = item;
                }
            }
        }

        switch (wireError)
        {
            case JsonObject map:
                foreach (var (path, value) in map)
                {
                    if (value is JsonValue v && v.TryGetValue<string>(out var text))
                        errors[DysonRemoteSurfaceMedia.Key(id, path)] = text;
                }

                break;
            case JsonValue v when v.TryGetValue<string>(out var single):
                errors[DysonRemoteSurfaceMedia.Key(id)] = single;
                break;
        }
    }

    private static DysonRemoteMediaRef? ToRef(JsonObject o) =>
        o["token"] is JsonValue t && t.TryGetValue<string>(out var token) && !string.IsNullOrEmpty(token)
            ? new DysonRemoteMediaRef(
                token,
                Str(o, "contentType"),
                o["size"] is JsonValue s && s.TryGetValue<long>(out var size) ? size : null,
                Str(o, "kind"),
                Str(o, "etag"),
                Int(o, "width"),
                Int(o, "height"))
            : null;

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Int(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
