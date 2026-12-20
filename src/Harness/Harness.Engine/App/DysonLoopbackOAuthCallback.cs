// Generalised from the ChatGPT Codex callback (router-for-me/CLIProxyAPI, MIT; see THIRD-PARTY-NOTICES.md).
// Bind is 127.0.0.1 only (never all interfaces, never "localhost" / IPv6): the redirect is loopback-only.

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DysonHarness;

/// <summary>What the browser (or a pasted redirect URL) delivered to the loopback redirect.</summary>
public sealed record DysonLoopbackOAuthResult(bool Ok, string? Code, string? State, string? Iss, string? Error);

/// <summary>
/// One-shot loopback OAuth redirect listener: <c>GET {path}</c> on <c>127.0.0.1:{port}</c> only (port 0 = ephemeral).
/// Replies with a fixed page that never echoes query values, and stops after the first complete result.
/// <see cref="Start"/> must be called off the Blazor circuit.
/// </summary>
public sealed class DysonLoopbackOAuthCallback : IAsyncDisposable
{
    private readonly Func<Result<TcpListener, string>> _tryBind;
    private readonly string _path;
    private readonly string _productLabel;
    private readonly TaskCompletionSource<DysonLoopbackOAuthResult> _done =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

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
        _ = AcceptLoopAsync(_cts.Token);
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
            listener.Start();
            return Result<TcpListener, string>.AsValue(listener);
        }
        catch (SocketException ex)
        {
            return Result<TcpListener, string>.AsError(describe(ex));
        }
    }

    /// <summary>Parses the query of a redirect (full URL or request target) into a result. <c>error</c> fails.</summary>
    public static DysonLoopbackOAuthResult ParseQuery(string? query)
    {
        string? code = null, state = null, iss = null, error = null;
        foreach (var pair in (query ?? "").TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            switch (key)
            {
                case "code": code = value; break;
                case "state": state = value; break;
                case "iss": iss = value; break;
                case "error": error = value; break;
            }
        }

        if (!string.IsNullOrEmpty(error))
            return new DysonLoopbackOAuthResult(false, null, state, iss, error);
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state))
            return new DysonLoopbackOAuthResult(false, null, state, iss, "missing code or state");

        return new DysonLoopbackOAuthResult(true, code, state, iss, null);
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

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        var listener = _listener;
        if (listener is null)
            return;

        try
        {
            // Keeps answering (410 once done) until disposed, so a late browser request never hangs.
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                _ = HandleClientAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Listener stopped, or the wait already finished.
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync().ConfigureAwait(false) ?? "";
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync().ConfigureAwait(false)))
                {
                    // Drain headers. The redirect is a GET with no body.
                }

                var result = ParseRequestLine(requestLine, _path);
                if (_done.Task.IsCompleted)
                {
                    // One-shot: a late or second callback is discarded.
                    await WriteAsync(stream, "410 Gone", Page("Sign-in already finished", "You can close this tab.")).ConfigureAwait(false);
                }
                else if (result is null)
                {
                    await WriteAsync(stream, "404 Not Found", Page("Not found", "")).ConfigureAwait(false);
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
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                // A dropped browser connection is not the sign-in result.
            }
        }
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
        _cts?.Cancel();
        _listener?.Stop();
        _listener = null;
        if (_cts is not null)
            await _cts.CancelAsync().ConfigureAwait(false);
        _cts?.Dispose();
        _cts = null;
    }
}
