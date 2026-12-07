using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DysonHarness;
using ImageMagick;

namespace Harness.Tests;

/// <summary>GET /api/remote/media/{token} (C32) and the work-file hub methods (C29 to C31) over the real loopback host.</summary>
public partial class DysonRemoteHostTests
{
    private static async Task<(string Bearer, string MediaToken, JsonElement File)> MintAsync(HostFixture host, string relativePath, string? bearer = null)
    {
        bearer ??= (await host.PairAsync()).Token;
        await using var hub = await HubClient.ConnectAsync(host, bearer);
        var reply = await hub.InvokeAsync("GetWorkFile", host.WorkDirectoryId, relativePath);
        Assert.True(reply.TryGetProperty("result", out var file), reply.ToString());
        return (bearer, file.GetProperty("mediaToken").GetString()!, file.Clone());
    }

    private static Task<HttpResponseMessage> GetMedia(HostFixture host, string bearer, string token, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/remote/media/" + token);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        configure?.Invoke(request);
        return host.Client.SendAsync(request);
    }

    [Fact]
    public async Task Media_streams_a_file_with_range_support()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        var bytes = Enumerable.Range(0, 1000).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(Path.Combine(host.WorkDir, "clip.mp4"), bytes);
        var (bearer, token, file) = await MintAsync(host, "clip.mp4");
        Assert.Equal("video", file.GetProperty("kind").GetString());

        using var full = await GetMedia(host, bearer, token);
        Assert.Equal(HttpStatusCode.OK, full.StatusCode);
        Assert.Equal("video/mp4", full.Content.Headers.ContentType!.MediaType);
        Assert.Contains("bytes", full.Headers.AcceptRanges);
        Assert.Equal(bytes, await full.Content.ReadAsByteArrayAsync());

        using var head = await GetMedia(host, bearer, token, r => r.Headers.Range = new RangeHeaderValue(0, 99));
        Assert.Equal(HttpStatusCode.PartialContent, head.StatusCode);
        Assert.Equal("bytes 0-99/1000", head.Content.Headers.ContentRange!.ToString());
        Assert.Equal(bytes[..100], await head.Content.ReadAsByteArrayAsync());

        using var open = await GetMedia(host, bearer, token, r => r.Headers.Range = new RangeHeaderValue(900, null));
        Assert.Equal("bytes 900-999/1000", open.Content.Headers.ContentRange!.ToString());

        using var suffix = await GetMedia(host, bearer, token, r => r.Headers.Range = new RangeHeaderValue(null, 100));
        Assert.Equal("bytes 900-999/1000", suffix.Content.Headers.ContentRange!.ToString());

        using var beyond = await GetMedia(host, bearer, token, r => r.Headers.Range = new RangeHeaderValue(5000, 6000));
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, beyond.StatusCode);
        Assert.Equal("bytes */1000", beyond.Content.Headers.ContentRange!.ToString());
    }

    [Fact]
    public async Task Media_needs_a_bearer_and_hides_unknown_tokens_other_devices_and_deleted_files()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        var path = Path.Combine(host.WorkDir, "a.mp3");
        File.WriteAllBytes(path, [1, 2, 3]);
        var (bearer, token, _) = await MintAsync(host, "a.mp3");
        var (otherBearer, _) = await host.PairAsync("Tablet");

        using var anonymous = await host.Client.GetAsync("/api/remote/media/" + token);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var unknown = await GetMedia(host, bearer, "does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var wrongDevice = await GetMedia(host, otherBearer, token);
        Assert.Equal(HttpStatusCode.NotFound, wrongDevice.StatusCode);

        using var ok = await GetMedia(host, bearer, token);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        File.Delete(path);
        using var gone = await GetMedia(host, bearer, token);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task Media_serves_a_downscaled_image_a_304_for_a_matching_etag_and_422_for_a_corrupt_one()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        using (var big = new MagickImage(MagickColors.Orange, 3000, 2000))
            big.Write(Path.Combine(host.WorkDir, "big.jpg"));
        File.WriteAllText(Path.Combine(host.WorkDir, "bad.png"), "definitely not a png");
        var (bearer, token, file) = await MintAsync(host, "big.jpg");
        var etag = file.GetProperty("etag").GetString()!;

        using var image = await GetMedia(host, bearer, token, r => r.Headers.Range = new RangeHeaderValue(0, 9));
        Assert.Equal(HttpStatusCode.OK, image.StatusCode); // Range is ignored for images
        Assert.Equal("image/jpeg", image.Content.Headers.ContentType!.MediaType);
        Assert.Equal($"\"{etag}\"", image.Headers.ETag!.Tag);
        Assert.True(image.Headers.CacheControl!.Private && image.Headers.CacheControl.NoCache);
        using (var decoded = new MagickImage(await image.Content.ReadAsByteArrayAsync()))
            Assert.Equal(1080u, decoded.Width);

        using var notModified = await GetMedia(host, bearer, token, r => r.Headers.TryAddWithoutValidation("If-None-Match", $"\"{etag}\""));
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Equal($"\"{etag}\"", notModified.Headers.ETag!.Tag);

        var (_, badToken, _) = await MintAsync(host, "bad.png", bearer);
        using var bad = await GetMedia(host, bearer, badToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.DoesNotContain("definitely not a png", await bad.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Hub_serves_scratch_files_work_files_and_folder_listings_and_rejects_bad_input()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        File.WriteAllText(Path.Combine(host.WorkDir, "r.md"), "# hi\n");
        Directory.CreateDirectory(Path.Combine(host.WorkDir, "docs"));
        var scratchId = (await DysonTempDb.ScratchFiles(host.Accessor).CreateAsync(host.WorkDirectoryId, "Notes", "body")).Value;
        var (bearer, _) = await host.PairAsync();
        await using var hub = await HubClient.ConnectAsync(host, bearer);

        var scratch = await hub.InvokeAsync("GetScratchFile", host.WorkDirectoryId, scratchId);
        var file = await hub.InvokeAsync("GetWorkFile", host.WorkDirectoryId, "r.md");
        var list = await hub.InvokeAsync("ListWorkDirectoryEntries", host.WorkDirectoryId, "");
        var missingScratch = await hub.InvokeAsync("GetScratchFile", host.WorkDirectoryId, scratchId + 50);
        var escape = await hub.InvokeAsync("GetWorkFile", host.WorkDirectoryId, "../x");
        var missing = await hub.InvokeAsync("GetWorkFile", host.WorkDirectoryId, "none.txt");
        var unknownWd = await hub.InvokeAsync("ListWorkDirectoryEntries", Guid.NewGuid(), "");

        Assert.Equal("body", scratch.GetProperty("result").GetProperty("markdown").GetString());
        Assert.Equal("markdown", file.GetProperty("result").GetProperty("kind").GetString());
        Assert.Contains(list.GetProperty("result").GetProperty("entries").EnumerateArray(), e => e.GetProperty("name").GetString() == "docs");
        Assert.Contains("unknown_scratch", missingScratch.GetProperty("error").GetString());
        Assert.Contains("invalid_path", escape.GetProperty("error").GetString());
        Assert.Contains("file_not_found", missing.GetProperty("error").GetString());
        Assert.Contains("unknown_work_directory", unknownWd.GetProperty("error").GetString());
    }
}
