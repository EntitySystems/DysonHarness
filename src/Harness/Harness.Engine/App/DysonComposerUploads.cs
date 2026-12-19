using System.Text;

namespace DysonHarness;

/// <summary>
/// Writes composer-pasted/dropped files and compressed images under <c>.dyson/composer-uploads</c>
/// and returns a workspace-relative path for <c>AppendPathsToLastUser</c>.
/// </summary>
public static class DysonComposerUploads
{
    public const string RelativeDirectory = ".dyson/composer-uploads";
    public const int MaxPendingFiles = 8;
    public const int MaxRawBytes = DysonUserImageFactory.MaxRawBytes;

    /// <summary>
    /// A text paste that would leave the composer longer than this (UTF-16 units) is saved as a
    /// <c>.txt</c> upload instead of being inserted. Same cap as a remote/mobile prompt; the local
    /// composers had none.
    /// </summary>
    public const int MaxInlinePasteChars = DysonRemoteSessionFacade.MaxPromptLength;

    /// <summary>
    /// Second long-paste test: the box value as the UTF-8 JSON string <c>oninput</c> sends. The Blazor hub drops a
    /// message over 32 KB (default <c>MaximumReceiveMessageSize</c>), and CJK text reaches that well under
    /// <see cref="MaxInlinePasteChars"/>; 28 KB leaves room for the event envelope.
    /// </summary>
    public const int MaxInlinePasteBytes = 28 * 1024;

    /// <summary>Name theme.js gives the long-paste <c>File</c>; the composer renames it with <see cref="PastedTextFileName"/>.</summary>
    public const string PastedTextMarkerName = "__dyson-long-paste__.txt";

    /// <summary>Third argument of <c>dysonComposer.attachFileCapture</c> (theme.js): the long-paste caps and marker name.</summary>
    public static object PasteCaptureOptions { get; } =
        new { maxPasteChars = MaxInlinePasteChars, maxPasteBytes = MaxInlinePasteBytes, pasteFileName = PastedTextMarkerName };

    /// <summary>True for the file theme.js built from a long text paste.</summary>
    public static bool IsPastedTextMarker(string? fileName) =>
        string.Equals(fileName, PastedTextMarkerName, StringComparison.Ordinal);

    /// <summary><c>pasted-text-yyyyMMdd-HHmmss.txt</c>; same-second pastes get the upload dedupe suffix.</summary>
    public static string PastedTextFileName(DateTime now) =>
        $"pasted-text-{now:yyyyMMdd-HHmmss}.txt";

    /// <summary>Composer note after a long paste became an attachment.</summary>
    public static string PastedTextSavedNote(string fileName) =>
        $"Long paste saved as {fileName}";

    /// <summary>Error for a long paste that could not be saved; the paste was never inserted, so it is still on the clipboard.</summary>
    public static string PastedTextSaveFailed(string error) =>
        $"Could not save the long paste as a file: {error} The text is still on your clipboard.";

