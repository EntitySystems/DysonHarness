using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DysonHarness;

namespace Harness.Tests;

/// <summary>Plan 558 tests 1–5: asset resolution, pins, verified download, extraction safety, install state.</summary>
public class DysonExtensionInstallerTests
{
    // 1. Asset resolution
    [Fact]
    public void Resolve_maps_platforms_to_pinned_assets()
    {
        var winX64 = DysonGortexPins.Resolve(OSPlatform.Windows, Architecture.X64);
        Assert.Equal("gortex_windows_amd64.zip", winX64.Pin!.Asset);
        Assert.Equal(DysonExtensionPlatformSupport.Supported, winX64.Support);

        var winArm = DysonGortexPins.Resolve(OSPlatform.Windows, Architecture.Arm64);
        Assert.Equal("gortex_windows_amd64.zip", winArm.Pin!.Asset);
        Assert.Equal(DysonExtensionPlatformSupport.Emulated, winArm.Support);
        Assert.Contains("emulation", winArm.Note);

        Assert.Equal("gortex_darwin_arm64.tar.gz", DysonGortexPins.Resolve(OSPlatform.OSX, Architecture.Arm64).Pin!.Asset);
        Assert.Equal("gortex_darwin_amd64.tar.gz", DysonGortexPins.Resolve(OSPlatform.OSX, Architecture.X64).Pin!.Asset);
        Assert.Equal(DysonExtensionPlatformSupport.Supported, DysonGortexPins.Resolve(OSPlatform.OSX, Architecture.Arm64).Support);

        Assert.Equal(DysonExtensionPlatformSupport.Unsupported, DysonGortexPins.Resolve(OSPlatform.Linux, Architecture.X64).Support);
        Assert.Equal(DysonExtensionPlatformSupport.Unsupported, DysonGortexPins.Resolve(OSPlatform.Linux, Architecture.Arm64).Support);
        Assert.Equal("Not available on Linux yet.", DysonGortexPins.Resolve(OSPlatform.Linux, Architecture.X64).Note);

        var unknown = DysonGortexPins.Resolve(OSPlatform.Windows, Architecture.X86);
        Assert.Null(unknown.Pin);
        Assert.Equal(DysonExtensionPlatformSupport.Unsupported, unknown.Support);
        Assert.Equal(DysonExtensionPlatformSupport.Unsupported, DysonGortexPins.Resolve(OSPlatform.FreeBSD, Architecture.X64).Support);
    }

    // 2. Pin table sanity
    [Fact]
    public void Pins_are_https_unique_lowercase_sha256_with_known_binaries()
    {
        Assert.Equal("v0.64.14", DysonGortexPins.Version);
        Assert.Equal($"https://github.com/zzet/gortex/releases/download/{DysonGortexPins.Version}/", DysonGortexPins.BaseUrl);
        foreach (var pin in DysonGortexPins.Assets)
        {
            Assert.StartsWith($"https://github.com/zzet/gortex/releases/download/v{DysonGortexPins.Version[1..]}/", DysonGortexPins.BaseUrl + pin.Asset);
            Assert.Matches("^[0-9a-f]{64}$", pin.Sha256);
            Assert.Contains(pin.BinaryName, new[] { "gortex", "gortex.exe" });
            Assert.True(pin.Size > 50_000_000);
        }

        Assert.Equal(DysonGortexPins.Assets.Count, DysonGortexPins.Assets.Select(p => p.Sha256).Distinct().Count());
        Assert.Equal(63_527_575, DysonGortexPins.Assets.Single(p => p.Rid == "win-x64").Size);
        Assert.Equal(60_907_109, DysonGortexPins.Assets.Single(p => p.Rid == "linux-arm64").Size);
    }

