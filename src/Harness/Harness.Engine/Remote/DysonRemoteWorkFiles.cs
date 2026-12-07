using System.Security.Cryptography;
using System.Text;
using ImageMagick;
using Microsoft.Extensions.DependencyInjection;

namespace DysonHarness;

public enum DysonRemoteMediaKind { File, Image, NotModified }

/// <summary>A resolved media request (C32). <see cref="Path"/> is set for <see cref="DysonRemoteMediaKind.File"/>, <see cref="Bytes"/> for <see cref="DysonRemoteMediaKind.Image"/>.</summary>
public sealed record DysonRemoteMedia(
    DysonRemoteMediaKind Kind,
    string ContentType,
    string Etag,
    DateTimeOffset LastModified,
    string? Path = null,
    byte[]? Bytes = null);

/// <summary>Why a media request failed; the controller maps it to 404 / 413 / 422 / 503.</summary>
public enum DysonRemoteMediaError { NotFound, TooLarge, Unprocessable, Busy }

/// <summary>
/// Remote (phone) reads of a work directory (C29 to C32): scratch files, one file as a viewer DTO, folder listings, and the media
/// bytes behind a media token. Containment is the desktop's (<see cref="DysonOpenFolder"/>: real paths, links resolved), and the
/// controller / hub only map results to HTTP / <c>HubException</c>.
/// </summary>
public sealed class DysonRemoteWorkFiles
{
    public const string UnknownWorkDirectoryError = "unknown_work_directory";
    public const string UnknownScratchError = "unknown_scratch";
    public const string InvalidPathError = "invalid_path";
    public const string FileNotFoundError = "file_not_found";
    public const int MaxTextBytes = 256 * 1024;
    public const string EtagVersion = "r1-";

    private static readonly Dictionary<string, (string Kind, string Type)> KnownMedia = new(StringComparer.OrdinalIgnoreCase)
    {
        [".avi"] = ("video", "video/x-msvideo"),
        [".wmv"] = ("video", "video/x-ms-wmv"),
        [".flv"] = ("video", "video/x-flv"),
        [".mpg"] = ("video", "video/mpeg"),
        [".mpeg"] = ("video", "video/mpeg"),
        [".wma"] = ("audio", "audio/x-ms-wma"),
    };

    // ponytail: read once; heic/heif only counts when this Magick build decodes it natively (no extra native library).
    private static readonly Lazy<bool> HeicReadable = new(() =>
        MagickNET.SupportedFormats.Any(f => f.Format == MagickFormat.Heic && f.SupportsReading));

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SemaphoreSlim _slots;
    private readonly TimeSpan _waitTimeout;
    private readonly TimeSpan _renderTimeout;
    private readonly Func<string, CancellationToken, Result<DysonImageCompress.CompressedImage, string>> _render;

    /// <param name="render">Test seam for the image rendition (default <see cref="DysonImageCompress.ToDisplayRendition"/>).</param>
    public DysonRemoteWorkFiles(
        IServiceScopeFactory scopeFactory,
        DysonRemoteMediaTokens? tokens = null,
        int renditionSlots = 2,
        TimeSpan? waitTimeout = null,
        TimeSpan? renderTimeout = null,
        Func<string, CancellationToken, Result<DysonImageCompress.CompressedImage, string>>? render = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        Tokens = tokens ?? new DysonRemoteMediaTokens();
        _slots = new SemaphoreSlim(renditionSlots);
        _waitTimeout = waitTimeout ?? TimeSpan.FromSeconds(10);
        _renderTimeout = renderTimeout ?? TimeSpan.FromSeconds(20);
        _render = render ?? ((path, ct) => DysonImageCompress.ToDisplayRendition(path, ct: ct));
    }

    public DysonRemoteMediaTokens Tokens { get; }

    // ---- C29 -------------------------------------------------------------------------------

