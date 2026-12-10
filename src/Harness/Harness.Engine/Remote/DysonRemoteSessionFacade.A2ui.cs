using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace DysonHarness;

/// <summary>A2UI on the phone: C34 surface projection, C35 <c>SubmitA2uiAction</c>, C36 <c>GetPipelineCard</c>, C37 <c>@media</c> decoration.</summary>
public sealed partial class DysonRemoteSessionFacade
{
    public const string UnknownSurfaceError = "unknown_surface";
    public const string NotQuestionBoundError = "not_question_bound";
    public const string UnknownComponentError = "unknown_component";
    public const string AlreadyAnsweredError = "already answered";
    public const string ChecksFailedPrefix = "checks_failed: ";
    public const string LocalModelTooLargeError = "local_model_too_large";
    public const string LocalModelTooDeepError = "local_model_too_deep";
    public const string DataModelRequiredError = "A2UI: data model is required.";

    /// <summary>At most this many distinct media paths are resolved (and tokens minted) per surface copy.</summary>
    public const int MaxMediaPathsPerSurface = 60;

    private static readonly JsonSerializerOptions NodeOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // ponytail: session id to work directory id never changes for a persisted session, so it is cached for the process.
    private readonly ConcurrentDictionary<Guid, Guid> _workDirectoryIds = new();

    // ---- C34 -------------------------------------------------------------------------------

    /// <summary>
    /// The wire surface: the <see cref="DysonA2uiSurfaceSerializer"/> shape plus <c>embeddedQuestions</c> (the QuestionSlot
    /// targets; a withdrawn or unknown question is <c>{id, withdrawn:true}</c>).
    /// </summary>
    internal static JsonObject A2uiToJson(DysonA2uiSurface surface, DysonA2uiFeedProjection projection)
    {
        var json = (JsonObject)JsonNode.Parse(DysonA2uiSurfaceSerializer.Serialize(surface)!)!;
        var embedded = projection.EmbeddedFor(surface);
        if (embedded.Count == 0)
            return json;

        var list = new JsonArray();
        foreach (var (id, question) in embedded)
        {
            if (question is null)
            {
                list.Add(new JsonObject { ["id"] = id.ToString("D"), ["withdrawn"] = true });
                continue;
            }

            var entry = JsonSerializer.SerializeToNode(ToQuestionDto(question), NodeOptions)!.AsObject();
            // C34c: the slot draws the derived card with the generic renderer.
            if (DysonA2uiQuestionCard.Build(question) is { IsSuccess: true } card)
                entry["card"] = JsonNode.Parse(DysonA2uiSurfaceSerializer.Serialize(card.Value)!);
            list.Add(entry);
        }

        json["embeddedQuestions"] = list;
        return json;
    }

    // ---- C37 -------------------------------------------------------------------------------

    /// <summary>
    /// Delivers one turn snapshot. A subscriber with a device gets <c>@media</c> tokens minted for it on a copy of the surface;
    /// that is async file IO, so deliveries of one subscriber are chained to stay in order. No device: direct, undecorated.
    /// </summary>
    private void Deliver(Subscriber subscriber, Guid sessionId, TurnDto dto)
    {
        if (subscriber.DeviceId == Guid.Empty)
        {
            subscriber.OnTurn(sessionId, dto);
            return;
        }

        lock (subscriber)
            subscriber.Tail = DeliverAfterAsync(subscriber.Tail, subscriber, sessionId, dto);
    }

    private async Task DeliverAfterAsync(Task previous, Subscriber subscriber, Guid sessionId, TurnDto dto)
    {
        await previous.ConfigureAwait(false);
        try
        {
            if (dto.A2ui is { } surface)
            {
                var workDirectoryId = await WorkDirectoryIdAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
                dto = dto with { A2ui = await DecorateMediaAsync(subscriber.DeviceId, workDirectoryId, surface, CancellationToken.None).ConfigureAwait(false) };
            }

            subscriber.OnTurn(sessionId, dto);
        }
        catch (Exception)
        {
            // A broken subscriber or a failed lookup drops this push; the next snapshot of the turn carries the state.
        }
    }

