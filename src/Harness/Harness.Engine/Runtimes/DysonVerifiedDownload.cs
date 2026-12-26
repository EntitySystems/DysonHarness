using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace DysonHarness;

/// <summary>
/// Pinned-hash HTTPS download (plan 558 §6): streams to <c>{dest}.part</c> while hashing, enforces the
/// pinned size, and moves to <c>dest</c> only when size and SHA-256 match. The <c>.part</c> file is
/// deleted on every failure and on cancel.
/// </summary>
public static class DysonVerifiedDownload
{
    public const string CancelledMessage = "Install cancelled.";

    private const int BufferSize = 81_920;
    private const long ProgressBytes = 256 * 1024;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    /// <param name="allowedUrlPrefix">The URL must start with this https prefix (e.g. the pinned release folder).</param>
    public static async Task<VoidResult<string>> DownloadAsync(
        HttpClient http,
        string url,
        string allowedUrlPrefix,
        long expectedSize,
        string expectedSha256,
        string destPath,
        IProgress<DysonDownloadProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (string.IsNullOrEmpty(allowedUrlPrefix)
            || !allowedUrlPrefix.StartsWith("https://", StringComparison.Ordinal)
            || string.IsNullOrEmpty(url)
            || !url.StartsWith(allowedUrlPrefix, StringComparison.Ordinal)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
        {
            return VoidResult<string>.AsError($"Refusing to download '{url}': only {allowedUrlPrefix}… over HTTPS is allowed.");
        }

        if (expectedSize <= 0)
            return VoidResult<string>.AsError("A pinned download needs an expected size.");
        if (!IsSha256Hex(expectedSha256))
            return VoidResult<string>.AsError("A pinned download needs a 64-character SHA-256.");

        var fileName = Path.GetFileName(uri.AbsolutePath);
        var part = destPath + ".part";
        var ok = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destPath))!);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (request.Headers.UserAgent.Count == 0 && http.DefaultRequestHeaders.UserAgent.Count == 0)
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("DysonHarness", "1.0"));

            using var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            // Redirects (GitHub → objects.githubusercontent.com) must stay on https.
            if (response.RequestMessage?.RequestUri is { } final && final.Scheme != Uri.UriSchemeHttps)
                return VoidResult<string>.AsError($"Download of {fileName} was redirected off HTTPS; the download was discarded.");

            if (!response.IsSuccessStatusCode)
                return VoidResult<string>.AsError($"Download of {fileName} failed: HTTP {(int)response.StatusCode}.");

            if (response.Content.Headers.ContentLength is { } announced && announced != expectedSize)
            {
                return VoidResult<string>.AsError(
                    $"Unexpected size for {fileName}: expected {expectedSize:N0} bytes, the server announced {announced:N0}; the download was discarded.");
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dest = new FileStream(
                             part, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[BufferSize];
                long lastReported = 0;
                var sinceReport = Stopwatch.StartNew();
                while (true)
                {
                    var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    received += read;
                    if (received > expectedSize)
                    {
                        return VoidResult<string>.AsError(
                            $"Unexpected size for {fileName}: more than the pinned {expectedSize:N0} bytes; the download was discarded.");
                    }

                    hash.AppendData(buffer, 0, read);
                    await dest.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                    if (progress is not null
                        && (received - lastReported >= ProgressBytes || sinceReport.Elapsed >= ProgressInterval))
                    {
                        lastReported = received;
                        sinceReport.Restart();
                        progress.Report(new DysonDownloadProgress(received, expectedSize, (double)received / expectedSize));
                    }
                }
            }

            if (received != expectedSize)
            {
                return VoidResult<string>.AsError(
                    $"Unexpected size for {fileName}: expected {expectedSize:N0} bytes, received {received:N0}; the download was discarded.");
            }

            var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                return VoidResult<string>.AsError($"Checksum mismatch for {fileName}; the download was discarded.");

            File.Move(part, destPath, overwrite: true);
            ok = true;
            progress?.Report(new DysonDownloadProgress(received, expectedSize, 1.0));
            return VoidResult<string>.Success;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return VoidResult<string>.AsError(CancelledMessage);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // OperationCanceledException without our token = HttpClient timeout.
            return VoidResult<string>.AsError($"Download of {fileName} failed: {ex.Message}", ex);
        }
        finally
        {
            if (!ok)
                TryDelete(part);
        }
    }

    internal static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort; a stale .part is overwritten by the next attempt
        }
    }
}