    // 3. Verified download
    [Fact]
    public async Task Download_with_matching_hash_writes_dest_and_no_part()
    {
        using var dir = new TempDir();
        var body = RandomBytes(600_000);
        var dest = Path.Combine(dir.Path, "a.zip");
        var reports = new List<DysonDownloadProgress>();
        using var http = new HttpClient(new StubHttpHandler(_ => Ok(body)));

        var result = await DysonVerifiedDownload.DownloadAsync(
            http, Prefix + "a.zip", Prefix, body.Length, Sha(body), dest,
            new DysonInlineProgress<DysonDownloadProgress>(reports.Add), CancellationToken.None);

        Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
        Assert.Equal(body, File.ReadAllBytes(dest));
        Assert.False(File.Exists(dest + ".part"));
        Assert.Equal(1.0, reports[^1].Fraction);
        Assert.Equal(body.Length, reports[^1].BytesReceived);
    }

    [Fact]
    public async Task Download_with_wrong_hash_discards_everything()
    {
        using var dir = new TempDir();
        var body = RandomBytes(1000);
        var dest = Path.Combine(dir.Path, "a.zip");
        using var http = new HttpClient(new StubHttpHandler(_ => Ok(body)));

        var result = await DysonVerifiedDownload.DownloadAsync(
            http, Prefix + "a.zip", Prefix, body.Length, new string('0', 64), dest, null, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("Checksum mismatch for a.zip; the download was discarded.", result.Error);
        Assert.False(File.Exists(dest));
        Assert.False(File.Exists(dest + ".part"));
    }

    [Fact]
    public async Task Download_larger_than_pinned_size_is_aborted()
    {
        using var dir = new TempDir();
        var body = RandomBytes(5000);
        var dest = Path.Combine(dir.Path, "a.zip");
        // No Content-Length, so the cap is enforced while streaming.
        using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NoLengthStream(body)),
        }));

        var result = await DysonVerifiedDownload.DownloadAsync(
            http, Prefix + "a.zip", Prefix, 4000, Sha(body), dest, null, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("Unexpected size", result.Error);
        Assert.False(File.Exists(dest));
        Assert.False(File.Exists(dest + ".part"));
    }

    [Fact]
    public async Task Download_cancelled_midway_leaves_no_files()
    {
        using var dir = new TempDir();
        var body = RandomBytes(2_000_000);
        var dest = Path.Combine(dir.Path, "a.zip");
        using var cts = new CancellationTokenSource();
        using var http = new HttpClient(new StubHttpHandler(_ => Ok(body)));

        var result = await DysonVerifiedDownload.DownloadAsync(
            http, Prefix + "a.zip", Prefix, body.Length, Sha(body), dest,
            new DysonInlineProgress<DysonDownloadProgress>(_ => cts.Cancel()), cts.Token);

        Assert.True(result.IsError);
        Assert.Equal("Install cancelled.", result.Error);
        Assert.False(File.Exists(dest));
        Assert.False(File.Exists(dest + ".part"));
    }

    [Theory]
    [InlineData("http://example.test/rel/a.zip", "http://example.test/rel/")]
    [InlineData("http://example.test/rel/a.zip", Prefix)]
    [InlineData("https://evil.test/rel/a.zip", Prefix)]
    public async Task Download_rejects_non_https_or_foreign_urls_before_any_request(string url, string prefix)
    {
        using var dir = new TempDir();
        using var http = new HttpClient(new FailOnRequestHandler());

        var result = await DysonVerifiedDownload.DownloadAsync(
            http, url, prefix, 10, new string('a', 64), Path.Combine(dir.Path, "a.zip"), null, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir.Path));
    }

    // 4. Extraction safety
    [Theory]
    [InlineData("../gortex.exe")]
    [InlineData("/abs/gortex.exe")]
    [InlineData("C:\\x\\gortex.exe")]
    [InlineData("a/b/gortex.exe")]
    public void Zip_with_unsafe_entry_path_is_rejected(string entryName)
    {
        using var dir = new TempDir();
        var zip = MakeZip(dir.Path, (entryName, "bin"u8.ToArray()));
        var staging = Directory.CreateDirectory(Path.Combine(dir.Path, "staging")).FullName;

        var result = DysonExtensionInstaller.ExtractSingleBinary(zip, "gortex.exe", Path.Combine(staging, "gortex.exe"));

        Assert.True(result.IsError);
        Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        Assert.False(File.Exists(Path.Combine(dir.Path, "gortex.exe")));
    }

    [Fact]
    public void Zip_with_two_binaries_is_rejected()
    {
        using var dir = new TempDir();
        var zip = MakeZip(dir.Path, ("gortex.exe", [1]), ("bin/gortex.exe", [2]));
        var dest = Path.Combine(dir.Path, "out.exe");

        var result = DysonExtensionInstaller.ExtractSingleBinary(zip, "gortex.exe", dest);

        Assert.True(result.IsError);
        Assert.Contains("more than one", result.Error);
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public void Zip_with_extra_files_writes_only_the_binary()
    {
        using var dir = new TempDir();
        var zip = MakeZip(dir.Path, ("README.md", "readme"u8.ToArray()), ("gortex.exe", "binary"u8.ToArray()), ("LICENSE.md", [9]));
        var staging = Directory.CreateDirectory(Path.Combine(dir.Path, "staging")).FullName;

        var result = DysonExtensionInstaller.ExtractSingleBinary(zip, "gortex.exe", Path.Combine(staging, "gortex.exe"));

        Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
        Assert.Equal(new[] { "gortex.exe" }, Directory.EnumerateFileSystemEntries(staging).Select(p => Path.GetFileName(p)).ToArray());
        Assert.Equal("binary"u8.ToArray(), File.ReadAllBytes(Path.Combine(staging, "gortex.exe")));
    }

    [Fact]
    public void Tar_with_symlink_named_binary_is_rejected()
    {
        using var dir = new TempDir();
        var tar = MakeTarGz(dir.Path, new PaxTarEntry(TarEntryType.SymbolicLink, "gortex") { LinkName = "/etc/passwd" });
        var dest = Path.Combine(dir.Path, "out");

        var result = DysonExtensionInstaller.ExtractSingleBinary(tar, "gortex", dest);

        Assert.True(result.IsError);
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public void Tar_regular_file_is_extracted_and_made_executable_by_install()
    {
        using var dir = new TempDir();
        var tar = MakeTarGz(dir.Path,
            new PaxTarEntry(TarEntryType.RegularFile, "README.md") { DataStream = new MemoryStream("r"u8.ToArray()) },
            new PaxTarEntry(TarEntryType.RegularFile, "gortex") { DataStream = new MemoryStream("elf"u8.ToArray()) });
        var dest = Path.Combine(dir.Path, "gortex");

        var result = DysonExtensionInstaller.ExtractSingleBinary(tar, "gortex", dest);

        Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
        Assert.Equal("elf"u8.ToArray(), File.ReadAllBytes(dest));
    }

    [Fact]
    public void Entry_over_size_cap_is_rejected()
    {
        using var dir = new TempDir();
        var zip = MakeZip(dir.Path, ("gortex.exe", RandomBytes(2048)));
        var tar = MakeTarGz(dir.Path,
            new PaxTarEntry(TarEntryType.RegularFile, "gortex") { DataStream = new MemoryStream(RandomBytes(2048)) });

        var zipResult = DysonExtensionInstaller.ExtractSingleBinary(zip, "gortex.exe", Path.Combine(dir.Path, "z"), maxBytes: 1024);
        var tarResult = DysonExtensionInstaller.ExtractSingleBinary(tar, "gortex", Path.Combine(dir.Path, "t"), maxBytes: 1024);

        Assert.True(zipResult.IsError);
        Assert.True(tarResult.IsError);
        Assert.False(File.Exists(Path.Combine(dir.Path, "z")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "t")));
    }

    [Fact]
    public async Task Install_end_to_end_with_stub_server_writes_binary_and_stamp()
    {
        using var dir = new TempDir();
        var isTar = !OperatingSystem.IsWindows();
        var archive = isTar
            ? MakeTarGz(dir.Path, new PaxTarEntry(TarEntryType.RegularFile, "gortex") { DataStream = new MemoryStream("elf"u8.ToArray()) })
            : MakeZip(dir.Path, ("gortex.exe", "mz"u8.ToArray()));
        var bytes = File.ReadAllBytes(archive);
        var pin = new DysonExtensionAssetPin("test", isTar ? "g.tar.gz" : "g.zip", Sha(bytes), bytes.Length,
            isTar ? "gortex" : "gortex.exe", DysonExtensionPlatformSupport.Supported);
        var root = Path.Combine(dir.Path, "ext", "gortex");
        Directory.CreateDirectory(Path.Combine(root, "staging-stale"));
        var steps = new List<DysonExtensionInstallStep>();
        using var http = new HttpClient(new StubHttpHandler(r =>
            r.RequestUri!.AbsoluteUri == Prefix + pin.Asset ? Ok(bytes) : new HttpResponseMessage(HttpStatusCode.NotFound)));

        var result = await DysonExtensionInstaller.InstallAsync(http, pin, Prefix, root, "v9.9.9",
            new DysonInlineProgress<DysonExtensionInstallProgress>(p => steps.Add(p.Step)), null, CancellationToken.None);

        Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
        Assert.Equal(Path.Combine(root, "v9.9.9", pin.BinaryName), result.Value);
        Assert.True(File.Exists(Path.Combine(root, "v9.9.9", "install.json")));
        Assert.Equal(new[] { pin.BinaryName, "install.json" }.OrderBy(n => n, StringComparer.Ordinal).ToArray(),
            Directory.EnumerateFiles(Path.Combine(root, "v9.9.9")).Select(p => Path.GetFileName(p)).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Empty(Directory.EnumerateDirectories(root, "staging-*"));
        Assert.Equal(DysonExtensionInstallStep.Finalizing, steps[^1]);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
                | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
                File.GetUnixFileMode(result.Value));
        }

        var state = DysonExtensionInstaller.GetInstallState(root, "v9.9.9", pin.BinaryName);
        Assert.True(state.Installed);
        Assert.False(state.UpdateAvailable);
    }

    // Fix F2 item 11: a throwing beforeSwap is an Error result, never a faulted task; staging is cleaned.
    [Fact]
    public async Task Install_turns_a_throwing_beforeSwap_into_an_error()
    {
        using var dir = new TempDir();
        var archive = MakeZip(dir.Path, ("gortex.exe", "mz"u8.ToArray()));
        var bytes = File.ReadAllBytes(archive);
        var pin = new DysonExtensionAssetPin("test", "g.zip", Sha(bytes), bytes.Length, "gortex.exe", DysonExtensionPlatformSupport.Supported);
        var root = Path.Combine(dir.Path, "ext", "gortex");
        using var http = new HttpClient(new StubHttpHandler(_ => Ok(bytes)));

        var result = await DysonExtensionInstaller.InstallAsync(http, pin, Prefix, root, "v9.9.9", null,
            _ => throw new NotSupportedException("boom"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("boom", result.Error);
        Assert.False(Directory.Exists(Path.Combine(root, "v9.9.9")));
        Assert.Empty(Directory.EnumerateDirectories(root, "staging-*"));
    }

    // Fix F2 item 7 (security L1): DeleteTree removes a link inside the tree without touching its target.
    [Fact]
    public void DeleteTree_does_not_follow_junctions_or_symlinks()
    {
        using var dir = new TempDir();
        var outside = Directory.CreateDirectory(Path.Combine(dir.Path, "outside")).FullName;
        var keep = Path.Combine(outside, "keep.txt");
        File.WriteAllText(keep, "x");
        File.SetAttributes(keep, FileAttributes.ReadOnly);
        var tree = Directory.CreateDirectory(Path.Combine(dir.Path, "tree", "sub")).Parent!.FullName;
        File.WriteAllText(Path.Combine(tree, "sub", "ro.txt"), "y");
        File.SetAttributes(Path.Combine(tree, "sub", "ro.txt"), FileAttributes.ReadOnly);
        var link = Path.Combine(tree, "sub", "link");
        if (!TryCreateDirectoryLink(link, outside))
            return; // no junction/symlink support here: nothing to prove

        var deleted = DysonSpeechInstaller.DeleteTree(tree);

        Assert.True(deleted.IsSuccess, deleted.IsError ? deleted.Error : "");
        Assert.False(Directory.Exists(tree));
        Assert.True(File.Exists(keep));
        Assert.True(File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly)); // the target was not even touched
        File.SetAttributes(keep, FileAttributes.Normal);

        // A root that is itself a link: only the link goes.
        var rootLink = Path.Combine(dir.Path, "rootlink");
        Assert.True(TryCreateDirectoryLink(rootLink, outside));
        Assert.True(DysonSpeechInstaller.DeleteTree(rootLink).IsSuccess);
        Assert.False(Directory.Exists(rootLink));
        Assert.True(File.Exists(keep));
    }

    /// <summary>A junction on Windows (no admin needed), a symlink elsewhere.</summary>
    private static bool TryCreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }

        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target })
            psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit(10_000);
        return p.ExitCode == 0 && new DirectoryInfo(link).LinkTarget is not null;
    }

    // 5. Install state
    [Fact]
    public void Install_state_reflects_stamp_and_binary()
    {
        using var dir = new TempDir();
        var root = Path.Combine(dir.Path, "gortex");

        Assert.False(DysonExtensionInstaller.GetInstallState(root, "v2", "gortex").Installed);

        WriteInstall(root, "v2", stamp: """{"version":"v2"}""", binary: true);
        var pinned = DysonExtensionInstaller.GetInstallState(root, "v2", "gortex");
        Assert.True(pinned.Installed);
        Assert.Equal("v2", pinned.InstalledVersion);
        Assert.False(pinned.UpdateAvailable);

        var newer = DysonExtensionInstaller.GetInstallState(root, "v3", "gortex");
        Assert.True(newer.Installed);
        Assert.True(newer.UpdateAvailable);
        Assert.Equal("v2", newer.InstalledVersion);

        File.Delete(Path.Combine(root, "v2", "gortex"));
        Assert.False(DysonExtensionInstaller.GetInstallState(root, "v2", "gortex").Installed);

        WriteInstall(root, "v2", stamp: "{ not json", binary: true);
        var garbage = DysonExtensionInstaller.GetInstallState(root, "v2", "gortex");
        Assert.False(garbage.Installed);
        Assert.NotNull(garbage.Error);
    }

    internal static void WriteInstall(string root, string version, string stamp, bool binary, string binaryName = "gortex")
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, version)).FullName;
        File.WriteAllText(Path.Combine(dir, "install.json"), stamp);
        if (binary)
            File.WriteAllBytes(Path.Combine(dir, binaryName), [0]);
    }

    private const string Prefix = "https://example.test/rel/";

    private static byte[] RandomBytes(int n) => RandomNumberGenerator.GetBytes(n);

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static string MakeZip(string dir, params (string Name, byte[] Data)[] entries)
    {
        var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, data) in entries)
        {
            using var s = zip.CreateEntry(name).Open();
            s.Write(data);
        }

        return path;
    }

    private static string MakeTarGz(string dir, params TarEntry[] entries)
    {
        var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tar.gz");
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gzip);
        foreach (var e in entries)
            tar.WriteEntry(e);
        return path;
    }

    /// <summary>Read-only stream that hides its length so HttpContent sends no Content-Length.</summary>
    private sealed class NoLengthStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FailOnRequestHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"Network must not be used in tests: {request.RequestUri}");
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dyson-ext-test-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // best-effort temp cleanup
            }
        }
    }
}
