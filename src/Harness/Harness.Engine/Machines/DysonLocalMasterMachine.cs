using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace DysonHarness;

/// <summary>
/// This PC as a master machine: a thin projection of <see cref="DysonRemoteSessionFacade"/> and <see cref="DysonRemoteWorkFiles"/>,
/// so local and remote return the same DTOs. No network. The local Meta page keeps its rich <c>DysonUiHost</c> path; this feeds
/// the merged work-directory list, shared DTO-driven components and the loopback parity tests.
/// </summary>
public sealed class DysonLocalMasterMachine : IDysonMasterMachine
{
    /// <summary>
    /// The device id local reads mint media tokens for (<see cref="Guid.Empty"/> means "no device" and mints none).
    /// Tokens only ever pass through this machine's own <see cref="IDysonWorkDirectoryBrowser.OpenMediaAsync"/>.
    /// </summary>
    public static readonly Guid LocalDeviceId = new("0c0a1000-0000-4000-8000-00000000d150");

    public const string NotSupportedYetError = "not_supported_yet";
    public const string UnknownWorkDirectoryError = DysonRemoteWorkFiles.UnknownWorkDirectoryError;

    private readonly DysonRemoteSessionFacade _facade;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DysonMessageBus? _bus;

    public DysonLocalMasterMachine(
        DysonRemoteSessionFacade facade,
        IServiceScopeFactory scopeFactory,
        DysonMessageBus? bus = null)
    {
        _facade = facade ?? throw new ArgumentNullException(nameof(facade));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _bus = bus;
        Files = new LocalBrowser(facade.WorkFiles);
    }

    public DysonMachineId Id => DysonMachineId.Local;

    public string DisplayName => Environment.MachineName;

    public bool IsRemote => false;

    public DysonMachineCapabilities Capabilities => DysonMachineCapabilities.All;

    public DysonMachineConnectionState State => DysonMachineConnectionState.Connected;

    // Never raised: the local machine is always connected.
    public event Action<DysonMachineConnectionState>? StateChanged
    {
        add { }
        remove { }
    }

    public IDysonWorkDirectoryBrowser Files { get; }

    public Task<Result<IReadOnlyList<WorkDirectoryDto>, string>> ListWorkDirectoriesAsync(CancellationToken ct = default) =>
        _facade.ListWorkDirectoriesAsync(ct);

    public async Task<Result<IDysonMetaAgentChannel, string>> OpenMetaAsync(Guid workDirectoryId, CancellationToken ct = default)
    {
        var opened = await _facade.OpenMetaSessionAsync(workDirectoryId, ct).ConfigureAwait(false);
        if (opened.IsError)
            return Result<IDysonMetaAgentChannel, string>.AsError(opened.Error);

        var channel = new LocalChannel(this, opened.Value.Id, workDirectoryId);
        var panel = await _facade.SubscribeMetaPanelAsync(
                channel.SessionId,
                (id, agents) => Publish(new DysonRemoteMetaAgentsEvent(Id.PeerId, id, agents)),
                (id, plans) => Publish(new DysonRemotePlansEvent(Id.PeerId, id, plans)),
                ct)
            .ConfigureAwait(false);
        if (panel.IsError)
            return Result<IDysonMetaAgentChannel, string>.AsError(panel.Error);

        channel.Track(panel.Value);
        return Result<IDysonMetaAgentChannel, string>.AsValue(channel);
    }

    private void Publish<TEvent>(TEvent message)
        where TEvent : IDysonMessageBusEvent =>
        _bus?.Publish(DysonBusScopes.RemotePeer(Id.PeerId), message);

    private sealed class LocalChannel(DysonLocalMasterMachine owner, Guid sessionId, Guid workDirectoryId) : IDysonMetaAgentChannel
    {
        private readonly DysonRemoteSessionFacade _facade = owner._facade;
        private readonly ConcurrentDictionary<IDisposable, byte> _leases = new();
        private int _disposed;

