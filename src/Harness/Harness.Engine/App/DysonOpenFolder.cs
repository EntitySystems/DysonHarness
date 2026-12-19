namespace DysonHarness;

/// <summary>
/// Click-time half of the <c>open_folder:{path}</c> built-in action. The key was already vetted lexically
/// (<see cref="DysonBuiltInConversationActions"/>: relative, no <c>..</c>); here the folder must exist, must not be
/// a file, and its real path (symlinks / junctions resolved on every segment) must still sit under the real work root.
/// Only then is it handed to the launcher (<see cref="DysonOsLauncher.OpenFolderAsync"/> by default: argument list, no shell).
/// </summary>
public static class DysonOpenFolder
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <param name="relativePath">Work-relative folder; "" or "." is the work root.</param>
    /// <param name="launch">Launcher seam (tests pass a recorder). Null uses the OS launcher.</param>
    public static async Task<VoidResult<string>> OpenAsync(
        string? relativePath,
        string? workRoot,
        Func<string, Task<VoidResult<string>>>? launch = null,
        CancellationToken cancellationToken = default)
    {
        var resolved = await Task.Run(() => ResolveReal(relativePath, workRoot), cancellationToken).ConfigureAwait(false);
        if (resolved.IsError)
            return VoidResult<string>.AsError(resolved.Error);

        return await (launch ?? DysonOsLauncher.OpenFolderAsync)(resolved.Value).ConfigureAwait(false);
    }

    /// <summary>The real absolute folder path, or the reason nothing may be opened. Does IO: call off the circuit.</summary>
    /// <param name="forLaunch">False for browsing (DirectoryView): a macOS bundle folder is listed, not refused. <see cref="OpenAsync"/> always launches with true.</param>
    public static Result<string, string> ResolveReal(string? relativePath, string? workRoot, bool forLaunch = true)
    {
        if (string.IsNullOrWhiteSpace(workRoot))
            return Result<string, string>.AsError("Work directory is required.");

        var relative = relativePath?.Trim() ?? "";
        if (DysonBuiltInConversationActions.EscapesWorkDirectory(relative))
            return Result<string, string>.AsError($"Path escapes work directory: {relative}");

        try
        {
            var root = Path.GetFullPath(workRoot.Trim());
            var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

            if (File.Exists(full))
                return Result<string, string>.AsError($"Not a folder: {Display(relative)}");
            if (!Directory.Exists(full))
                return Result<string, string>.AsError($"Folder not found: {Display(relative)}");

            var realRoot = RealPath(root);
            var realFull = RealPath(full);
            if (!IsUnder(realRoot, realFull))
                return Result<string, string>.AsError($"Path escapes work directory: {Display(relative)}");
            // macOS `open <dir>` runs a bundle (Foo.app) instead of showing it, so a bundle folder is never handed over.
            return forLaunch && OperatingSystem.IsMacOS() && (IsBundleName(Path.GetFileName(full)) || IsBundleName(Path.GetFileName(realFull)))
                ? Result<string, string>.AsError($"Not opened: {Display(relative)} is an application bundle.")
                : Result<string, string>.AsValue(realFull);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Includes "untrusted mount point" on Windows hosts that refuse to resolve a link: fail closed.
            return Result<string, string>.AsError($"Cannot open folder {Display(relative)} (a link on its path or the work root could not be resolved safely): {ex.Message}");
        }
    }

    private static readonly string[] BundleExtensions = [".app", ".workflow", ".saver", ".prefpane", ".action", ".scptd"];

    /// <summary>True for a macOS bundle directory name that <c>open</c> would launch.</summary>
    public static bool IsBundleName(string? name) =>
        BundleExtensions.Contains(Path.GetExtension(name ?? ""), StringComparer.OrdinalIgnoreCase);

    private static string Display(string relative) => relative.Length == 0 ? "." : relative;

    /// <summary>Resolves a link on every segment (a junction in the middle of the path counts, not just the last one).</summary>
    internal static string RealPath(string full, int depth = 0)
    {
        // A link target can itself pass through links, so resolve it again; 16 hops is far past any real chain.
        if (depth > 16)
            throw new IOException("Too many symbolic links.");

        var current = Path.GetPathRoot(full) ?? "";
        var rest = full[current.Length..];
        foreach (var segment in rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            // FileInfo.LinkTarget reads the link itself, for a file link or a folder link (a missing segment is not a link).
            // One hop at a time: returnFinalTarget:true opens the whole chain, and Windows refuses that with "untrusted mount point"
            // for a link it does not trust, which made every in-root link look like an escape. The recursion resolves the rest.
            var info = new FileInfo(current);
            if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: false) is { } target)
                current = RealPath(target.FullName, depth + 1);
        }

        return current;
    }

    /// <param name="ignoreCase">Compare case-insensitively on every OS (extension tool guard: Windows and macOS); default keeps the Windows-only rule.</param>
    internal static bool IsUnder(string root, string path, bool ignoreCase = false)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : PathComparison;
        root = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        path = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(path, root, comparison)
            || path.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }
}
