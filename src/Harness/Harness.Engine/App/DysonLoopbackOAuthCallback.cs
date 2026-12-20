// Generalised from the ChatGPT Codex callback (router-for-me/CLIProxyAPI, MIT; see THIRD-PARTY-NOTICES.md).
// Bind is 127.0.0.1 only (never all interfaces, never "localhost" / IPv6): the redirect is loopback-only.

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace DysonHarness;

/// <summary>What the browser (or a pasted redirect URL) delivered to the loopback redirect.</summary>
public sealed record DysonLoopbackOAuthResult(bool Ok, string? Code, string? State, string? Iss, string? Error);

/// <summary>
/// One-shot loopback OAuth redirect listener: <c>GET {path}</c> on <c>127.0.0.1:{port}</c> only (port 0 = ephemeral).
/// Replies with a fixed page that never echoes query values, and stops after the first complete result.
/// Hardened for a hostile local process: exclusive port use, a 10 s read timeout per connection, request line plus
/// headers capped at 8 KiB, at most 8 concurrent handlers, and every handler is cancelled on dispose.
/// When <see cref="ExpectedState"/> is set only a request carrying that exact <c>state</c> (success or error) completes
/// the wait; anything else gets a 400 and the listener keeps waiting. With <see cref="RequireState"/> a request is refused
/// the same way while <see cref="ExpectedState"/> is still null (a forged request that wins the race to the first state).
/// <see cref="Start"/> must be called off the Blazor circuit.
/// </summary>
public sealed partial class DysonLoopbackOAuthCallback : IAsyncDisposable
{
    internal const int MaxRequestBytes = 8 * 1024;
    internal const int MaxConcurrentHandlers = 8;
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<Result<TcpListener, string>> _tryBind;
    private readonly string _path;
    private readonly string _productLabel;
    private readonly TaskCompletionSource<DysonLoopbackOAuthResult> _done =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _handlers = new(MaxConcurrentHandlers, MaxConcurrentHandlers);

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private volatile string? _expectedState;

    /// <param name="port">Port to bind on 127.0.0.1; 0 picks an ephemeral one.</param>
    /// <param name="path">Exact request path that carries the redirect, e.g. <c>/callback</c>.</param>
    /// <param name="productLabel">Shown on the fixed failure page ("ChatGPT", "MCP").</param>
    /// <param name="describeBindFailure">Maps a failed bind to the message the UI shows.</param>
    public DysonLoopbackOAuthCallback(int port, string path, string productLabel, Func<SocketException, string>? describeBindFailure = null)
        : this(() => BindLoopback(port, describeBindFailure ?? DescribeBindFailure), path, productLabel)
    {
    }

    /// <param name="tryBind">Returns a started listener, or an error the UI can show. Tests pass a double.</param>
    public DysonLoopbackOAuthCallback(Func<Result<TcpListener, string>> tryBind, string path, string productLabel)
    {
        _tryBind = tryBind ?? throw new ArgumentNullException(nameof(tryBind));
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _productLabel = productLabel ?? "";
    }

    public bool IsBound => _listener is not null;

