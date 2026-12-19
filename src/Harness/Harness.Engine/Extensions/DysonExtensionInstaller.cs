using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace DysonHarness;

/// <summary>Synchronous <see cref="IProgress{T}"/> (no SynchronizationContext post, so reports stay ordered).</summary>
internal sealed class DysonInlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

/// <summary>One pinned release asset. <see cref="Rid"/> is <c>{win|osx|linux}-{x64|arm64}</c>.</summary>
public sealed record DysonExtensionAssetPin(
    string Rid, string Asset, string Sha256, long Size, string BinaryName, DysonExtensionPlatformSupport Support);

/// <summary><see cref="Pin"/> is null when no asset exists for this OS/arch.</summary>
public sealed record DysonExtensionAssetResolution(
    DysonExtensionAssetPin? Pin, DysonExtensionPlatformSupport Support, string? Note);

/// <summary>Stamp written next to the binary (<c>install.json</c>). The disk is the truth (plan 558 §8).</summary>
public sealed record DysonExtensionInstallStamp(
    string Version, string Rid, string Asset, string AssetSha256, string BinarySha256, DateTime InstalledUtc);

/// <summary>
/// Pinned single-binary installer (plan 558 §6): verified download → single-entry extract into a
/// staging folder → chmod/quarantine → stamp → <see cref="Directory.Move(string,string)"/> into
/// <c>{extensionRoot}/{version}</c>. No path is ever taken from an archive entry.
/// </summary>
public static class DysonExtensionInstaller
{
    public const string StampFileName = "install.json";
    public const long MaxBinaryBytes = 512L * 1024 * 1024;
    private const string StagingPrefix = "staging-";

    private static readonly JsonSerializerOptions StampJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static OSPlatform CurrentOs() =>
        OperatingSystem.IsWindows() ? OSPlatform.Windows
        : OperatingSystem.IsMacOS() ? OSPlatform.OSX
        : OperatingSystem.IsLinux() ? OSPlatform.Linux
        : OSPlatform.FreeBSD;

    /// <summary>Win ARM64 maps to the x64 row and is <see cref="DysonExtensionPlatformSupport.Emulated"/>.</summary>
    public static DysonExtensionAssetResolution ResolveAsset(
        IReadOnlyList<DysonExtensionAssetPin> pins, OSPlatform os, Architecture arch)
    {
        var osPart = os == OSPlatform.Windows ? "win" : os == OSPlatform.OSX ? "osx" : os == OSPlatform.Linux ? "linux" : null;
        var archPart = arch switch { Architecture.X64 => "x64", Architecture.Arm64 => "arm64", _ => null };
        if (osPart is null || archPart is null)
            return new(null, DysonExtensionPlatformSupport.Unsupported, $"Not available on {os} {arch}.");

        var emulated = false;
        var pin = pins.FirstOrDefault(p => p.Rid == $"{osPart}-{archPart}");
        if (pin is null && osPart == "win" && archPart == "arm64")
        {
            pin = pins.FirstOrDefault(p => p.Rid == "win-x64");
            emulated = pin is not null;
        }

        if (pin is null)
            return new(null, DysonExtensionPlatformSupport.Unsupported, $"Not available on {osPart}-{archPart}.");
        if (pin.Support == DysonExtensionPlatformSupport.Unsupported)
            return new(pin, DysonExtensionPlatformSupport.Unsupported,
                osPart == "linux" ? "Not available on Linux yet." : $"Not available on {osPart}-{archPart} yet.");
        return emulated
            ? new(pin, DysonExtensionPlatformSupport.Emulated, "Windows ARM64 runs the x64 build under emulation.")
            : new(pin, pin.Support, null);
    }

    /// <summary>Full install; hops to the thread pool. Returns the absolute binary path.</summary>
    /// <param name="beforeSwap">Stops processes that may hold the old binary before the version folder is replaced.</param>
    public static Task<Result<string, string>> InstallAsync(
        HttpClient http,
        DysonExtensionAssetPin pin,
        string baseUrl,
        string extensionRoot,
        string version,
        IProgress<DysonExtensionInstallProgress>? progress,
        Func<CancellationToken, Task>? beforeSwap,
        CancellationToken ct) =>
        Task.Run(() => InstallCoreAsync(http, pin, baseUrl, extensionRoot, version, progress, beforeSwap, ct), CancellationToken.None);

