namespace DysonHarness;

/// <summary>One file streamed in by a paired device, waiting for a <c>SendPromptWithUploads</c> call to claim it.</summary>
/// <param name="FileName">Sanitized leaf name (never a client path).</param>
/// <param name="Path">Absolute path of the staged bytes (outside every work directory).</param>
public sealed record StagedUpload(Guid Id, Guid DeviceId, string FileName, string Path, long Size, DateTime StagedUtc);

/// <summary>
/// Device-bound staging area for phone shares: <c>POST /api/remote/uploads</c> streams here (OS temp dir, never a
/// work directory), the next hub call claims the files and moves them into the composer uploads store.
/// Upload ids are random Guids, single-use, bound to the uploading device and expire after <see cref="Lifetime"/>.
/// A claim whose send failed is <see cref="Release"/>d so the phone can retry with the same ids.
/// </summary>
public sealed class DysonRemoteUploadStaging
{
    public const string TooLarge = "too_large";
    public const string TooMany = "too_many";
    public const string BadName = "bad_name";
    public const string NotFound = "upload_not_found";
    public const string Empty = "empty_file";
    public const string Failed = "upload_failed";
    public const int MaxPerDevice = DysonComposerUploads.MaxPendingFiles;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private const int CopyBufferBytes = 81920;

    private readonly string _root;
    private readonly Func<DateTime> _utcNow;

    // ponytail: one global lock over a plain dictionary, n is at most 8 per paired device. Upgrade to per-device locks if that ever grows.
    private readonly object _gate = new();
    private readonly Dictionary<Guid, StagedUpload> _live = [];
    private readonly Dictionary<Guid, int> _pending = [];

    /// <summary>
    /// Stages under <c>%TEMP%/DysonHarness/remote-uploads/&lt;pid&gt;</c>: every Dyson process of the user (installed exe,
    /// debug UI) owns its own subdirectory, so one never wipes another's files. Sibling directories of dead processes
    /// (or older than a day) are removed.
    /// </summary>
    public DysonRemoteUploadStaging()
        : this(System.IO.Path.Combine(DefaultBase(), Environment.ProcessId.ToString()), null)
    {
        DeleteStaleSiblings(DefaultBase(), Environment.ProcessId);
    }