        public Guid SessionId { get; } = sessionId;

        public Guid WorkDirectoryId { get; } = workDirectoryId;

        public void Track(IDisposable lease) => _leases[lease] = 0;

        public Task<Result<ConversationDto, string>> GetConversationAsync(
            Guid sessionId, Guid? before, Guid? since, int limit, CancellationToken ct) =>
            _facade.GetConversationAsync(sessionId, before, since, limit, ct, LocalDeviceId);

        public async Task<Result<IAsyncDisposable, string>> SubscribeAsync(Guid sessionId, CancellationToken ct)
        {
            var peerId = owner.Id.PeerId;
            var leased = await _facade.SubscribeSessionAsync(
                    sessionId,
                    (id, turn) => owner.Publish(new DysonRemoteTurnUpsertedEvent(peerId, id, turn)),
                    (id, status) => owner.Publish(new DysonRemoteSessionStatusEvent(peerId, id, status)),
                    ct,
                    LocalDeviceId)
                .ConfigureAwait(false);
            if (leased.IsError)
                return Result<IAsyncDisposable, string>.AsError(leased.Error);

            Track(leased.Value);
            return Result<IAsyncDisposable, string>.AsValue(new Lease(this, leased.Value));
        }

        public Task<Result<SendPromptResultDto, string>> SendPromptAsync(DysonMetaPromptRequest req, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(req);
            if (req.UploadIds is { Count: > 0 } uploads)
                return _facade.SendPromptWithUploadsAsync(LocalDeviceId, SessionId, req.Text, req.ClientMessageId, uploads, ct);
            if (req.Images is { Count: > 0 } images)
                return _facade.SendPromptWithImagesAsync(SessionId, req.Text, req.ClientMessageId, images, ct);
            return _facade.SendPromptAsync(SessionId, req.Text, req.ClientMessageId, ct);
        }

        public Task<VoidResult<string>> CancelAsync(CancellationToken ct) =>
            _facade.CancelPromptAsync(SessionId, ct);

        public Task<VoidResult<string>> AnswerQuestionAsync(
            Guid questionId, IReadOnlyList<string> selected, string? custom, CancellationToken ct) =>
            _facade.AnswerQuestionAsync(SessionId, questionId, selected, custom, ct);

        public Task<Result<SubmitA2uiActionResultDto, string>> SubmitA2uiActionAsync(
            Guid turnId, string surfaceId, string componentId, JsonObject localModel, CancellationToken ct) =>
            _facade.SubmitA2uiActionAsync(SessionId, turnId, surfaceId, componentId, localModel, ct);

        public Task<Result<PipelineCardDto, string>> GetPipelineCardAsync(Guid turnId, string componentId, CancellationToken ct) =>
            _facade.GetPipelineCardAsync(SessionId, turnId, componentId, ct);

        public Task<Result<ToolCallDetailDto, string>> GetToolCallAsync(
            Guid sessionId, Guid turnId, string callId, CancellationToken ct) =>
            _facade.GetToolCallAsync(sessionId, turnId, callId, ct);

        public Task<Result<MetaAgentsDto, string>> ListAgentsAsync(CancellationToken ct) =>
            _facade.ListMetaAgentsAsync(SessionId, ct);

        public Task<Result<IReadOnlyList<PendingQuestionDto>, string>> ListPendingQuestionsAsync(CancellationToken ct) =>
            _facade.ListPendingQuestionsAsync(SessionId, ct);

        public Task<Result<IReadOnlyList<PlanDto>, string>> ListPlansAsync(CancellationToken ct) =>
            _facade.ListPlansAsync(WorkDirectoryId, ct);

        public Task<Result<PlanDetailDto, string>> GetPlanAsync(long planId, CancellationToken ct) =>
            _facade.GetPlanAsync(WorkDirectoryId, planId, ct);

