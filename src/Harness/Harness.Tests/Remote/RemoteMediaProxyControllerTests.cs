using DysonHarness;
using Harness.UI.Remote.Controllers.UiHost;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>Plan 468 2G: the loopback media proxy. Partial of the host tests only to reuse their private stub scope factory.</summary>
public partial class DysonRemoteHostTests
{
    private static async Task<(DysonMasterMachineRegistry Registry, FakeMediaMachine Peer, IAsyncDisposable Cleanup)> MediaRegistryAsync()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        var provider = new ServiceCollection().BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var bus = new DysonMessageBus();
        var local = new DysonLocalMasterMachine(
            new DysonRemoteSessionFacade(scopes, new DysonSessionRuntimeRegistry(new StubScopeFactory(DysonTempDb.Sessions(accessor), bus)), bus),
            scopes,
            bus);
        var registry = new DysonMasterMachineRegistry(local);
        var peer = new FakeMediaMachine(Guid.NewGuid());
        Assert.True(registry.Register(peer).IsSuccess);
        await Task.CompletedTask;
        return (registry, peer, new Cleanup(() =>
        {
            bus.Dispose();
            connection.Dispose();
            provider.Dispose();
        }));
    }

    private sealed class Cleanup(Action action) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            action();
            return ValueTask.CompletedTask;
        }
    }

    private static (RemoteMediaProxyController Controller, DefaultHttpContext Http, MemoryStream Body) NewController(
        DysonMasterMachineRegistry registry, string? range = null, string? ifNoneMatch = null)
    {
        var http = new DefaultHttpContext();
        var body = new MemoryStream();
        http.Response.Body = body;
        if (range is not null)
            http.Request.Headers.Range = range;
        if (ifNoneMatch is not null)
            http.Request.Headers.IfNoneMatch = ifNoneMatch;
        return (new RemoteMediaProxyController(registry) { ControllerContext = new ControllerContext { HttpContext = http } }, http, body);
    }

    [Fact]
    public async Task Media_proxy_streams_a_200_and_never_leaks_the_peer_or_its_bearer()
    {
        var (registry, peer, cleanup) = await MediaRegistryAsync();
        await using var _ = cleanup;
        peer.Media["tok"] = () => new DysonMachineMediaResponse(200, "video/mp4", 5, "\"e1\"", null, new MemoryStream([1, 2, 3, 4, 5]));
        var (controller, http, body) = NewController(registry);

        var result = await controller.Get(peer.Id.PeerId, "tok", CancellationToken.None);
        await http.Response.CompleteAsync();

        Assert.IsType<EmptyResult>(result);
        Assert.Equal(200, http.Response.StatusCode);
        Assert.Equal("video/mp4", http.Response.ContentType);
        Assert.Equal(5, http.Response.ContentLength);
        Assert.Equal("\"e1\"", http.Response.Headers.ETag.ToString());
        Assert.Equal("bytes", http.Response.Headers.AcceptRanges.ToString());
        Assert.Equal("private, no-cache", http.Response.Headers.CacheControl.ToString());
        Assert.Equal([1, 2, 3, 4, 5], body.ToArray());
        var headers = string.Join('\n', http.Response.Headers.Select(h => h.Key + ": " + h.Value));
        Assert.DoesNotContain("Authorization", headers, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tok", headers.Replace("Content-Type", ""), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Media_proxy_passes_range_and_etag_through_and_answers_206_304_and_416_without_a_body_where_due()
    {
        var (registry, peer, cleanup) = await MediaRegistryAsync();
        await using var _ = cleanup;
        string? seenRange = null;
        string? seenEtag = null;
        peer.Media["tok"] = () => new DysonMachineMediaResponse(206, "video/mp4", 2, "\"e1\"", "bytes 0-1/5", new MemoryStream([1, 2]));
        peer.OnOpen = (range, etag) =>
        {
            seenRange = range;
            seenEtag = etag;
        };

        var (c206, h206, b206) = NewController(registry, range: "bytes=0-1");
        await c206.Get(peer.Id.PeerId, "tok", CancellationToken.None);
        Assert.Equal(206, h206.Response.StatusCode);
        Assert.Equal("bytes 0-1/5", h206.Response.Headers.ContentRange.ToString());
        Assert.Equal([1, 2], b206.ToArray());
        Assert.Equal("bytes=0-1", seenRange);

        peer.Media["tok"] = () => new DysonMachineMediaResponse(304, null, null, "\"e1\"", null, Stream.Null);
        var (c304, h304, b304) = NewController(registry, ifNoneMatch: "\"e1\"");
        await c304.Get(peer.Id.PeerId, "tok", CancellationToken.None);
        Assert.Equal(304, h304.Response.StatusCode);
        Assert.Empty(b304.ToArray());
        Assert.Equal("\"e1\"", seenEtag);

        peer.Media["tok"] = () => new DysonMachineMediaResponse(416, null, null, null, "bytes */5", Stream.Null);
        var (c416, h416, b416) = NewController(registry, range: "bytes=9-10");
        await c416.Get(peer.Id.PeerId, "tok", CancellationToken.None);
        Assert.Equal(416, h416.Response.StatusCode);
        Assert.Equal("bytes */5", h416.Response.Headers.ContentRange.ToString());
        Assert.Empty(b416.ToArray());
    }

    [Fact]
    public async Task Media_proxy_is_404_for_an_unknown_or_not_connected_peer_and_maps_peer_errors()
    {
        var (registry, peer, cleanup) = await MediaRegistryAsync();
        await using var _ = cleanup;

        Assert.IsType<NotFoundResult>(await NewController(registry).Controller.Get(Guid.NewGuid(), "tok", CancellationToken.None));

        peer.Set(DysonMachineConnectionState.Offline);
        Assert.IsType<NotFoundResult>(await NewController(registry).Controller.Get(peer.Id.PeerId, "tok", CancellationToken.None));
        peer.Set(DysonMachineConnectionState.Connected);

        foreach (var (error, status) in new[]
                 {
                     ("too_large", 413), ("unprocessable", 422), ("busy", 503), ("not_found", 404), ("unauthorized", 404), ("unreachable", 404),
                 })
        {
            peer.Errors["tok"] = error;
            var (controller, http, _) = NewController(registry);
            var result = Assert.IsType<StatusCodeResult>(await controller.Get(peer.Id.PeerId, "tok", CancellationToken.None));
            Assert.Equal(status, result.StatusCode);
            if (error == "busy")
                Assert.Equal("2", http.Response.Headers.RetryAfter.ToString());
        }
    }

    [Theory]
    [InlineData("image/png", "image/png", false)]
    [InlineData("audio/mpeg", "audio/mpeg", false)]
    [InlineData("video/mp4", "video/mp4", false)]
    [InlineData("image/svg+xml", "application/octet-stream", true)]
    [InlineData("text/html", "application/octet-stream", true)]
    [InlineData("application/javascript", "application/octet-stream", true)]
    [InlineData(null, "application/octet-stream", true)]
    public async Task Media_proxy_only_inlines_safe_types_and_always_sets_nosniff_and_a_sandbox_csp(
        string? peerType, string expectedType, bool attachment)
    {
        var (registry, peer, cleanup) = await MediaRegistryAsync();
        await using var _ = cleanup;
        peer.Media["tok"] = () => new DysonMachineMediaResponse(200, peerType, 3, null, null, new MemoryStream([1, 2, 3]));
        var (controller, http, _) = NewController(registry);

        await controller.Get(peer.Id.PeerId, "tok", CancellationToken.None);

        Assert.Equal(expectedType, http.Response.ContentType);
        Assert.Equal(attachment, http.Response.Headers.ContentDisposition.ToString() == "attachment");
        Assert.Equal("nosniff", http.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("sandbox; default-src 'none'", http.Response.Headers.ContentSecurityPolicy.ToString());
    }

    [Fact]
    public async Task Media_proxy_is_404_when_no_machine_registry_exists_cloud_mode()
    {
        var http = new DefaultHttpContext();
        var controller = new RemoteMediaProxyController(null) { ControllerContext = new ControllerContext { HttpContext = http } };

        Assert.IsType<NotFoundResult>(await controller.Get(Guid.NewGuid(), "tok", CancellationToken.None));
    }

    [Fact]
    public void Media_proxy_UrlFor_escapes_the_token_and_names_the_peer()
    {
        var peer = Guid.NewGuid();

        Assert.Equal($"/__dyson/remote-media/{peer:D}/a%2Fb%20c", RemoteMediaProxyController.UrlFor(peer, "a/b c"));
    }

    private sealed class FakeMediaMachine(Guid peerId) : IDysonMasterMachine, IDysonWorkDirectoryBrowser
    {
        public Dictionary<string, Func<DysonMachineMediaResponse>> Media { get; } = [];
        public Dictionary<string, string> Errors { get; } = [];
        public Action<string?, string?>? OnOpen { get; set; }

        public DysonMachineId Id { get; } = DysonMachineId.Remote(peerId);
        public string DisplayName => "fake";
        public bool IsRemote => true;
        public DysonMachineCapabilities Capabilities => DysonMachineCapabilities.None;
        public DysonMachineConnectionState State { get; private set; } = DysonMachineConnectionState.Connected;
        public event Action<DysonMachineConnectionState>? StateChanged;
        public IDysonWorkDirectoryBrowser Files => this;

        public void Set(DysonMachineConnectionState state)
        {
            State = state;
            StateChanged?.Invoke(state);
        }

        public Task<Result<DysonMachineMediaResponse, string>> OpenMediaAsync(string mediaToken, string? range, string? ifNoneMatch, CancellationToken ct)
        {
            OnOpen?.Invoke(range, ifNoneMatch);
            return Task.FromResult(Errors.TryGetValue(mediaToken, out var error)
                ? Result<DysonMachineMediaResponse, string>.AsError(error)
                : Result<DysonMachineMediaResponse, string>.AsValue(Media[mediaToken]()));
        }

        public Task<Result<WorkDirectoryListingDto, string>> ListAsync(Guid workDirectoryId, string relativePath, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<WorkFileDto, string>> ReadAsync(Guid workDirectoryId, string relativePath, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<IReadOnlyList<WorkDirectoryDto>, string>> ListWorkDirectoriesAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<IDysonMetaAgentChannel, string>> OpenMetaAsync(Guid workDirectoryId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