    public async Task<Result<ScratchFileDto, string>> GetScratchFileAsync(
        Guid workDirectoryId,
        long scratchId,
        CancellationToken cancellationToken = default)
    {
        var root = await WorkRootAsync(workDirectoryId, cancellationToken).ConfigureAwait(false);
        if (root.IsError)
            return Result<ScratchFileDto, string>.AsError(root.Error);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IDysonMetaScratchFileRepository>();
        var loaded = await repo.GetAsync(scratchId, workDirectoryId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
        {
            return Result<ScratchFileDto, string>.AsError(
                loaded.Error.Contains("not found", StringComparison.OrdinalIgnoreCase) ? UnknownScratchError : loaded.Error);
        }

        var f = loaded.Value;
        return Result<ScratchFileDto, string>.AsValue(new ScratchFileDto(f.Id, f.Title, f.Content ?? "", Utc(f.UpdatedUtc)));
    }

    // ---- C30 -------------------------------------------------------------------------------

    public async Task<Result<WorkFileDto, string>> GetWorkFileAsync(
        Guid deviceId,
        Guid workDirectoryId,
        string? relativePath,
        CancellationToken cancellationToken = default)
    {
        var root = await WorkRootAsync(workDirectoryId, cancellationToken).ConfigureAwait(false);
        if (root.IsError)
            return Result<WorkFileDto, string>.AsError(root.Error);

        var rel = Normalize(relativePath);
        if (rel.IsError)
            return Result<WorkFileDto, string>.AsError(rel.Error);

        // File IO and Magick header reads: never on the caller's (circuit / hub) thread.
        return await Task.Run(
            async () =>
            {
                var file = ResolveFile(root.Value, rel.Value);
                return file.IsError
                    ? Result<WorkFileDto, string>.AsError(file.Error)
                    : await DescribeAsync(file.Value, deviceId, workDirectoryId, rel.Value, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<WorkFileDto, string>> DescribeAsync(
        FileInfo file,
        Guid deviceId,
        Guid workDirectoryId,
        string rel,
        CancellationToken ct)
    {
        var name = file.Name;
        var size = file.Length;
        var modified = Utc(file.LastWriteTimeUtc);
        WorkFileDto Plain(string kind, string? contentType) => new(rel, name, kind, contentType, size, modified);

        if (DysonZipArchives.IsZipPath(name))
            return Ok(Plain("zip", "application/zip"));

        if (MediaTypeOf(name) is { } media)
        {
            return Ok(Plain(media.Kind, media.Type) with { MediaToken = Tokens.Mint(deviceId, workDirectoryId, rel, media.Kind) });
        }

        if (string.Equals(file.Extension, ".pdf", StringComparison.OrdinalIgnoreCase))
            return Ok(Plain("pdf", "application/pdf"));

        if (ImageTypeOf(name) is { } imageType)
        {
            var dims = ReadHeader(file);
            if (size > DysonImageCompress.MaxSourceBytes
                || (dims is { } d && DysonImageCompress.ExceedsCaps(d.Width, d.Height)))
            {
                return Ok(Plain("tooLarge", imageType));
            }

            return Ok(Plain("image", imageType) with
            {
                MediaToken = Tokens.Mint(deviceId, workDirectoryId, rel, "image"),
                Etag = EtagOf(file),
                Width = dims is { } w ? (int)w.Width : null,
                Height = dims is { } h ? (int)h.Height : null,
            });
        }

        var route = await DysonFileRouting.ClassifyFileAsync(file.FullName, ct).ConfigureAwait(false);
        if (route.IsError)
            return Result<WorkFileDto, string>.AsError(FileNotFoundError);
        if (route.Value is DysonFileOpenRoute.OsDefault or DysonFileOpenRoute.Reveal)
            return Ok(Plain("binary", "application/octet-stream"));

        var markdown = file.Extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
            || file.Extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase);
        try
        {
            var (text, truncated) = ReadText(file.FullName);
            return Ok(Plain(markdown ? "markdown" : "text", markdown ? "text/markdown" : "text/plain") with
            {
                Text = text,
                TextTruncated = truncated,
                LineCount = CountLines(text),
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<WorkFileDto, string>.AsError(FileNotFoundError);
        }
    }

    private static Result<WorkFileDto, string> Ok(WorkFileDto dto) => Result<WorkFileDto, string>.AsValue(dto);

    /// <summary>First <see cref="MaxTextBytes"/> of the file as text; cut on a char boundary. UTF-8 (BOM skipped), or UTF-16 with a BOM.</summary>
    internal static (string Text, bool Truncated) ReadText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[MaxTextBytes];
        var n = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var truncated = n == buffer.Length && stream.ReadByte() >= 0;

        if (n >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF)))
        {
            var le = buffer[0] == 0xFF;
            var even = n & ~1;
            return ((le ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(buffer, 2, even - 2), truncated);
        }

        var start = n >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF ? 3 : 0;
        var end = truncated ? Utf8Boundary(buffer, n) : n;
        return (Encoding.UTF8.GetString(buffer, start, end - start), truncated);
    }

    // Drops an incomplete trailing UTF-8 sequence so the cut never splits a character.
    private static int Utf8Boundary(byte[] b, int n)
    {
        var i = n;
        var back = 0;
        while (i > 0 && back < 3 && (b[i - 1] & 0xC0) == 0x80)
        {
            i--;
            back++;
        }

        if (i == 0)
            return n;

        var lead = b[i - 1];
        var need = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : lead >= 0xC0 ? 2 : 1;
        return n - (i - 1) < need ? i - 1 : n;
    }

    private static int CountLines(string text)
    {
        if (text.Length == 0)
            return 0;

        var lines = 0;
        foreach (var c in text)
        {
            if (c == '\n')
                lines++;
        }

        return text[^1] == '\n' ? lines : lines + 1;
    }

    private static (uint Width, uint Height)? ReadHeader(FileInfo file)
    {
        try
        {
            var info = new MagickImageInfo(file.FullName);
            return (info.Width, info.Height);
        }
        catch (MagickResourceLimitErrorException)
        {
            // The process-wide Magick limits refused the header itself: far over the caps.
            return (uint.MaxValue, uint.MaxValue);
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---- C31 -------------------------------------------------------------------------------

    public async Task<Result<WorkDirectoryListingDto, string>> ListWorkDirectoryEntriesAsync(
        Guid workDirectoryId,
        string? relativePath,
        CancellationToken cancellationToken = default)
    {
        var root = await WorkRootAsync(workDirectoryId, cancellationToken).ConfigureAwait(false);
        if (root.IsError)
            return Result<WorkDirectoryListingDto, string>.AsError(root.Error);

        var listed = await DysonA2uiDirectoryView.LoadAsync(relativePath, root.Value, cancellationToken).ConfigureAwait(false);
        if (listed.IsError)
        {
            return Result<WorkDirectoryListingDto, string>.AsError(
                listed.Error.Contains("escapes", StringComparison.OrdinalIgnoreCase) ? InvalidPathError : FileNotFoundError);
        }

        var l = listed.Value;
        // A link leaving the work root is never listed.
        var entries = l.Entries
            .Where(e => !e.Blocked)
            .Select(e => new WorkDirectoryEntryDto(
                e.Name,
                e.RelativePath,
                e.IsDirectory,
                e.IsDirectory ? null : e.Size,
                Utc(e.ModifiedUtc)))
            .ToList();
        return Result<WorkDirectoryListingDto, string>.AsValue(
            new WorkDirectoryListingDto(l.RelativePath, l.ParentRelativePath, entries, l.Truncated));
    }

    // ---- C32 -------------------------------------------------------------------------------

    /// <summary>
    /// Resolves a media token for <paramref name="deviceId"/>. Audio / video: the real path to stream. Image: the recompressed bytes
    /// (every time, no cache), or <see cref="DysonRemoteMediaKind.NotModified"/> without decoding when <paramref name="ifNoneMatch"/> matches.
    /// </summary>
    public async Task<Result<DysonRemoteMedia, DysonRemoteMediaError>> OpenMediaAsync(
        string? token,
        Guid deviceId,
        string? ifNoneMatch,
        CancellationToken cancellationToken = default)
    {
        if (!Tokens.TryGet(token, deviceId, out var entry))
            return Fail(DysonRemoteMediaError.NotFound);

        var root = await WorkRootAsync(entry.WorkDirectoryId, cancellationToken).ConfigureAwait(false);
        if (root.IsError)
            return Fail(DysonRemoteMediaError.NotFound);

        var file = await Task.Run(() => ResolveFile(root.Value, entry.RelativePath), cancellationToken).ConfigureAwait(false);
        if (file.IsError)
            return Fail(DysonRemoteMediaError.NotFound);

        var info = file.Value;
        var etag = EtagOf(info);
        var modified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        if (entry.Kind != "image")
        {
            var type = MediaTypeOf(info.Name)?.Type ?? "application/octet-stream";
            return Result<DysonRemoteMedia, DysonRemoteMediaError>.AsValue(
                new DysonRemoteMedia(DysonRemoteMediaKind.File, type, etag, modified, Path: info.FullName));
        }

        if (EtagMatches(ifNoneMatch, etag))
        {
            return Result<DysonRemoteMedia, DysonRemoteMediaError>.AsValue(
                new DysonRemoteMedia(DysonRemoteMediaKind.NotModified, "", etag, modified));
        }

        return await RenderAsync(info, etag, modified, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<DysonRemoteMedia, DysonRemoteMediaError>> RenderAsync(
        FileInfo info,
        string etag,
        DateTimeOffset modified,
        CancellationToken cancellationToken)
    {
        var acquired = false;
        try
        {
            acquired = await _slots.WaitAsync(_waitTimeout, cancellationToken).ConfigureAwait(false);
            if (!acquired)
                return Fail(DysonRemoteMediaError.Busy);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(_renderTimeout);
            var ct = linked.Token;
            var path = info.FullName;
            var rendered = await Task.Run(() => _render(path, ct), ct).ConfigureAwait(false);
            if (rendered.IsError)
            {
                return Fail(rendered.Error == DysonImageCompress.TooLargeError
                    ? DysonRemoteMediaError.TooLarge
                    : DysonRemoteMediaError.Unprocessable);
            }

            return Result<DysonRemoteMedia, DysonRemoteMediaError>.AsValue(new DysonRemoteMedia(
                DysonRemoteMediaKind.Image, rendered.Value.MimeType, etag, modified, Bytes: rendered.Value.Bytes));
        }
        catch (OperationCanceledException)
        {
            // The 20 s timeout (or a gone client): the phone retries after Retry-After.
            return Fail(DysonRemoteMediaError.Busy);
        }
        finally
        {
            if (acquired)
                _slots.Release();
        }
    }

    private static Result<DysonRemoteMedia, DysonRemoteMediaError> Fail(DysonRemoteMediaError error) =>
        Result<DysonRemoteMedia, DysonRemoteMediaError>.AsError(error);

    /// <summary>True when an <c>If-None-Match</c> header (a list, quoted, maybe weak, or <c>*</c>) names <paramref name="etag"/>.</summary>
    internal static bool EtagMatches(string? header, string etag)
    {
        if (string.IsNullOrWhiteSpace(header))
            return false;

        foreach (var part in header.Split(','))
        {
            var v = part.Trim();
            if (v == "*")
                return true;
            if (v.StartsWith("W/", StringComparison.Ordinal))
                v = v[2..];
            if (v.Trim('"') == etag)
                return true;
        }

        return false;
    }

    /// <summary><c>"r1-" + hex(SHA-256(realPath|size|mtimeUtcTicks))[0..32]</c>; <c>r1</c> is the rendition version.</summary>
    internal static string EtagOf(FileInfo file) =>
        EtagVersion + Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")))[..32];

    // ---- Shared ----------------------------------------------------------------------------

    private async Task<Result<string, string>> WorkRootAsync(Guid workDirectoryId, CancellationToken cancellationToken)
    {
        if (workDirectoryId == Guid.Empty)
            return Result<string, string>.AsError(UnknownWorkDirectoryError);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IDysonWorkDirectoryRepository>();
        var loaded = await repo.GetAsync(workDirectoryId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
        {
            return Result<string, string>.AsError(
                loaded.Error.Contains("not found", StringComparison.OrdinalIgnoreCase) ? UnknownWorkDirectoryError : loaded.Error);
        }

        return Result<string, string>.AsValue(loaded.Value.AbsolutePath);
    }

    /// <summary>The <c>open_file:</c> lexical rules (one rule set: <see cref="DysonBuiltInConversationActions.Classify"/>), then "/" separators without "." segments.</summary>
    internal static Result<string, string> Normalize(string? relativePath)
    {
        var raw = relativePath?.Trim() ?? "";
        if (DysonBuiltInConversationActions.Classify(DysonBuiltInConversationActions.OpenFilePrefix + raw) is not { Legal: true })
            return Result<string, string>.AsError(InvalidPathError);

        var segments = raw.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".").ToArray();
        return segments.Length == 0
            ? Result<string, string>.AsError(InvalidPathError)
            : Result<string, string>.AsValue(string.Join('/', segments));
    }

    /// <summary>
    /// The real file under the real work root: the parent folder through <see cref="DysonOpenFolder.ResolveReal"/>, and a link as the
    /// file itself resolved too. Escapes are <see cref="InvalidPathError"/>; anything missing or unresolvable is <see cref="FileNotFoundError"/>. Does IO.
    /// </summary>
    internal static Result<FileInfo, string> ResolveFile(string workRoot, string normalizedRelative)
    {
        var slash = normalizedRelative.LastIndexOf('/');
        var parent = slash < 0 ? "" : normalizedRelative[..slash];
        var name = normalizedRelative[(slash + 1)..];
        // A drive-relative leaf ("sub/C:x.txt") is rooted for Path.Combine and would leave the work root.
        if (name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.IsPathRooted(name))
            return Result<FileInfo, string>.AsError(InvalidPathError);

        var real = DysonOpenFolder.ResolveReal(parent, workRoot, forLaunch: false);
        if (real.IsError)
        {
            return Result<FileInfo, string>.AsError(
                real.Error.Contains("escapes", StringComparison.OrdinalIgnoreCase) ? InvalidPathError : FileNotFoundError);
        }

        try
        {
            var info = new FileInfo(Path.Combine(real.Value, name));
            if (!DysonOpenFolder.IsUnder(real.Value, info.FullName))
                return Result<FileInfo, string>.AsError(InvalidPathError);
            if (!info.Exists)
                return Result<FileInfo, string>.AsError(FileNotFoundError);

            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null)
                    return Result<FileInfo, string>.AsError(FileNotFoundError);

                var realTarget = DysonOpenFolder.RealPath(target.FullName);
                var realRoot = DysonOpenFolder.RealPath(Path.GetFullPath(workRoot.Trim()));
                if (!DysonOpenFolder.IsUnder(realRoot, realTarget))
                    return Result<FileInfo, string>.AsError(InvalidPathError);

                info = new FileInfo(realTarget);
                if (!info.Exists)
                    return Result<FileInfo, string>.AsError(FileNotFoundError);
            }

            return Result<FileInfo, string>.AsValue(info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Result<FileInfo, string>.AsError(FileNotFoundError);
        }
    }

    /// <summary>Audio / video kind and MIME type: the desktop player extensions plus the known (phone cannot play) avi, wmv, flv, mpg, mpeg, wma.</summary>
    internal static (string Kind, string Type)? MediaTypeOf(string name)
    {
        if (DysonAudioFiles.ContentTypeFor(name) is { } audio)
            return ("audio", audio);
        if (DysonVideoFiles.ContentTypeFor(name) is { } video)
            return ("video", video);
        return KnownMedia.TryGetValue(Path.GetExtension(name), out var known) ? known : null;
    }

    private static string? ImageTypeOf(string name)
    {
        if (DysonComposerUploads.LooksLikeImage(null, name))
            return DysonComposerUploads.ImageContentTypeFromFileName(name);

        var ext = Path.GetExtension(name);
        return HeicReadable.Value
            && (ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) || ext.Equals(".heif", StringComparison.OrdinalIgnoreCase))
            ? "image/heic"
            : null;
    }

    private static DateTime Utc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