        public async Task<Result<IReadOnlyList<ScratchFileSummaryDto>, string>> ListScratchAsync(CancellationToken ct)
        {
            await using var scope = owner._scopeFactory.CreateAsyncScope();
            var directories = scope.ServiceProvider.GetRequiredService<IDysonWorkDirectoryRepository>();
            if ((await directories.GetAsync(WorkDirectoryId, ct).ConfigureAwait(false)).IsError)
                return Result<IReadOnlyList<ScratchFileSummaryDto>, string>.AsError(UnknownWorkDirectoryError);

            var repo = scope.ServiceProvider.GetRequiredService<IDysonMetaScratchFileRepository>();
            var listed = await repo.ListAsync(WorkDirectoryId, ct).ConfigureAwait(false);
            if (listed.IsError)
                return Result<IReadOnlyList<ScratchFileSummaryDto>, string>.AsError(listed.Error);

            IReadOnlyList<ScratchFileSummaryDto> dtos = listed.Value
                .OrderByDescending(f => f.UpdatedUtc)
                .ThenByDescending(f => f.Id)
                .Select(f => new ScratchFileSummaryDto(f.Id, f.Title, AsUtc(f.UpdatedUtc), f.ContentLength))
                .ToList();
            return Result<IReadOnlyList<ScratchFileSummaryDto>, string>.AsValue(dtos);
        }

        public Task<Result<ScratchFileDto, string>> GetScratchAsync(long id, CancellationToken ct) =>
            _facade.GetScratchFileAsync(WorkDirectoryId, id, ct);

        // ponytail: any session id of the local subject is readable, like the facade's other reads; no tree-membership check.
        public async Task<Result<IReadOnlyList<TodoDto>, string>> GetTodosAsync(Guid sessionId, CancellationToken ct)
        {
            if (sessionId == Guid.Empty)
                return Result<IReadOnlyList<TodoDto>, string>.AsError("Session id is required.");

            await using var scope = owner._scopeFactory.CreateAsyncScope();
            var repo = scope.ServiceProvider.GetRequiredService<IDysonSessionRepository>();
            var listed = await repo.ListTodosAsync(sessionId, ct).ConfigureAwait(false);
            if (listed.IsError)
            {
                return Result<IReadOnlyList<TodoDto>, string>.AsError(
                    listed.Error.Contains("not found", StringComparison.OrdinalIgnoreCase)
                        ? DysonRemoteSessionFacade.UnknownSessionError
                        : listed.Error);
            }

            IReadOnlyList<TodoDto> dtos = listed.Value
                .OrderBy(t => t.Sequence)
                .Select(t => new TodoDto(t.TaskCode, t.DisplayName, t.Status.ToString(), t.Comments, AsUtc(t.UpdatedUtc)))
                .ToList();
            return Result<IReadOnlyList<TodoDto>, string>.AsValue(dtos);
        }

        // C42 lands with the facade method in a later phase.
        public Task<VoidResult<string>> StopAgentAsync(Guid agentSessionId, CancellationToken ct) =>
            Task.FromResult(VoidResult<string>.AsError(NotSupportedYetError));

        public Task<Result<SessionModelDto, string>> GetModelAsync(CancellationToken ct) =>
            _facade.GetSessionModelAsync(SessionId, ct);

        public Task<Result<SessionModelDto, string>> SetModelAsync(string slug, string? effort, CancellationToken ct) =>
            _facade.SetSessionModelAsync(SessionId, slug, effort, ct);

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                foreach (var lease in _leases.Keys)
                    lease.Dispose();
                _leases.Clear();
            }