    /// <summary>The bound port after a successful <see cref="Start"/>; 0 before.</summary>
    public int BoundPort => (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? 0;

    /// <summary>The <c>state</c> a redirect must carry to complete the wait. Null = no check (the caller validates it).</summary>
    public string? ExpectedState
    {
        get => _expectedState;
        set => _expectedState = value;
    }

    /// <summary>True = every request is refused (400) until <see cref="ExpectedState"/> is set. Default false (the caller validates state itself).</summary>
    public bool RequireState { get; init; }

    /// <summary>Bind and start accepting. Call from <c>Task.Run</c>, not the circuit.</summary>
    public Result<bool, string> Start()
    {
        if (_listener is not null)
            return Result<bool, string>.AsValue(true);

        var bound = _tryBind();
        if (bound.IsError)
            return Result<bool, string>.AsError(bound.Error);

        _listener = bound.Value;
        _cts = new CancellationTokenSource();
        _ = AcceptLoopAsync(_listener, _cts.Token);
        return Result<bool, string>.AsValue(true);
    }

    /// <summary>Waits for the first result: a browser redirect, <see cref="Complete"/>, <see cref="Cancel"/> or the timeout.</summary>
    public async Task<DysonLoopbackOAuthResult> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await _done.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new DysonLoopbackOAuthResult(false, null, null, null, "timed out");
        }
        catch (OperationCanceledException)
        {
            return new DysonLoopbackOAuthResult(false, null, null, null, "cancelled");
        }
    }

    /// <summary>Delivers a result from another channel (paste-back). First result wins.</summary>
    public bool Complete(DysonLoopbackOAuthResult result) => _done.TrySetResult(result);

    public void Cancel() => _done.TrySetResult(new DysonLoopbackOAuthResult(false, null, null, null, "cancelled"));

    public async ValueTask DisposeAsync()
    {
        Cancel();
        await StopAsync().ConfigureAwait(false);
    }

    public static string DescribeBindFailure(SocketException ex) =>
        $"Could not listen on a localhost port for the browser redirect ({ex.SocketErrorCode}).";

    public static Result<TcpListener, string> BindLoopback(int port, Func<SocketException, string> describe)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            try
            {
                // No other process may share this port (SO_EXCLUSIVEADDRUSE). Windows only: elsewhere the option is a no-op or
                // blocks a quick rebind (SO_REUSEADDR semantics differ).
                if (OperatingSystem.IsWindows())
                    listener.ExclusiveAddressUse = true;
            }
            catch (Exception ex) when (ex is SocketException or InvalidOperationException or PlatformNotSupportedException)
            {
                // Best effort.
            }

            listener.Start();
            return Result<TcpListener, string>.AsValue(listener);
        }
        catch (SocketException ex)
        {
            return Result<TcpListener, string>.AsError(describe(ex));
        }
    }

    [GeneratedRegex("^[a-z_]{1,40}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeErrorPattern();

    /// <summary>An <c>error</c> value from a redirect is shown only when it is an RFC 6749 style token; otherwise <c>unknown</c>.</summary>
    public static string SafeError(string? error) =>
        error is not null && SafeErrorPattern().IsMatch(error) ? error : "unknown";

    /// <summary>
    /// Parses the query of a redirect (full URL or request target) into a result. <c>error</c> fails.
    /// A literal <c>+</c> stays a <c>+</c>: authorization codes are opaque, and a space is never valid in one.
    /// </summary>
    public static DysonLoopbackOAuthResult ParseQuery(string? query)
    {
        string? code = null, state = null, iss = null, error = null;
        foreach (var pair in (query ?? "").TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
            var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]);
            switch (key)
            {
                case "code": code = value; break;
                case "state": state = value; break;
                case "iss": iss = value; break;
                case "error": error = value; break;
            }
        }

        if (!string.IsNullOrEmpty(error))
            return new DysonLoopbackOAuthResult(false, null, state, iss, SafeError(error));
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state))
            return new DysonLoopbackOAuthResult(false, null, state, iss, "missing code or state");

        return new DysonLoopbackOAuthResult(true, code, state, iss, null);
    }

    /// <summary>One decoded query value (same decoding as <see cref="ParseQuery"/>); null when absent.</summary>
    public static string? GetQueryValue(string? query, string name)
    {
        foreach (var pair in (query ?? "").TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]) == name)
                return eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]);
        }

        return null;
    }

    /// <summary>
    /// <c>GET {path}?...</c> yields a result; any other method or path yields <c>null</c> (answered 404, not a result).
    /// </summary>
    internal static DysonLoopbackOAuthResult? ParseRequestLine(string requestLine, string path)
    {
        var parts = requestLine.Split(' ');
        if (parts.Length < 2 || !parts[0].Equals("GET", StringComparison.Ordinal))
            return null;

        var target = parts[1];
        var q = target.IndexOf('?', StringComparison.Ordinal);
        var requestPath = q < 0 ? target : target[..q];
        if (!requestPath.Equals(path, StringComparison.Ordinal))
            return null;

        return ParseQuery(q < 0 ? "" : target[(q + 1)..]);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        try
        {
            // Keeps answering (410 once done) until disposed, so a late browser request never hangs.
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException) when (!cancellationToken.IsCancellationRequested)
                {
                    // One failed accept (e.g. a connection reset before it was taken) must not end the listener.
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!_handlers.Wait(0))
                {
                    client.Dispose(); // a flood of connections: refuse instead of queueing
                    continue;
                }

                _ = HandleClientAsync(client, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Listener stopped, or the wait already finished.
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken listenerToken)
    {
        try
        {
            using (client)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(listenerToken);
                timeout.CancelAfter(ReadTimeout);
                var stream = client.GetStream();
                var requestLine = await ReadRequestLineAsync(stream, timeout.Token).ConfigureAwait(false);
                if (requestLine is null)
                {
                    await WriteAsync(stream, "400 Bad Request", Page("Bad request", "")).ConfigureAwait(false);
                    return;
                }

                var result = ParseRequestLine(requestLine, _path);
                var expected = _expectedState;
                if (_done.Task.IsCompleted)
                {
                    // One-shot: a late or second callback is discarded.
                    await WriteAsync(stream, "410 Gone", Page("Sign-in already finished", "You can close this tab.")).ConfigureAwait(false);
                }
                else if (result is null)
                {
                    await WriteAsync(stream, "404 Not Found", Page("Not found", "")).ConfigureAwait(false);
                }
                else if ((expected is null && RequireState)
                    || (expected is not null && !string.Equals(result.State, expected, StringComparison.Ordinal)))
                {
                    // Not our transaction (a stray or forged request): refuse and keep waiting for the real one.
                    await WriteAsync(stream, "400 Bad Request", Page("Sign-in failed", "This request does not belong to the sign-in in progress.")).ConfigureAwait(false);
                }
                else if (result.Ok)
                {
                    await WriteAsync(stream, "200 OK", Page("Signed in", "You can close this tab and return to Dyson.")).ConfigureAwait(false);
                    _done.TrySetResult(result);
                }
                else
                {
                    // Fixed text: the query (error, state) is never reflected into the page.
                    await WriteAsync(
                        stream,
                        "400 Bad Request",
                        Page("Sign-in failed", $"{_productLabel} sign-in did not complete. Return to Dyson and try again.")).ConfigureAwait(false);
                    _done.TrySetResult(result);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // A dropped, slow or cancelled browser connection is not the sign-in result.
        }
        finally
        {
            _handlers.Release();
        }
    }

    /// <summary>Reads request line plus headers (up to 8 KiB, until the blank line) and returns the request line; null when malformed or too large.</summary>
    private static async Task<string?> ReadRequestLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestBytes];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
            if (Encoding.ASCII.GetString(buffer, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var head = Encoding.ASCII.GetString(buffer, 0, total);
                return head[..head.IndexOf("\r\n", StringComparison.Ordinal)];
            }
        }

        return null; // closed early, or the headers did not fit in 8 KiB
    }

    private static string Page(string title, string body) =>
        $"<!doctype html><meta charset=\"utf-8\"><title>{title}</title><p>{title}.</p><p>{body}</p>";

    private static async Task WriteAsync(Stream stream, string status, string html)
    {
        var body = Encoding.UTF8.GetBytes(html);
        var head = $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
        await stream.WriteAsync(body).ConfigureAwait(false);
    }

    private async Task StopAsync()
    {
        var cts = _cts;
        _cts = null;
        if (cts is not null)
            await cts.CancelAsync().ConfigureAwait(false); // cancels the accept loop and every handler
        _listener?.Stop();
        _listener = null;
        cts?.Dispose();
    }
}