    private static async Task<Result<string, string>> InstallCoreAsync(
        HttpClient http,
        DysonExtensionAssetPin pin,
        string baseUrl,
        string extensionRoot,
        string version,
        IProgress<DysonExtensionInstallProgress>? progress,
        Func<CancellationToken, Task>? beforeSwap,
        CancellationToken ct)
    {
        progress?.Report(new(DysonExtensionInstallStep.Preparing, null));
        string staging;
        try
        {
            Directory.CreateDirectory(extensionRoot);
            SweepStaging(extensionRoot);
            var space = CheckFreeSpace(extensionRoot, pin.Size + MaxBinaryBytes);
            if (space.IsError)
                return Result<string, string>.AsError(space.Error);
            staging = Path.Combine(extensionRoot, StagingPrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<string, string>.AsError($"Could not prepare the install folder: {ex.Message}", ex);
        }

        var moved = false;
        try
        {
            var archive = Path.Combine(staging, pin.Asset);
            var download = await DysonVerifiedDownload.DownloadAsync(
                    http, baseUrl + pin.Asset, baseUrl, pin.Size, pin.Sha256, archive,
                    progress is null ? null : new DysonInlineProgress<DysonDownloadProgress>(p =>
                        progress.Report(new(DysonExtensionInstallStep.Downloading, p))),
                    ct)
                .ConfigureAwait(false);
            if (download.IsError)
                return Result<string, string>.AsError(download.Error);

            // The hash was checked while streaming; this step only reports it.
            progress?.Report(new(DysonExtensionInstallStep.Verifying, null));
            if (ct.IsCancellationRequested)
                return Result<string, string>.AsError(DysonVerifiedDownload.CancelledMessage);

            progress?.Report(new(DysonExtensionInstallStep.Extracting, null));
            var binary = Path.Combine(staging, pin.BinaryName);
            var extract = ExtractSingleBinary(archive, pin.BinaryName, binary);
            File.Delete(archive);
            if (extract.IsError)
                return Result<string, string>.AsError(extract.Error);

            progress?.Report(new(DysonExtensionInstallStep.Finalizing, null));
            MakeExecutable(binary);
            string binarySha;
            await using (var stream = File.OpenRead(binary))
                binarySha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            var stamp = new DysonExtensionInstallStamp(version, pin.Rid, pin.Asset, pin.Sha256, binarySha, DateTime.UtcNow);
            await File.WriteAllTextAsync(Path.Combine(staging, StampFileName), JsonSerializer.Serialize(stamp, StampJson), ct)
                .ConfigureAwait(false);

            if (ct.IsCancellationRequested)
                return Result<string, string>.AsError(DysonVerifiedDownload.CancelledMessage);
            if (beforeSwap is not null)
                await beforeSwap(ct).ConfigureAwait(false);

            var target = Path.Combine(extensionRoot, version);
            var cleared = DysonSpeechInstaller.DeleteTree(target);
            if (cleared.IsError)
                return Result<string, string>.AsError(cleared.Error);
            Directory.Move(staging, target);
            moved = true;

            // Older versions are dead weight once the pinned one is in place (best effort).
            foreach (var dir in Directory.EnumerateDirectories(extensionRoot))
            {
                if (!string.Equals(Path.GetFileName(dir), version, StringComparison.Ordinal)
                    && File.Exists(Path.Combine(dir, StampFileName)))
                    DysonSpeechInstaller.DeleteTree(dir);
            }

            return Result<string, string>.AsValue(Path.Combine(target, pin.BinaryName));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Result<string, string>.AsError(DysonVerifiedDownload.CancelledMessage);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Any other failure (beforeSwap is caller code, the swap can throw anything) is an Error, never a faulted task.
            return Result<string, string>.AsError($"Install failed: {ex.Message}", ex);
        }
        finally
        {
            if (!moved)
                DysonSpeechInstaller.DeleteTree(staging);
        }
    }

    /// <summary>
    /// Writes the single entry named <paramref name="binaryName"/> to <paramref name="destFile"/>.
    /// Zip-slip defence: the output path is ours; the entry path is only validated, never used.
    /// Other entries are ignored. Missing, duplicate, unsafe, non-regular or oversized → error.
    /// </summary>
    internal static VoidResult<string> ExtractSingleBinary(
        string archivePath, string binaryName, string destFile, long maxBytes = MaxBinaryBytes)
    {
        var ok = false;
        try
        {
            var result = archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? ExtractFromZip(archivePath, binaryName, destFile, maxBytes)
                : archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
                    ? ExtractFromTarGz(archivePath, binaryName, destFile, maxBytes)
                    : VoidResult<string>.AsError($"Unsupported archive format: {Path.GetFileName(archivePath)}");
            ok = result.IsSuccess;
            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException)
        {
            return VoidResult<string>.AsError($"Could not extract {binaryName}: {ex.Message}", ex);
        }
        finally
        {
            if (!ok)
            {
                try { File.Delete(destFile); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* staging is deleted anyway */ }
            }
        }
    }

    private static VoidResult<string> ExtractFromZip(string archivePath, string binaryName, string destFile, long maxBytes)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        ZipArchiveEntry? found = null;
        foreach (var entry in zip.Entries)
        {
            if (!string.Equals(Leaf(entry.FullName), binaryName, StringComparison.Ordinal))
                continue;
            if (!IsSafeEntryPath(entry.FullName))
                return VoidResult<string>.AsError($"Unsafe path in archive: '{entry.FullName}'.");
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                return VoidResult<string>.AsError($"'{entry.FullName}' in the archive is a symbolic link.");
            if (found is not null)
                return VoidResult<string>.AsError($"The archive contains more than one {binaryName}.");
            found = entry;
        }

        if (found is null)
            return VoidResult<string>.AsError($"The archive does not contain {binaryName}.");
        if (found.Length > maxBytes)
            return VoidResult<string>.AsError($"{binaryName} in the archive is larger than {maxBytes:N0} bytes.");

        using var source = found.Open();
        return CopyCapped(source, destFile, binaryName, maxBytes);
    }