    private async Task<Guid> WorkDirectoryIdAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        if (_workDirectoryIds.TryGetValue(sessionId, out var cached))
            return cached;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IDysonSessionRepository>();
        var full = await repo.GetFullSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var id = full.IsError ? Guid.Empty : full.Value.Session.WorkDirectoryId ?? Guid.Empty;
        if (id != Guid.Empty)
            _workDirectoryIds[sessionId] = id;
        return id;
    }

    /// <summary>
    /// Deep copy of <paramref name="surface"/> with <c>"@media": {token, contentType, size, kind, etag?, width?, height?}</c> or
    /// <c>"@mediaError": "&lt;card text&gt;"</c> added beside every <c>path</c> of Image, AudioPlayer and LocalVideo, and (ImageGallery)
    /// component-level maps keyed by the path string. Never touches the stored surface.
    /// </summary>
    internal async Task<JsonObject> DecorateMediaAsync(
        Guid deviceId,
        Guid workDirectoryId,
        JsonObject surface,
        CancellationToken cancellationToken)
    {
        var copy = (JsonObject)surface.DeepClone();
        if (copy["components"] is not JsonArray components)
            return copy;

        var cache = new Dictionary<(string Path, string Kind), (JsonObject? Media, string? Error)>();
        async Task<(JsonObject? Media, string? Error)> Resolve(string path, string kind)
        {
            if (cache.TryGetValue((path, kind), out var known))
                return known;
            if (cache.Count >= MaxMediaPathsPerSurface)
                return (null, "Too many media files in this view");
            var resolved = await ResolveMediaAsync(deviceId, workDirectoryId, path, kind, cancellationToken).ConfigureAwait(false);
            cache[(path, kind)] = resolved;
            return resolved;
        }

        foreach (var node in components)
        {
            if (node is not JsonObject component)
                continue;
            var name = DysonA2uiValidator.AsString(component["component"]);
            switch (name)
            {
                case "Image" or "AudioPlayer" or "LocalVideo":
                {
                    if (component["url"] is not null || DysonA2uiValidator.AsString(component["path"])?.Trim() is not { Length: > 0 } path)
                        break;
                    var kind = name switch { "Image" => "image", "AudioPlayer" => "audio", _ => "video" };
                    var (media, error) = await Resolve(path, kind).ConfigureAwait(false);
                    if (media is not null)
                        component["@media"] = media.DeepClone();
                    else
                        component["@mediaError"] = error;
                    break;
                }

                case "ImageGallery":
                {
                    var media = new JsonObject();
                    var errors = new JsonObject();
                    foreach (var key in new[] { "images", "items" })
                    {
                        if (component[key] is not JsonArray items)
                            continue;
                        foreach (var item in items)
                        {
                            var path = item is JsonObject o
                                ? o["url"] is null ? DysonA2uiValidator.AsString(o["path"])?.Trim() : null
                                : DysonA2uiValidator.AsString(item)?.Trim();
                            // ponytail: mirrors DysonA2uiImageGallery.KindOf (private): no http(s) and no other scheme means a path.
                            if (string.IsNullOrEmpty(path) || media.ContainsKey(path) || errors.ContainsKey(path) || HasUrlScheme(path))
                                continue;
                            var (found, error) = await Resolve(path, "image").ConfigureAwait(false);
                            if (found is not null)
                                media[path] = found.DeepClone();
                            else
                                errors[path] = error;
                        }
                    }

                    if (media.Count > 0)
                        component["@media"] = media;
                    if (errors.Count > 0)
                        component["@mediaError"] = errors;
                    break;
                }
            }
        }

        return copy;
    }

    private static bool HasUrlScheme(string s)
    {
        var colon = s.IndexOf(':');
        if (colon < 2)
            return false;
        for (var i = 0; i < colon; i++)
        {
            if (!char.IsAsciiLetterOrDigit(s[i]) && s[i] is not ('+' or '-' or '.'))
                return false;
        }

        return true;
    }

    private async Task<(JsonObject? Media, string? Error)> ResolveMediaAsync(
        Guid deviceId,
        Guid workDirectoryId,
        string path,
        string kind,
        CancellationToken cancellationToken)
    {
        if (workDirectoryId == Guid.Empty)
            return (null, NoWorkDirectoryError);

        var file = await WorkFiles.GetWorkFileAsync(deviceId, workDirectoryId, path, cancellationToken).ConfigureAwait(false);
        if (file.IsError)
        {
            return (null, file.Error switch
            {
                DysonRemoteWorkFiles.InvalidPathError => "Invalid file path",
                DysonRemoteWorkFiles.FileNotFoundError => $"File not found: {path}",
                DysonRemoteWorkFiles.UnknownWorkDirectoryError => "Unknown work directory",
                _ => file.Error,
            });
        }

        var dto = file.Value;
        var label = kind switch { "image" => "an image", "audio" => "an audio file", _ => "a video file" };
        if (dto.Kind == "tooLarge")
            return (null, $"File is too large: {path}");
        if (dto.Kind != kind || dto.MediaToken is null)
            return (null, $"Not {label}: {path}");
        var cap = kind switch { "image" => DysonA2uiImage.MaxBytes, "audio" => DysonA2uiAudio.MaxBytes, _ => long.MaxValue };
        if (dto.Size > cap)
            return (null, $"File is too large: {path}");

        var media = new JsonObject
        {
            ["token"] = dto.MediaToken,
            ["contentType"] = dto.ContentType,
            ["size"] = dto.Size,
            ["kind"] = dto.Kind,
        };
        if (dto.Etag is not null)
            media["etag"] = dto.Etag;
        if (dto.Width is { } w)
            media["width"] = w;
        if (dto.Height is { } h)
            media["height"] = h;
        return (media, null);
    }

    // ---- C35 -------------------------------------------------------------------------------

    /// <summary>
    /// Button or Pressable action on a question-bound agent surface. Only the component id and the local data model are client
    /// input; the event comes from the stored surface. Errors: <see cref="NotMetaSessionError"/>, <see cref="UnknownSurfaceError"/>,
    /// <see cref="NotQuestionBoundError"/>, <see cref="AlreadyAnsweredError"/>, <see cref="UnknownComponentError"/>,
    /// <c>checks_failed: &lt;message&gt;</c>, <see cref="LocalModelTooLargeError"/>, <see cref="LocalModelTooDeepError"/>.
    /// </summary>
    public async Task<Result<SubmitA2uiActionResultDto, string>> SubmitA2uiActionAsync(
        Guid sessionId,
        Guid turnId,
        string surfaceId,
        string sourceComponentId,
        JsonObject? localModel,
        CancellationToken cancellationToken = default)
    {
        if (localModel is null)
            return Result<SubmitA2uiActionResultDto, string>.AsError(DataModelRequiredError);
        if (Encoding.UTF8.GetByteCount(localModel.ToJsonString()) > DysonA2uiProtocol.MaxDataModelBytes)
            return Result<SubmitA2uiActionResultDto, string>.AsError(LocalModelTooLargeError);
        if (Depth(localModel) > DysonA2uiProtocol.MaxDataModelDepth)
            return Result<SubmitA2uiActionResultDto, string>.AsError(LocalModelTooDeepError);

        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<SubmitA2uiActionResultDto, string>.AsError(IsNotFound(loaded.Error) ? UnknownSessionError : loaded.Error);
        if (!IsMetaRoot(loaded.Value.Session))
            return Result<SubmitA2uiActionResultDto, string>.AsError(NotMetaSessionError);

        var session = loaded.Value.Session;
        var prepared = DysonA2uiReturnHandler.Prepare(session, turnId, surfaceId, sourceComponentId, localModel);
        if (prepared.IsError)
            return Result<SubmitA2uiActionResultDto, string>.AsError(MapA2uiError(prepared.Error));

        session.AppendLog($"A2UI action {prepared.Value.Action.ToWireJson()}");
        var answered = await AnswerAndQueueAsync(loaded.Value, prepared.Value.QuestionId, prepared.Value.Selected, prepared.Value.CustomText)
            .ConfigureAwait(false);
        return answered.IsError
            ? Result<SubmitA2uiActionResultDto, string>.AsError(answered.Error)
            : Result<SubmitA2uiActionResultDto, string>.AsValue(new SubmitA2uiActionResultDto(true));
    }

    /// <summary>Stable error codes for the <see cref="DysonA2uiReturnHandler.Prepare"/> messages; everything else passes through.</summary>
    internal static string MapA2uiError(string error)
    {
        if (error.Contains("already answered", StringComparison.Ordinal))
            return AlreadyAnsweredError;
        if (error is "A2UI: surface not found." or "A2UI: unknown surface." or "PostUserQuestion: not found.")
            return UnknownSurfaceError;
        if (error == "A2UI: this surface is not bound to a question.")
            return NotQuestionBoundError;
        if (error.StartsWith("no Button or Pressable", StringComparison.Ordinal))
            return UnknownComponentError;
        // Everything Prepare itself words starts with "A2UI:" / "PostUserQuestion:"; the rest is a failed @checks message.
        return error.StartsWith("A2UI:", StringComparison.Ordinal) || error.StartsWith("PostUserQuestion:", StringComparison.Ordinal)
            ? error
            : ChecksFailedPrefix + error;
    }

    private static int Depth(JsonNode? node) => node switch
    {
        JsonObject o => 1 + (o.Count == 0 ? 0 : o.Max(p => Depth(p.Value))),
        JsonArray a => 1 + (a.Count == 0 ? 0 : a.Max(Depth)),
        _ => 0,
    };

    // ---- C36 -------------------------------------------------------------------------------

    /// <summary>
    /// Server snapshot of a PipelineRun component (<c>gh</c> runs on the PC). The run or job ids come from the STORED surface;
    /// the client only names the component. Errors: <see cref="NotMetaSessionError"/>, <see cref="UnknownTurnError"/>,
    /// <see cref="UnknownSurfaceError"/> (turn has no surface), <see cref="UnknownComponentError"/> (not a PipelineRun).
    /// </summary>
    public async Task<Result<PipelineCardDto, string>> GetPipelineCardAsync(
        Guid sessionId,
        Guid turnId,
        string componentId,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<PipelineCardDto, string>.AsError(IsNotFound(loaded.Error) ? UnknownSessionError : loaded.Error);
        var session = loaded.Value.Session;
        if (!IsMetaRoot(session))
            return Result<PipelineCardDto, string>.AsError(NotMetaSessionError);

        var turn = session.Turns.ToArray().FirstOrDefault(t => t.Id == turnId);
        if (turn is null)
            return Result<PipelineCardDto, string>.AsError(UnknownTurnError);
        if (turn.A2uiSurface is not { } surface)
            return Result<PipelineCardDto, string>.AsError(UnknownSurfaceError);
        if (!surface.Components.TryGetValue(componentId ?? "", out var component)
            || DysonA2uiValidator.AsString(component["component"]) != "PipelineRun")
        {
            return Result<PipelineCardDto, string>.AsError(UnknownComponentError);
        }

        var runId = component["runId"] is JsonValue r && r.TryGetValue<long>(out var id) ? id : 0;
        var jobIds = component["jobIds"] is JsonArray array
            ? array.Select(static n => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : 0).Where(static x => x > 0).ToList()
            : [];

        var service = await ResolvePipelineServiceAsync(session, cancellationToken).ConfigureAwait(false);
        var card = await BuildPipelineCardAsync(service, runId, jobIds, cancellationToken).ConfigureAwait(false);
        return Result<PipelineCardDto, string>.AsValue(ToPipelineCardDto(card));
    }

    private async Task<DysonVersionControlService?> ResolvePipelineServiceAsync(DysonAgentSession session, CancellationToken ct)
    {
        var workDirectoryId = await WorkDirectoryIdAsync(session.PersistenceId, ct).ConfigureAwait(false);
        if (workDirectoryId == Guid.Empty)
            return null;

        await using var scope = _scopeFactory.CreateAsyncScope();
        // The runtime's own registry first (as DysonSessionRuntime.ResolvePipelineService); the session hook is the fallback.
        if (scope.ServiceProvider.GetService<DysonVersionControlRegistry>() is { } registry)
        {
            var wd = await scope.ServiceProvider.GetRequiredService<IDysonWorkDirectoryRepository>()
                .GetAsync(workDirectoryId, ct).ConfigureAwait(false);
            if (wd.IsError)
                return null;
            var created = registry.GetOrCreate(wd.Value);
            return created.IsError ? null : created.Value;
        }

        if (session.Config.Pipelines is { } hook)
        {
            var hooked = await hook(workDirectoryId, ct).ConfigureAwait(false);
            return hooked.IsError ? null : hooked.Value;
        }

        return null;
    }

    // Same loading rules as A2uiPipelineRun.razor (snapshot first, gh only for what it lacks); no cross-call cache.
    internal static async Task<DysonA2uiPipelineRunCard> BuildPipelineCardAsync(
        DysonVersionControlService? service,
        long runId,
        IReadOnlyList<long> jobIds,
        CancellationToken ct)
    {
        var now = DateTimeOffset.Now;
        if (service is null)
            return DysonA2uiPipelineRunCard.Build(runId, null, null, null, detected: false, now);

        var snapshot = service.Snapshot;
        DysonPipelineError? error = null;
        if (runId > 0)
        {
            DysonPipelineRun? run = null;
            IReadOnlyList<DysonPipelineJob>? jobs = null;
            if (snapshot?.Runs.FirstOrDefault(r => r.Id == runId) is { } inSnapshot)
            {
                run = inSnapshot;
                if (snapshot.Jobs.TryGetValue(runId, out var known))
                    jobs = known;
                else
                {
                    service.RequestJobs(runId);
                    jobs = [];
                }
            }
            else
            {
                var fetched = await service.GetRunAsync(runId, ct).ConfigureAwait(false);
                if (fetched.IsError)
                    error = fetched.Error;
                else
                {
                    run = fetched.Value;
                    var list = await service.GetJobsAsync(runId, ct).ConfigureAwait(false);
                    if (list.IsSuccess)
                        jobs = list.Value;
                    else
                        error = list.Error;
                }
            }

            return DysonA2uiPipelineRunCard.Build(runId, run, jobs, error, error?.Kind != DysonPipelineErrorKind.NotDetected, now);
        }

        var found = new Dictionary<long, DysonPipelineJob>();
        var gone = new HashSet<long>();
        var all = snapshot?.Jobs.Values.SelectMany(static j => j).ToList() ?? [];
        var wanted = jobIds.ToHashSet();
        foreach (var id in jobIds)
        {
            if (all.FirstOrDefault(j => j.Id == id) is { } inSnapshot)
                found[id] = inSnapshot;
        }

        foreach (var id in jobIds)
        {
            if (found.ContainsKey(id) || gone.Contains(id))
                continue;
            var job = await service.GetJobAsync(id, ct).ConfigureAwait(false);
            if (job.IsError)
            {
                if (job.Error.Kind == DysonPipelineErrorKind.RepoNotFound)
                    gone.Add(id);
                else
                {
                    error = job.Error;
                    break;
                }

                continue;
            }

            found[id] = job.Value;
            if (wanted.Any(w => !found.ContainsKey(w) && !gone.Contains(w)))
            {
                var siblings = await service.GetJobsAsync(job.Value.RunId, ct).ConfigureAwait(false);
                if (siblings.IsSuccess)
                {
                    foreach (var sibling in siblings.Value.Where(s => wanted.Contains(s.Id)))
                        found[sibling.Id] = sibling;
                }
            }
        }

        var runs = new Dictionary<long, DysonPipelineRun>();
        foreach (var rid in found.Values.Select(static j => j.RunId).Distinct())
        {
            if (snapshot?.Runs.FirstOrDefault(r => r.Id == rid) is { } inSnapshot)
                runs[rid] = inSnapshot;
            else if ((await service.GetRunAsync(rid, ct).ConfigureAwait(false)) is { IsSuccess: true } fetched)
                runs[rid] = fetched.Value;
        }

        var missingAll = jobIds.All(id => !found.ContainsKey(id));
        return DysonA2uiPipelineRunCard.BuildJobs(
            jobIds, found, runs, error is not null && missingAll ? error : null,
            error?.Kind != DysonPipelineErrorKind.NotDetected, now);
    }

    internal static PipelineCardDto ToPipelineCardDto(DysonA2uiPipelineRunCard card) =>
        new(
            card.Message,
            card.Groups.Select(g => new PipelineGroupDto(
                g.Run is { } r
                    ? new PipelineRunDto(r.RunId, r.Header, r.Title, r.Meta, r.StateLabel, r.StateClass, r.IsRunning, r.IsActive, r.OpenFunc)
                    : null,
                g.Jobs.Select(j => new PipelineJobDto(j.Id, j.Name, j.StateLabel, j.StateClass, j.IsRunning, j.IsActive, j.Duration, j.OpenFunc, j.Message)).ToList(),
                g.More)).ToList(),
            card.IsActive);
}
