// Derived from router-for-me/CLIProxyAPI (MIT) internal/auth/codex/oauth_server.go
//   @ 6e6afab99a1939525ecb6bb1f0873c8e7a9df877. See THIRD-PARTY-NOTICES.md.
// The listener itself is DysonLoopbackOAuthCallback; this is the Codex port/path/messages on top of it.

using System.Net;
using System.Net.Sockets;

namespace DysonHarness;

/// <summary>What the browser posted back to the loopback listener.</summary>
public sealed record OpenAiCodexCallbackResult(bool Ok, string? Code, string? State, string? Error);

/// <summary>
/// One-shot loopback listener for the ChatGPT redirect. Binds 127.0.0.1:1455 (<c>/auth/callback</c>).
/// <see cref="Start"/> must be called off the Blazor circuit (the auth service uses <c>Task.Run</c>).
/// Tests inject <see cref="TryBind"/>; production uses a real socket.
/// </summary>
public class OpenAiCodexCallback : IAsyncDisposable
{
    public const string PortInUseMessage =
        "Codex login needs localhost port 1455 free (something else is using it).";

    public const string PortReservedMessage =
        "Windows has reserved localhost port 1455, so Codex login cannot listen for the browser. Connect failed.";

    private readonly DysonLoopbackOAuthCallback _inner;

    public OpenAiCodexCallback()
        : this(TryBindLoopback)
    {
    }

    /// <param name="tryBind">Returns a started listener, or an error the UI can show. Tests pass a double.</param>
    public OpenAiCodexCallback(Func<Result<TcpListener, string>> tryBind)
    {
        ArgumentNullException.ThrowIfNull(tryBind);
        _inner = new DysonLoopbackOAuthCallback(tryBind, OpenAiCodexClientProfile.CallbackPath, "ChatGPT");
    }

    public bool IsBound => _inner.IsBound;

    /// <summary>The login state a redirect must carry; a request with another state gets a 400 and the wait goes on. Null = no check.</summary>
    public string? ExpectedState
    {
        get => _inner.ExpectedState;
        set => _inner.ExpectedState = value;
    }

    /// <summary>Test seam. Production is the real bind; tests replace start and wait without a socket.</summary>
    internal Func<Result<bool, string>>? StartOverride { get; set; }

    internal Func<TimeSpan, CancellationToken, Task<OpenAiCodexCallbackResult>>? WaitOverride { get; set; }

    /// <summary>Bind and start accepting. Call from <c>Task.Run</c>, not the circuit.</summary>
    public Result<bool, string> Start() => StartOverride is not null ? StartOverride() : _inner.Start();

    public Task<OpenAiCodexCallbackResult> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        WaitOverride is not null
            ? WaitOverride(timeout, cancellationToken)
            : WaitCoreAsync(timeout, cancellationToken);

    public void Cancel() => _inner.Cancel();

    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    /// <summary>Classify a failed bind. Access-denied is a Windows excluded-port range, not "another app".</summary>
    public static string DescribeBindFailure(SocketException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex.SocketErrorCode is SocketError.AccessDenied or SocketError.AddressNotAvailable
            ? PortReservedMessage
            : PortInUseMessage;
    }

    private static Result<TcpListener, string> TryBindLoopback() =>
        DysonLoopbackOAuthCallback.BindLoopback(OpenAiCodexClientProfile.CallbackPort, DescribeBindFailure);

    private async Task<OpenAiCodexCallbackResult> WaitCoreAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var r = await _inner.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        // Codex keeps its original contract: a cancelled caller token throws (the UI treats that as "user cancelled").
        if (r.Error == "cancelled")
            cancellationToken.ThrowIfCancellationRequested();
        return new OpenAiCodexCallbackResult(r.Ok, r.Code, r.State, r.Error);
    }

    /// <summary><c>GET /auth/callback?code=&amp;state=</c>. <c>error</c> fails. Anything else is ignored.</summary>
    internal static OpenAiCodexCallbackResult ParseRequestLine(string requestLine)
    {
        var r = DysonLoopbackOAuthCallback.ParseRequestLine(requestLine, OpenAiCodexClientProfile.CallbackPath);
        return r is null
            ? new OpenAiCodexCallbackResult(false, null, null, null)
            : new OpenAiCodexCallbackResult(r.Ok, r.Code, r.State, r.Error);
    }
}