    private static VoidResult<string> ExtractFromTarGz(string archivePath, string binaryName, string destFile, long maxBytes)
    {
        using var file = File.OpenRead(archivePath);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var found = false;
        while (tar.GetNextEntry(copyData: false) is { } entry)
        {
            if (!string.Equals(Leaf(entry.Name), binaryName, StringComparison.Ordinal))
                continue;
            if (!IsSafeEntryPath(entry.Name))
                return VoidResult<string>.AsError($"Unsafe path in archive: '{entry.Name}'.");
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                return VoidResult<string>.AsError($"'{entry.Name}' in the archive is not a regular file ({entry.EntryType}).");
            if (found)
                return VoidResult<string>.AsError($"The archive contains more than one {binaryName}.");
            if (entry.Length > maxBytes)
                return VoidResult<string>.AsError($"{binaryName} in the archive is larger than {maxBytes:N0} bytes.");
            if (entry.DataStream is null)
                return VoidResult<string>.AsError($"{binaryName} in the archive has no data.");

            var copy = CopyCapped(entry.DataStream, destFile, binaryName, maxBytes);
            if (copy.IsError)
                return copy;
            found = true; // keep reading: a second entry with the same name is an error
        }

        return found ? VoidResult<string>.Success : VoidResult<string>.AsError($"The archive does not contain {binaryName}.");
    }

    private static VoidResult<string> CopyCapped(Stream source, string destFile, string binaryName, long maxBytes)
    {
        using var dest = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[81_920];
        long total = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                return VoidResult<string>.AsError($"{binaryName} in the archive is larger than {maxBytes:N0} bytes.");
            dest.Write(buffer, 0, read);
        }

