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
    public async Task Ninth_upload_of_a_device_is_refused_and_other_devices_are_unaffected()
    {
        var staging = NewStaging();
        var device = Guid.NewGuid();
        for (var i = 0; i < DysonRemoteUploadStaging.MaxPerDevice; i++)
            Assert.True((await staging.StageAsync(device, $"f{i}.txt", Bytes(), null)).IsSuccess);

        var ninth = await staging.StageAsync(device, "f9.txt", Bytes(), null);
        Assert.Equal(DysonRemoteUploadStaging.TooMany, ninth.Error);
        Assert.Equal(DysonRemoteUploadStaging.MaxPerDevice, StagedFileCount());

        Assert.True((await staging.StageAsync(Guid.NewGuid(), "other.txt", Bytes(), null)).IsSuccess);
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