    /// <summary>
    /// True when <paramref name="contentType"/> is <c>image/*</c>, or when MIME is empty and
    /// <paramref name="fileName"/> has a common image extension (clipboard/drop often omit type).
    /// </summary>
    public static bool LooksLikeImage(string? contentType, string? fileName)
    {
        if (contentType is { Length: > 0 } mime
            && !string.IsNullOrWhiteSpace(mime))
            return mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

        var ext = Path.GetExtension(fileName);
        return string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".gif", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".webp", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".bmp", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".tif", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".tiff", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".ico", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <c>image/*</c> content type from a common image extension; otherwise <c>application/octet-stream</c>.
    /// </summary>
    public static string ImageContentTypeFromFileName(string? fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase))
            return "image/png";
        if (string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase))
            return "image/jpeg";
        if (string.Equals(ext, ".gif", StringComparison.OrdinalIgnoreCase))
            return "image/gif";
        if (string.Equals(ext, ".webp", StringComparison.OrdinalIgnoreCase))
            return "image/webp";
        if (string.Equals(ext, ".bmp", StringComparison.OrdinalIgnoreCase))
            return "image/bmp";
        if (string.Equals(ext, ".tif", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".tiff", StringComparison.OrdinalIgnoreCase))
            return "image/tiff";
        if (string.Equals(ext, ".ico", StringComparison.OrdinalIgnoreCase))
            return "image/x-icon";
        return "application/octet-stream";
    }

    /// <summary>
    /// True when <paramref name="relativePath"/> is exactly <see cref="RelativeDirectory"/>
    /// (slash-normalized, trailing slash ignored).
    /// </summary>
    public static bool IsComposerUploadsDirectory(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        var normalized = relativePath.Trim().Replace('\\', '/').TrimEnd('/');
        return string.Equals(normalized, RelativeDirectory, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when <paramref name="relativePath"/> is <see cref="RelativeDirectory"/> or a child of it.
    /// </summary>
    public static bool IsUnderComposerUploads(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        var normalized = relativePath.Trim().Replace('\\', '/');
        if (string.Equals(normalized, RelativeDirectory, StringComparison.OrdinalIgnoreCase))
            return true;

        var prefix = RelativeDirectory + "/";
        return normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Path block for <see cref="DysonAgentTurn.HiddenInstruction"/>.
    /// Same lines as OpenAiCompatibleAgentSession.AppendPathsToLastUser.
    /// Round 0 skips a second append when this block is already in the user text.
    /// </summary>
    public static string FormatAttachedPaths(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var sb = new StringBuilder();
        sb.AppendLine("Attached paths:");
        foreach (var path in paths)
            sb.AppendLine($"- {path}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Ensures the upload dir exists, writes <paramref name="bytes"/> under a sanitized unique name,
    /// and returns the workspace-relative path (forward slashes).
    /// </summary>
    public static async Task<Result<string, string>> WriteAsync(
        IDysonWorkspaceFileSystem fs,
        string? fileName,
        byte[] bytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(bytes);

        if (bytes.Length == 0)
            return Result<string, string>.AsError("File is empty.");
        if (bytes.Length > MaxRawBytes)
            return Result<string, string>.AsError("File is too large (max 25 MB).");

        var ensureDir = await fs.CreateDirectoryAsync(RelativeDirectory, cancellationToken)
            .ConfigureAwait(false);
        if (ensureDir.IsError)
            return Result<string, string>.AsError(ensureDir.Error);

        var relative = await AllocateRelativePathAsync(fs, fileName, cancellationToken)
            .ConfigureAwait(false);
        var written = await fs.WriteAllBytesAsync(relative, bytes, cancellationToken)
            .ConfigureAwait(false);
        if (written.IsError)
            return Result<string, string>.AsError(written.Error);

        return Result<string, string>.AsValue(relative);
    }

    /// <summary>
    /// Deletes all files and subdirectories under <see cref="RelativeDirectory"/>, keeping the folder.
    /// Creates the directory if missing. Returns the number of direct children removed.
    /// </summary>
    public static async Task<Result<int, string>> ClearAllAsync(
        IDysonWorkspaceFileSystem fs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fs);

        var exists = await fs.DirectoryExistsAsync(RelativeDirectory, cancellationToken)
            .ConfigureAwait(false);
        if (exists.IsError)
            return Result<int, string>.AsError(exists.Error);

        if (!exists.Value)
        {
            var created = await fs.CreateDirectoryAsync(RelativeDirectory, cancellationToken)
                .ConfigureAwait(false);
            if (created.IsError)
                return Result<int, string>.AsError(created.Error);
            return Result<int, string>.AsValue(0);
        }

        var entries = await fs.EnumerateEntriesAsync(RelativeDirectory, cancellationToken)
            .ConfigureAwait(false);
        if (entries.IsError)
            return Result<int, string>.AsError(entries.Error);

        var deleted = 0;
        foreach (var entry in entries.Value)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            var child = $"{RelativeDirectory}/{entry.Name}";
            var removed = entry.IsDirectory
                ? await fs.DeleteDirectoryAsync(child, recursive: true, cancellationToken)
                    .ConfigureAwait(false)
                : await fs.DeleteFileAsync(child, cancellationToken)
                    .ConfigureAwait(false);
            if (removed.IsError)
                return Result<int, string>.AsError(removed.Error);

            deleted++;
        }

        return Result<int, string>.AsValue(deleted);
    }

    private static async Task<string> AllocateRelativePathAsync(
        IDysonWorkspaceFileSystem fs,
        string? fileName,
        CancellationToken cancellationToken)
    {
        var safeName = SanitizeFileName(fileName);
        var relative = $"{RelativeDirectory}/{safeName}";
        var exists = await fs.FileExistsAsync(relative, cancellationToken).ConfigureAwait(false);
        if (exists.IsError || !exists.Value)
            return relative;

        var stem = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);
        for (var i = 1; i < 10_000; i++)
        {
            relative = $"{RelativeDirectory}/{stem}-{i}{ext}";
            exists = await fs.FileExistsAsync(relative, cancellationToken).ConfigureAwait(false);
            if (exists.IsError || !exists.Value)
                return relative;
        }

        // ponytail: absurd collision ceiling; GUID suffix if somehow exhausted.
        return $"{RelativeDirectory}/{stem}-{Guid.NewGuid():N}{ext}";
    }

    internal static string SanitizeFileName(string? fileName)
    {
        var trimmed = string.IsNullOrWhiteSpace(fileName) ? "file" : Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(trimmed))
            trimmed = "file";

        var stem = Path.GetFileNameWithoutExtension(trimmed);
        var ext = Path.GetExtension(trimmed);
        if (string.IsNullOrWhiteSpace(stem))
            stem = "file";

        foreach (var c in Path.GetInvalidFileNameChars())
            stem = stem.Replace(c, '_');

        if (stem.Length > 80)
            stem = stem[..80];

        if (!string.IsNullOrEmpty(ext))
        {
            foreach (var c in Path.GetInvalidFileNameChars())
                ext = ext.Replace(c, '_');
            if (ext.Length > 32)
                ext = ext[..32];
        }

        return stem + ext;
    }
}