            return ValueTask.CompletedTask;
        }

        private sealed class Lease(LocalChannel channel, IDisposable inner) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                if (channel._leases.TryRemove(inner, out _))
                    inner.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class LocalBrowser(DysonRemoteWorkFiles workFiles) : IDysonWorkDirectoryBrowser
    {
        public Task<Result<WorkDirectoryListingDto, string>> ListAsync(
            Guid workDirectoryId, string relativePath, CancellationToken ct) =>
            workFiles.ListWorkDirectoryEntriesAsync(workDirectoryId, relativePath, ct);

        public Task<Result<WorkFileDto, string>> ReadAsync(Guid workDirectoryId, string relativePath, CancellationToken ct) =>
            workFiles.GetWorkFileAsync(LocalDeviceId, workDirectoryId, relativePath, ct);

        public async Task<Result<DysonMachineMediaResponse, string>> OpenMediaAsync(
            string mediaToken, string? range, string? ifNoneMatch, CancellationToken ct)
        {
            var opened = await workFiles.OpenMediaAsync(mediaToken, LocalDeviceId, ifNoneMatch, ct).ConfigureAwait(false);
            if (opened.IsError)
            {
                return Result<DysonMachineMediaResponse, string>.AsError(opened.Error switch
                {
                    DysonRemoteMediaError.TooLarge => "too_large",
                    DysonRemoteMediaError.Unprocessable => "unprocessable",
                    DysonRemoteMediaError.Busy => "busy",
                    _ => "not_found",
                });
            }

            var media = opened.Value;
            var etag = "\"" + media.Etag + "\"";
            switch (media.Kind)
            {
                case DysonRemoteMediaKind.NotModified:
                    return Ok(new DysonMachineMediaResponse(304, null, null, etag, null, Stream.Null));
                case DysonRemoteMediaKind.Image:
                    // Range is ignored for the small rendition, like the HTTP endpoint.
                    return Ok(new DysonMachineMediaResponse(
                        200, media.ContentType, media.Bytes!.Length, etag, null, new MemoryStream(media.Bytes, writable: false)));
                default:
                    return OpenFile(media, etag, range);
            }
        }

        private static Result<DysonMachineMediaResponse, string> OpenFile(DysonRemoteMedia media, string etag, string? range)
        {
            FileStream stream;
            try
            {
                stream = new FileStream(
                    media.Path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Result<DysonMachineMediaResponse, string>.AsError("not_found");
            }

            var length = stream.Length;
            if (range is null || !RangeHeaderValue.TryParse(range, out var header)
                || header.Unit != "bytes" || header.Ranges.Count != 1)
            {
                return Ok(new DysonMachineMediaResponse(200, media.ContentType, length, etag, null, stream));
            }

            var r = header.Ranges.First();
            long start;
            long end;
            if (r.From is null)
            {
                var suffix = r.To ?? 0;
                start = Math.Max(0, length - suffix);
                end = length - 1;
                if (suffix <= 0)
                    start = length;
            }
            else
            {
                start = r.From.Value;
                end = Math.Min(r.To ?? length - 1, length - 1);
            }

            if (start >= length || end < start)
            {
                stream.Dispose();
                return Ok(new DysonMachineMediaResponse(416, null, 0, etag, $"bytes */{length}", Stream.Null));
            }

            stream.Seek(start, SeekOrigin.Begin);
            return Ok(new DysonMachineMediaResponse(
                206, media.ContentType, end - start + 1, etag, $"bytes {start}-{end}/{length}", new SliceStream(stream, end - start + 1)));
        }

        private static Result<DysonMachineMediaResponse, string> Ok(DysonMachineMediaResponse response) =>
            Result<DysonMachineMediaResponse, string>.AsValue(response);
    }

    /// <summary>Read-only view of the next <c>remaining</c> bytes of an already-positioned stream; disposing it disposes the stream.</summary>
    private sealed class SliceStream(Stream inner, long remaining) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (remaining <= 0)
                return 0;
            var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, remaining)]);
            remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (remaining <= 0)
                return 0;
            var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remaining)], cancellationToken).ConfigureAwait(false);
            remaining -= read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private static DateTime AsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
