namespace DysonHarness;

/// <summary>
/// The local Meta root's rows straight from <see cref="IDysonPendingUserQuestionRepository"/>. Answering and cancelling a
/// secure-data request go through delegates so the desktop keeps its existing paths (<c>DysonUiHost</c>).
/// </summary>
public sealed class DysonLocalPendingQuestionSource : IDysonPendingQuestionSource
{
    private readonly Guid _sessionId;
    private readonly IDysonPendingUserQuestionRepository _repo;
    private readonly DysonMessageBus _bus;
    private readonly Func<Guid, IReadOnlyList<string>, string?, CancellationToken, Task<VoidResult<string>>> _answer;
    private readonly Func<Guid, CancellationToken, Task<VoidResult<string>>> _cancelSecureData;
    private readonly IDisposable? _subscription;

    public DysonLocalPendingQuestionSource(
        Guid sessionId,
        IDysonPendingUserQuestionRepository repo,
        DysonMessageBus bus,
        Func<Guid, IReadOnlyList<string>, string?, CancellationToken, Task<VoidResult<string>>> answer,
        Func<Guid, CancellationToken, Task<VoidResult<string>>> cancelSecureData)
    {
        _sessionId = sessionId;
        _repo = repo ?? throw new ArgumentNullException(nameof(repo));
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
        _answer = answer ?? throw new ArgumentNullException(nameof(answer));
        _cancelSecureData = cancelSecureData ?? throw new ArgumentNullException(nameof(cancelSecureData));
        var subscribed = _bus.Subscribe<DysonPendingUserQuestionsChangedEvent>(
            DysonBusScopes.Session(sessionId), _ => Changed?.Invoke());
        _subscription = subscribed.IsSuccess ? subscribed.Value : null;
    }

    public string? HostName => null;

    public bool CanAnswerSecureData => true;

    public event Action? Changed;

    public async Task<Result<IReadOnlyList<DysonPendingUserQuestion>, string>> ListAsync(CancellationToken ct = default)
    {
        if (_sessionId == Guid.Empty)
            return Result<IReadOnlyList<DysonPendingUserQuestion>, string>.AsValue([]);

        return await _repo.ListAsync(_sessionId, ct).ConfigureAwait(false);
    }

    public Task<VoidResult<string>> AnswerAsync(
        Guid questionGuid, IReadOnlyList<string> selected, string? customText, CancellationToken ct = default) =>
        _answer(questionGuid, selected, customText, ct);

    public async Task<VoidResult<string>> DismissAsync(DysonPendingUserQuestion row, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.Kind == DysonPendingUserQuestionKind.SecureData)
            return await _cancelSecureData(row.QuestionGuid, ct).ConfigureAwait(false);

        var deleted = await _repo.DeleteAsync(row.Id, _sessionId, ct).ConfigureAwait(false);
        if (deleted.IsError)
            return deleted;

        _bus.Publish(DysonBusScopes.Session(_sessionId), new DysonPendingUserQuestionsChangedEvent(_sessionId));
        return VoidResult<string>.Success;
    }

    public void Dispose() => _subscription?.Dispose();
}

/// <summary>
/// A paired PC's Meta root over its <see cref="IDysonMetaAgentChannel"/>. Secure-data rows are listed read-only (keys and
/// descriptions) and can only be handled on the host. The source does not own or dispose the channel.
/// </summary>
public sealed class DysonRemotePendingQuestionSource : IDysonPendingQuestionSource
{
    /// <summary>Window that coalesces the root's turn pushes into one <see cref="Changed"/>.</summary>
    public static readonly TimeSpan DefaultRefreshDelay = TimeSpan.FromMilliseconds(500);

    private readonly IDysonMetaAgentChannel _channel;
    private readonly IDisposable? _subscription;
    private readonly TimeSpan _refreshDelay;
    private readonly Timer _refreshTimer;
    private int _refreshPending;
    private volatile bool _disposed;

