namespace DysonHarness;

/// <summary>
/// Debounced, serialized persistence of composer drafts (<c>composer_drafts</c>) for a UI host.
/// <see cref="Update"/> is synchronous and O(1); the write happens <c>debounce</c> after the last keystroke, or
/// right away through <see cref="FlushAsync"/> / <see cref="LoadAsync"/> / <see cref="DisposeAsync"/>.
/// Every pending entry carries the session id captured when the user typed, so a late save for session A can
/// never land under session B. Each repository call is hopped onto the thread pool once (Microsoft.Data.Sqlite
/// "async" calls do synchronous I/O, which must not run on the Blazor circuit). All writes share one
/// <see cref="SemaphoreSlim"/> so a debounced save and a clear for one session cannot reorder.
/// </summary>
public sealed class DysonComposerDraftSaver : IAsyncDisposable
{
    private sealed class Entry(Guid sessionId, string text, long seq)
    {
        public Guid SessionId { get; } = sessionId;
        public string Text { get; } = text;

        /// <summary>Update order; an older entry never overwrites a newer one already written for the session.</summary>
        public long Seq { get; } = seq;

        /// <summary>Set by <see cref="ClearAsync"/> under the gate; a dropped entry is never written.</summary>
        public bool Dropped { get; set; }
    }

    private readonly IDysonComposerDraftRepository _repo;
    private readonly TimeSpan _debounce;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly List<Entry> _detached = [];
    private readonly Dictionary<Guid, long> _lastWritten = [];
    private long _seq;
    private Entry? _pending;
    private CancellationTokenSource? _timer;
    private bool _disposed;

    public DysonComposerDraftSaver(IDysonComposerDraftRepository repo, TimeSpan? debounce = null)
    {
        _repo = repo ?? throw new ArgumentNullException(nameof(repo));
        _debounce = debounce ?? TimeSpan.FromMilliseconds(500);
    }

    /// <summary>
    /// Raised with the error text when a background write (debounce timer or a different-session flush) fails.
    /// May fire on a thread-pool thread. Errors from <see cref="FlushAsync"/> come back as its result instead.
    /// </summary>
    public Action<string>? SaveFailed { get; set; }

    /// <summary>
    /// Remember <paramref name="text"/> as the draft of <paramref name="sessionId"/> and restart the debounce.
    /// A still-pending entry for a different session is written right away under its own id.
    /// </summary>
    public void Update(Guid sessionId, string text)
    {
        if (sessionId == Guid.Empty)
            return;

        Entry? detached = null;
        CancellationTokenSource timer;
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed)
                return;

            if (_pending is { } old && old.SessionId != sessionId)
            {
                detached = old;
                _detached.Add(old);
            }

            _pending = new Entry(sessionId, text ?? "", ++_seq);
            CancelTimerLocked();
            timer = _timer = new CancellationTokenSource();
            // Read under the gate: a pool-thread flush may Cancel+Dispose this source right after the lock.
            token = timer.Token;
        }

        // WaitAsync is reached synchronously, so the detached write queues ahead of any later flush/clear.
        if (detached is not null)
            _ = WriteDetachedAsync(detached);
        _ = DebounceAsync(timer, token);
    }

    /// <summary>Write the pending entry now, if any. Also waits for earlier queued writes.</summary>
    public async Task<VoidResult<string>> FlushAsync()
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            Entry? entry;
            lock (_gate)
            {
                entry = _pending;
                _pending = null;
                CancelTimerLocked();
            }

            return entry is null ? VoidResult<string>.Success : await SaveAsync(entry).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Flush any pending save first (so a switch never loses text), then read the stored draft.</summary>
    public async Task<Result<string, string>> LoadAsync(Guid sessionId)
    {
        // A failed flush is not fatal for the load; it is reported and the caller still gets whatever is stored.
        var flushed = await FlushAsync().ConfigureAwait(false);
        if (flushed.IsError)
            ReportFailure(flushed.Error);

        try
        {
            return await Task.Run(() => _repo.GetAsync(sessionId)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Result<string, string>.AsError($"Failed to load composer draft: {ex.Message}");
        }
    }

    /// <summary>Drop any pending (or queued) save for the session, then delete its stored draft.</summary>
    public async Task<VoidResult<string>> ClearAsync(Guid sessionId)
    {
        lock (_gate)
        {
            if (_pending is { } pending && pending.SessionId == sessionId)
            {
                _pending = null;
                CancelTimerLocked();
            }

            foreach (var entry in _detached)
            {
                if (entry.SessionId == sessionId)
                    entry.Dropped = true;
            }
        }

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() => _repo.ClearAsync(sessionId)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return VoidResult<string>.AsError($"Failed to clear composer draft: {ex.Message}");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            CancelTimerLocked();
        }

        await FlushAsync().ConfigureAwait(false);
    }

    private void CancelTimerLocked()
    {
        _timer?.Cancel();
        _timer?.Dispose();
        _timer = null;
    }

    private async Task DebounceAsync(CancellationTokenSource timer, CancellationToken token)
    {
        try
        {
            await Task.Delay(_debounce, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(_timer, timer))
                return;
        }

        var result = await FlushAsync().ConfigureAwait(false);
        if (result.IsError)
            ReportFailure(result.Error);
    }

    private async Task WriteDetachedAsync(Entry entry)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                _detached.Remove(entry);
                if (entry.Dropped)
                    return;
            }

            var result = await SaveAsync(entry).ConfigureAwait(false);
            if (result.IsError)
                ReportFailure(result.Error);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>One thread-pool hop per repository call. Callers hold <see cref="_writeLock"/>.</summary>
    private async Task<VoidResult<string>> SaveAsync(Entry entry)
    {
        lock (_gate)
        {
            // A detached entry queued behind a flush of a newer entry for the same session must not win.
            if (_lastWritten.TryGetValue(entry.SessionId, out var written) && written > entry.Seq)
                return VoidResult<string>.Success;
            _lastWritten[entry.SessionId] = entry.Seq;
        }

        try
        {
            return await Task.Run(() => _repo.SaveAsync(entry.SessionId, entry.Text)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return VoidResult<string>.AsError($"Failed to save composer draft: {ex.Message}");
        }
    }

    private void ReportFailure(string error)
    {
        try
        {
            SaveFailed?.Invoke(error);
        }
        catch (Exception)
        {
            // A throwing UI callback must not fault a background write.
        }
    }
}