    private static string DefaultBase() =>
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "DysonHarness", "remote-uploads");

    /// <param name="root">Staging directory used as is; wiped now (files from a previous run are orphans).</param>
    /// <param name="utcNow">Clock for expiry; defaults to <see cref="DateTime.UtcNow"/>.</param>
    public DysonRemoteUploadStaging(string root, Func<DateTime>? utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = root;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a locked leftover is swept as an orphan by the OS temp cleaner.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteStaleSiblings(string baseDir, int ownPid)
    {
        try
        {
            if (!Directory.Exists(baseDir))
                return;
            foreach (var dir in Directory.GetDirectories(baseDir))
            {
                try
                {
                    var name = System.IO.Path.GetFileName(dir);
                    if (int.TryParse(name, out var pid) && pid == ownPid)
                        continue;
                    var stale = Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow - TimeSpan.FromDays(1)
                        || (int.TryParse(name, out pid) && !IsRunning(pid));
                    if (stale)
                        Directory.Delete(dir, recursive: true);
                }
                catch (Exception)
                {
                    // Best-effort sweep of another process's leftovers; never fail the singleton constructor.
                }
            }
        }
        catch (Exception)
        {
            // Same: an unreadable base directory only means nothing is swept.
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Streams <paramref name="body"/> to disk. The size limit is enforced while copying (a declared length is only
    /// an early reject, never trusted). At <see cref="MaxPerDevice"/> live uploads the device's oldest one is evicted
    /// to make room. Errors: <see cref="BadName"/>, <see cref="TooLarge"/>, <see cref="Empty"/>, <see cref="Failed"/>.
    /// </summary>
    public async Task<Result<StagedUpload, string>> StageAsync(
        Guid deviceId,
        string? fileName,
        Stream body,
        long? declaredLength,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (string.IsNullOrWhiteSpace(fileName))
            return Result<StagedUpload, string>.AsError(BadName);
        if (declaredLength > DysonComposerUploads.MaxRawBytes)
            return Result<StagedUpload, string>.AsError(TooLarge);

        lock (_gate)
        {
            SweepLocked();
            // ponytail: evict the oldest instead of refusing: an abandoned share (cancel) otherwise blocks the next share
            // for 15 min. Claimed (in-flight) uploads are not in _live, so a running send is never evicted.
            while (_pending.GetValueOrDefault(deviceId) + _live.Values.Count(u => u.DeviceId == deviceId) >= MaxPerDevice)
            {
                var oldest = _live.Values.Where(u => u.DeviceId == deviceId).OrderBy(u => u.StagedUtc).FirstOrDefault();
                if (oldest is null)
                    break; // only in-flight stagings remain; bounded by the upload rate limiter
                _live.Remove(oldest.Id);
                TryDelete(oldest.Path);
            }

            _pending[deviceId] = _pending.GetValueOrDefault(deviceId) + 1;
        }

        var id = Guid.NewGuid();
        var path = System.IO.Path.Combine(_root, id.ToString("N") + ".bin");
        var stored = false;
        try
        {
            Directory.CreateDirectory(_root);
            long size = 0;
            await using (var file = new FileStream(
                path, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferBytes, FileOptions.Asynchronous))
            {
                var buffer = new byte[CopyBufferBytes];
                int read;
                while ((read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    size += read;
                    if (size > DysonComposerUploads.MaxRawBytes)
                        return Result<StagedUpload, string>.AsError(TooLarge);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }

            if (size == 0)
                return Result<StagedUpload, string>.AsError(Empty);

            // Only the sanitized leaf name is kept; the client never chooses a path.
            var staged = new StagedUpload(
                id, deviceId, DysonComposerUploads.SanitizeFileName(fileName), path, size, _utcNow());
            lock (_gate)
            {
                _live[id] = staged;
                stored = true;
            }

            return Result<StagedUpload, string>.AsValue(staged);
        }
        catch (IOException)
        {
            return Result<StagedUpload, string>.AsError(Failed);
        }
        catch (UnauthorizedAccessException)
        {
            return Result<StagedUpload, string>.AsError(Failed);
        }
        finally
        {
            lock (_gate)
            {
                var left = _pending.GetValueOrDefault(deviceId) - 1;
                if (left > 0)
                    _pending[deviceId] = left;
                else
                    _pending.Remove(deviceId);
            }

            if (!stored)
                TryDelete(path);
        }
    }

    /// <summary>
    /// All-or-nothing: every id must be live (unexpired), unique and owned by <paramref name="deviceId"/>, else
    /// <see cref="NotFound"/> and nothing is claimed. Claimed entries leave the map; the caller owns their files
    /// and must <see cref="Delete"/> them after a successful send or <see cref="Release"/> them after a failed one.
    /// </summary>
    public Result<IReadOnlyList<StagedUpload>, string> Claim(Guid deviceId, IReadOnlyList<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        lock (_gate)
        {
            SweepLocked();
            var claimed = new List<StagedUpload>(ids.Count);
            var seen = new HashSet<Guid>();
            foreach (var id in ids)
            {
                if (!seen.Add(id) || !_live.TryGetValue(id, out var upload) || upload.DeviceId != deviceId)
                    return Result<IReadOnlyList<StagedUpload>, string>.AsError(NotFound);
                claimed.Add(upload);
            }

            foreach (var upload in claimed)
                _live.Remove(upload.Id);
            return Result<IReadOnlyList<StagedUpload>, string>.AsValue(claimed);
        }
    }

    /// <summary>
    /// Puts claimed uploads back (a failed send, so the phone can retry with the same ids). They keep their original
    /// <see cref="StagedUpload.StagedUtc"/>, so expiry still applies.
    /// </summary>
    public void Release(IReadOnlyList<StagedUpload> uploads)
    {
        ArgumentNullException.ThrowIfNull(uploads);
        lock (_gate)
        {
            foreach (var upload in uploads)
                _live[upload.Id] = upload;
        }
    }

    /// <summary>Deletes the staged bytes of a claimed upload (a missing file is fine).</summary>
    public void Delete(StagedUpload upload)
    {
        ArgumentNullException.ThrowIfNull(upload);
        TryDelete(upload.Path);
    }

    // ponytail: lazy sweep on every Stage/Claim, no timer. Expired files linger until the next call or restart (the dir
    // is wiped on construction). Upgrade to a timer if staging ever grows.
    private void SweepLocked()
    {
        var cutoff = _utcNow() - Lifetime;
        foreach (var upload in _live.Values.Where(u => u.StagedUtc <= cutoff).ToList())
        {
            _live.Remove(upload.Id);
            TryDelete(upload.Path);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
