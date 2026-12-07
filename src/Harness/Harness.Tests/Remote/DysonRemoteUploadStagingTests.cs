using DysonHarness;

namespace Harness.Tests;

/// <summary>Device-bound staging of phone uploads: limits, ownership, all-or-nothing claim, lazy expiry.</summary>
public class DysonRemoteUploadStagingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dyson-staging-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private DysonRemoteUploadStaging NewStaging() => new(_root, () => _now);

    private static MemoryStream Bytes(string text = "hello") => new(System.Text.Encoding.UTF8.GetBytes(text));

    private int StagedFileCount() => Directory.Exists(_root) ? Directory.GetFiles(_root).Length : 0;

    /// <summary>Yields <paramref name="length"/> zero bytes without allocating them.</summary>
    private sealed class ZeroStream(long length) : Stream
    {
        private long _left = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var n = (int)Math.Min(buffer.Length, _left);
            buffer[..n].Clear();
            _left -= n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Read(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Oversize_stream_is_rejected_while_copying_and_leaves_no_file()
    {
        var staging = NewStaging();
        // No declared length: only the counted copy can catch it.
        var result = await staging.StageAsync(Guid.NewGuid(), "big.bin", new ZeroStream(DysonComposerUploads.MaxRawBytes + 1L), null);

        Assert.True(result.IsError);
        Assert.Equal(DysonRemoteUploadStaging.TooLarge, result.Error);
        Assert.Equal(0, StagedFileCount());

        // A declared length over the limit is an early reject too.
        var declared = await staging.StageAsync(Guid.NewGuid(), "big.bin", Bytes(), DysonComposerUploads.MaxRawBytes + 1L);
        Assert.Equal(DysonRemoteUploadStaging.TooLarge, declared.Error);
    }

    [Fact]
    public async Task Another_devices_id_is_upload_not_found()
    {
        var staging = NewStaging();
        var owner = Guid.NewGuid();
        var staged = await staging.StageAsync(owner, "a.txt", Bytes(), null);
        Assert.True(staged.IsSuccess, staged.IsError ? staged.Error : null);

        var stranger = staging.Claim(Guid.NewGuid(), [staged.Value.Id]);
        Assert.Equal(DysonRemoteUploadStaging.NotFound, stranger.Error);

        var mine = staging.Claim(owner, [staged.Value.Id]);
        Assert.True(mine.IsSuccess, mine.IsError ? mine.Error : null);
        Assert.Equal("a.txt", Assert.Single(mine.Value).FileName);
    }

    [Fact]
    public async Task Claiming_good_and_bad_ids_claims_nothing()
    {
        var staging = NewStaging();
        var device = Guid.NewGuid();
        var good = (await staging.StageAsync(device, "good.txt", Bytes(), null)).Value;

        var mixed = staging.Claim(device, [good.Id, Guid.NewGuid()]);
        Assert.Equal(DysonRemoteUploadStaging.NotFound, mixed.Error);

        // The good id is still claimable (and only once: single-use).
        Assert.True(staging.Claim(device, [good.Id]).IsSuccess);
        Assert.Equal(DysonRemoteUploadStaging.NotFound, staging.Claim(device, [good.Id]).Error);
    }

    [Fact]
    public async Task Expired_upload_is_swept_and_its_file_deleted()
    {
        var staging = NewStaging();
        var device = Guid.NewGuid();
        var staged = (await staging.StageAsync(device, "old.txt", Bytes(), null)).Value;
        Assert.True(File.Exists(staged.Path));

        _now += DysonRemoteUploadStaging.Lifetime + TimeSpan.FromSeconds(1);

        Assert.Equal(DysonRemoteUploadStaging.NotFound, staging.Claim(device, [staged.Id]).Error);
        Assert.False(File.Exists(staged.Path));
    }

    [Fact]
    public async Task Ninth_upload_of_a_device_evicts_its_oldest_and_other_devices_are_unaffected()
    {
        var staging = NewStaging();
        var device = Guid.NewGuid();
        var staged = new List<StagedUpload>();
        for (var i = 0; i < DysonRemoteUploadStaging.MaxPerDevice; i++)
        {
            _now += TimeSpan.FromSeconds(1);
            staged.Add((await staging.StageAsync(device, $"f{i}.txt", Bytes(), null)).Value);
        }

        var other = (await staging.StageAsync(Guid.NewGuid(), "other.txt", Bytes(), null)).Value;
        _now += TimeSpan.FromSeconds(1);
        var ninth = await staging.StageAsync(device, "f9.txt", Bytes(), null);

        Assert.True(ninth.IsSuccess, ninth.IsError ? ninth.Error : null);
        Assert.False(File.Exists(staged[0].Path));
        Assert.Equal(DysonRemoteUploadStaging.NotFound, staging.Claim(device, [staged[0].Id]).Error);
        Assert.True(staging.Claim(device, [staged[1].Id, ninth.Value.Id]).IsSuccess);
        Assert.True(staging.Claim(other.DeviceId, [other.Id]).IsSuccess);
    }

    [Fact]
    public async Task Eviction_never_touches_claimed_uploads_and_release_makes_them_claimable_again()
    {
        var staging = NewStaging();
        var device = Guid.NewGuid();
        var first = (await staging.StageAsync(device, "first.txt", Bytes(), null)).Value;
        var claimed = staging.Claim(device, [first.Id]).Value;

        // A second claim of the same id while the send is in flight fails.
        Assert.Equal(DysonRemoteUploadStaging.NotFound, staging.Claim(device, [first.Id]).Error);

        for (var i = 0; i < DysonRemoteUploadStaging.MaxPerDevice + 1; i++)
            Assert.True((await staging.StageAsync(device, $"f{i}.txt", Bytes(), null)).IsSuccess);
        Assert.True(File.Exists(first.Path)); // in-flight, not in the live map: never evicted

        staging.Release(claimed);
        var again = staging.Claim(device, [first.Id]);
        Assert.True(again.IsSuccess, again.IsError ? again.Error : null);
        Assert.Equal(first.StagedUtc, Assert.Single(again.Value).StagedUtc);
    }

    [Fact]
    public async Task Default_root_is_a_per_process_directory_and_stale_sibling_dirs_are_removed()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "DysonHarness", "remote-uploads");
        var dead = Path.Combine(baseDir, "2147483646"); // no such pid
        var other = Path.Combine(baseDir, "not-a-pid");
        Directory.CreateDirectory(dead);
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(dead, "x.bin"), "x");
        try
        {
            var staging = new DysonRemoteUploadStaging();
            var staged = (await staging.StageAsync(Guid.NewGuid(), "a.txt", Bytes(), null)).Value;

            Assert.Equal(
                Path.Combine(baseDir, Environment.ProcessId.ToString()),
                Path.GetDirectoryName(staged.Path));
            Assert.False(Directory.Exists(dead));
            Assert.True(Directory.Exists(other)); // not a pid and fresh: left alone
            staging.Delete(staged);
        }
        finally
        {
            if (Directory.Exists(other))
                Directory.Delete(other, recursive: true);
        }
    }

    [Fact]
    public async Task Client_path_is_reduced_to_a_sanitized_leaf_and_blank_name_is_bad_name()
    {
        var staging = NewStaging();
        var device = Guid.NewGuid();
        var staged = await staging.StageAsync(device, @"..\..\evil/notes.txt", Bytes(), null);

        Assert.True(staged.IsSuccess, staged.IsError ? staged.Error : null);
        Assert.Equal("notes.txt", staged.Value.FileName);
        Assert.StartsWith(Path.GetFullPath(_root), Path.GetFullPath(staged.Value.Path));
        Assert.Equal(DysonRemoteUploadStaging.BadName, (await staging.StageAsync(device, "  ", Bytes(), null)).Error);
    }
}