        return VoidResult<string>.Success;
    }

    private static string Leaf(string entryPath)
    {
        var trimmed = entryPath.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(['/', '\\']);
        return cut < 0 ? trimmed : trimmed[(cut + 1)..];
    }

    /// <summary>Relative, at most 2 segments, no <c>..</c>, no rooted path, no drive or <c>:</c>.</summary>
    internal static bool IsSafeEntryPath(string entryPath)
    {
        if (string.IsNullOrEmpty(entryPath) || entryPath.Contains(':') || entryPath[0] is '/' or '\\'
            || Path.IsPathRooted(entryPath))
            return false;
        var segments = entryPath.Split('/', '\\');
        return segments.Length <= 2 && segments.All(s => s.Length > 0 && s != "..");
    }

    private static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
            return;

        File.SetUnixFileMode(path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        if (OperatingSystem.IsMacOS())
        {
            try
            {
                // Defence in depth: HttpClient does not set it, but a copied-in archive might.
                _ = removexattr(path, "com.apple.quarantine", 0);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // best effort
            }
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int removexattr(string path, string name, int options);

    private static VoidResult<string> CheckFreeSpace(string root, long required)
    {
        try
        {
            var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace;
            return free >= required
                ? VoidResult<string>.Success
                : VoidResult<string>.AsError(
                    $"Not enough disk space: the install needs about {required / (1024 * 1024):N0} MB free, {free / (1024 * 1024):N0} MB available.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return VoidResult<string>.Success; // unknown drive (network share): let the write fail instead
        }
    }

    private static void SweepStaging(string extensionRoot)
    {
        foreach (var dir in Directory.EnumerateDirectories(extensionRoot, StagingPrefix + "*"))
            DysonSpeechInstaller.DeleteTree(dir);
    }

    /// <summary>
    /// Disk probe (call off the circuit). Installed when a version folder has a parsable stamp and the binary.
    /// A stamp for another version than <paramref name="pinnedVersion"/> → installed with <c>UpdateAvailable</c>.
    /// </summary>
    public static DysonExtensionInstallState GetInstallState(string extensionRoot, string pinnedVersion, string binaryName) =>
        ProbeInstall(extensionRoot, pinnedVersion, binaryName).State;

    /// <summary>Install state plus the absolute binary path of the installed version (pinned preferred), or null.</summary>
    public static (DysonExtensionInstallState State, string? BinaryPath) ProbeInstall(
        string extensionRoot, string pinnedVersion, string binaryName)
    {
        if (!Directory.Exists(extensionRoot))
            return (DysonExtensionInstallState.NotInstalled, null);

        string? error = null;
        (DysonExtensionInstallStamp Stamp, string Binary)? older = null;
        var dirs = Directory.EnumerateDirectories(extensionRoot)
            .Where(d => File.Exists(Path.Combine(d, StampFileName)))
            .OrderByDescending(d => string.Equals(Path.GetFileName(d), pinnedVersion, StringComparison.Ordinal));
        foreach (var dir in dirs)
        {
            DysonExtensionInstallStamp? stamp;
            try
            {
                stamp = JsonSerializer.Deserialize<DysonExtensionInstallStamp>(
                    File.ReadAllText(Path.Combine(dir, StampFileName)), StampJson);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                error = $"The install stamp in {Path.GetFileName(dir)} is unreadable: {ex.Message}";
                continue;
            }

            if (stamp is null || string.IsNullOrWhiteSpace(stamp.Version))
            {
                error = $"The install stamp in {Path.GetFileName(dir)} is unreadable.";
                continue;
            }

            var binary = Path.Combine(dir, binaryName);
            if (!File.Exists(binary))
                continue;
            if (string.Equals(stamp.Version, pinnedVersion, StringComparison.Ordinal))
                return (new(true, stamp.Version, false, null), binary);
            older ??= (stamp, binary);
        }

        return older is { } o
            ? (new(true, o.Stamp.Version, true, null), o.Binary)
            : (new(false, null, false, error), null);
    }
}