    public DysonRemotePendingQuestionSource(
        IDysonMetaAgentChannel channel, DysonMessageBus bus, Guid peerId, string hostName, TimeSpan? refreshDelay = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        ArgumentNullException.ThrowIfNull(bus);
        HostName = hostName;
        _refreshDelay = refreshDelay ?? DefaultRefreshDelay;
        _refreshTimer = new Timer(_ =>
        {
            Volatile.Write(ref _refreshPending, 0);
            if (!_disposed)
                Changed?.Invoke();
        });
        // ponytail: the root's turn pushes (streaming included) refresh the list at most once per window, trailing, so a
        // question row the host persists just after its turn push is still picked up. A dedicated host push of
        // DysonPendingUserQuestionsChangedEvent would replace this polling-by-push.
        var subscribed = bus.Subscribe<DysonRemoteTurnUpsertedEvent>(
            DysonBusScopes.RemotePeer(peerId),
            e =>
            {
                if (e.SessionId == _channel.SessionId)
                    ScheduleRefresh();
            });
        _subscription = subscribed.IsSuccess ? subscribed.Value : null;
    }

    private void ScheduleRefresh()
    {
        if (_disposed || Interlocked.Exchange(ref _refreshPending, 1) != 0)
            return;
        try
        {
            _refreshTimer.Change(_refreshDelay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposed meanwhile: nothing to refresh.
        }
    }

    /// <summary>The host pushes no turn for a dismiss, and an answer's push can beat its row delete: refresh after our own change.</summary>
    private async Task<VoidResult<string>> RefreshAfter(Task<VoidResult<string>> call)
    {
        var result = await call.ConfigureAwait(false);
        if (result.IsSuccess && !_disposed)
            Changed?.Invoke();
        return result;
    }

    public string? HostName { get; }

    public bool CanAnswerSecureData => false;

    public event Action? Changed;

    public async Task<Result<IReadOnlyList<DysonPendingUserQuestion>, string>> ListAsync(CancellationToken ct = default)
    {
        var listed = await _channel.ListPendingUserQuestionsAsync(ct).ConfigureAwait(false);
        if (listed.IsSuccess)
            return Result<IReadOnlyList<DysonPendingUserQuestion>, string>.AsValue(listed.Value.Select(ToRow).ToList());

        // An older host has no C43: its C38 list holds the question cards (no secure data).
        if (!listed.Error.Contains(DysonRemoteDispatcher.UnknownMethodError, StringComparison.Ordinal))
            return Result<IReadOnlyList<DysonPendingUserQuestion>, string>.AsError(listed.Error);

        var legacy = await _channel.ListPendingQuestionsAsync(ct).ConfigureAwait(false);
        if (legacy.IsError)
            return Result<IReadOnlyList<DysonPendingUserQuestion>, string>.AsError(legacy.Error);

        return Result<IReadOnlyList<DysonPendingUserQuestion>, string>.AsValue(legacy.Value.Select(ToLegacyRow).ToList());
    }

    public Task<VoidResult<string>> AnswerAsync(
        Guid questionGuid, IReadOnlyList<string> selected, string? customText, CancellationToken ct = default) =>
        RefreshAfter(_channel.AnswerQuestionAsync(questionGuid, selected, customText, ct));

    public Task<VoidResult<string>> DismissAsync(DysonPendingUserQuestion row, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.Kind == DysonPendingUserQuestionKind.SecureData
            ? Task.FromResult(VoidResult<string>.AsError(DysonRemoteSessionFacade.SecureDataHostOnlyError))
            : RefreshAfter(_channel.DismissPendingQuestionAsync(row.QuestionGuid, ct));
    }

    public void Dispose()
    {
        _disposed = true;
        _subscription?.Dispose();
        _refreshTimer.Dispose();
    }

    private DysonPendingUserQuestion ToRow(PendingUserQuestionDto dto)
    {
        var secure = string.Equals(dto.Kind, "secureData", StringComparison.Ordinal);
        IReadOnlyList<string> choices = secure
            ? (dto.SecureFields ?? []).Select(f => DysonSecureDataRequest.EncodePendingChoice(new DysonSecureDataField(f.Key, f.Description))).ToList()
            : dto.Choices;
        return new DysonPendingUserQuestion(
            0, _channel.SessionId, dto.TurnId, dto.QuestionId, dto.Message, dto.Question, choices,
            dto.MultiSelect, dto.AllowCustomAnswer, null, null, dto.PostedUtc,
            secure ? DysonPendingUserQuestionKind.SecureData : DysonPendingUserQuestionKind.Question);
    }

    private DysonPendingUserQuestion ToLegacyRow(PendingQuestionDto dto) =>
        new(0, _channel.SessionId, dto.TurnId, dto.Question.Id, dto.Message, dto.Question.Question, dto.Question.Choices,
            dto.Question.MultiSelect, dto.Question.AllowCustomAnswer, null, null, dto.PostedUtc);
}
