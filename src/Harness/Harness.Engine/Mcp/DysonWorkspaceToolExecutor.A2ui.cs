using System.Text.Json;

namespace DysonHarness;

public sealed partial class DysonWorkspaceToolExecutor
{
    private const string A2uiRetryHint = "\nFix the JSON and call RenderA2ui again with the same surfaceId.";

    /// <summary>
    /// RenderA2ui: validate (shape, catalog, ActionButton funcs), then apply to the session's surface.
    /// The surface lives on the DisplayInfo turn; the tool result is a small acknowledgement or the spec's
    /// VALIDATION_FAILED wire error (prompt-generate-validate loop). A failure leaves the last good render
    /// and an inline error strip.
    /// </summary>
    private async Task<DysonToolCallResult> RenderA2uiAsync(DysonToolCall call, CancellationToken cancellationToken)
    {
        var denied = RejectUnlessMetaAgent(call, "RenderA2ui");
        if (denied is not null)
            return denied;

        string raw;
        Guid? questionId = null;
        string? message;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("messages", out var messages))
                return Error(call, "RenderA2ui: messages is required.");
            raw = messages.GetRawText();

            var questionRaw = GetOptionalString(root, "questionId");
            if (questionRaw is not null)
            {
                if (!Guid.TryParse(questionRaw, out var parsed) || parsed == Guid.Empty)
                    return Error(call, "RenderA2ui: questionId must be a GUID.");
                questionId = parsed;
            }

            message = GetOptionalString(root, "message");
        }
        catch (JsonException)
        {
            return Error(call, "RenderA2ui: invalid JSON arguments.");
        }

        var parsedMessages = DysonA2uiValidator.Parse(raw);
        if (parsedMessages.IsError)
            return A2uiError(call, parsedMessages.Error, questionId, message);

        var surfaceId = parsedMessages.Value[0].SurfaceId;
        foreach (var (pointer, func) in DysonA2uiValidator.LinkFuncPointers(parsedMessages.Value))
        {
            var resolved = await DysonBuiltInConversationActions
                .TryResolveAsync(func, WorkRoot, cancellationToken)
                .ConfigureAwait(false);
            if (resolved is { IsError: false })
                continue;

            var reason = resolved is { } failed
                ? failed.Error
                : "links must be open_plan:{planId}, open_scratch:{id}, open_file:{path}, open_folder:{path} or an http(s) URL";
            return A2uiError(
                call,
                new DysonA2uiError(DysonA2uiProtocol.ValidationFailed, surfaceId, pointer, reason),
                questionId,
                message);
        }

        // LocalVideo / Model3D / Image / AudioPlayer paths follow open_file: an escaping path fails here; missing/unsupported files are card text.
        foreach (var (pointer, path) in DysonA2uiLocalVideo.PathPointers(parsedMessages.Value)
                     .Concat(DysonA2uiLocalVideo.PathPointers(parsedMessages.Value, DysonA2uiModel3D.ComponentName))
                     .Concat(DysonA2uiLocalVideo.PathPointers(parsedMessages.Value, DysonA2uiImage.ComponentName))
                     .Concat(DysonA2uiLocalVideo.PathPointers(parsedMessages.Value, DysonA2uiAudio.ComponentName))
                     .Concat(DysonA2uiImageGallery.PathPointers(parsedMessages.Value)))
        {
            var resolved = await DysonA2uiLocalVideo.ResolveRelativeAsync(path, WorkRoot, cancellationToken).ConfigureAwait(false);
            if (resolved.IsError)
            {
                return A2uiError(
                    call,
                    new DysonA2uiError(DysonA2uiProtocol.ValidationFailed, surfaceId, pointer, resolved.Error),
                    questionId,
                    message);
            }
        }

        // DirectoryView.path follows open_folder: ("." is the work root, which open_file: rejects).
        foreach (var (pointer, path) in DysonA2uiLocalVideo.PathPointers(parsedMessages.Value, DysonA2uiDirectoryView.ComponentName))
        {
            var resolved = await DysonA2uiDirectoryView.ResolveRelativeAsync(path, WorkRoot, cancellationToken).ConfigureAwait(false);
            if (resolved.IsError)
            {
                return A2uiError(
                    call,
                    new DysonA2uiError(DysonA2uiProtocol.ValidationFailed, surfaceId, pointer, resolved.Error),
                    questionId,
                    message);
            }
        }

        var applied = _session.TryApplyA2ui(parsedMessages.Value, questionId, message);
        if (applied.IsError)
            return A2uiError(call, applied.Error, questionId, message);

        var a = applied.Value;
        return Ok(call, JsonSerializer.Serialize(new
        {
            ok = true,
            surfaceId = a.SurfaceId,
            turnId = a.TurnId,
            revision = a.Revision,
            deleted = a.Deleted,
            // false: older than the newest 50 live surfaces, so the user no longer sees it (it still updates).
            rendered = a.Rendered,
        }));
    }

    /// <summary>
    /// ActualizeA2UISurface: moves an existing surface to a new newest DisplayInfo turn (<see cref="DysonAgentSession.TryActualizeA2uiSurface"/>).
    /// Hosts persist and push both turns through the usual TurnAdded / TurnUpdated path; a moved open question's pending row is
    /// re-pointed by the TurnAdded insert (<see cref="DysonPendingUserQuestionHooks.InsertAsync"/> is idempotent per card).
    /// </summary>
    private DysonToolCallResult ActualizeA2uiSurface(DysonToolCall call)
    {
        var denied = RejectUnlessMetaAgent(call, "ActualizeA2UISurface");
        if (denied is not null)
            return denied;

        string? surfaceId;
        string? message;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return Error(call, "ActualizeA2UISurface: surfaceId is required.");
            surfaceId = GetOptionalString(doc.RootElement, "surfaceId");
            message = GetOptionalString(doc.RootElement, "message");
        }
        catch (JsonException)
        {
            return Error(call, "ActualizeA2UISurface: invalid JSON arguments.");
        }

        if (surfaceId is null)
            return Error(call, "ActualizeA2UISurface: surfaceId is required.");
        if (message is { Length: > 2000 })
            return Error(call, "ActualizeA2UISurface: message is longer than 2000 characters.");

        var moved = _session.TryActualizeA2uiSurface(surfaceId, message);
        if (moved.IsError)
            return Error(call, "ActualizeA2UISurface: " + moved.Error);

        var m = moved.Value;
        return Ok(call, JsonSerializer.Serialize(new
        {
            ok = true,
            surfaceId = m.SurfaceId,
            turnId = m.TurnId,
            fromTurnId = m.FromTurnId,
            // false: it already was the latest chat bubble, nothing changed.
            moved = m.Moved,
        }));
    }

    /// <summary>Inline error strip (only when the error names a stub-safe surfaceId) plus the wire error as the tool result.</summary>
    private DysonToolCallResult A2uiError(DysonToolCall call, DysonA2uiError error, Guid? questionId, string? message)
    {
        if (error.SurfaceId is { } surfaceId)
            _session.NoteA2uiError(surfaceId, questionId, message, error);
        return Error(call, error.ToWireJson() + A2uiRetryHint);
    }
}
