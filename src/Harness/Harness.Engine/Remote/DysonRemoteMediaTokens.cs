using System.Security.Cryptography;

namespace DysonHarness;

/// <summary>What a media token grants (C32): one file of one work directory, for one device.</summary>
public sealed record DysonRemoteMediaEntry(Guid DeviceId, Guid WorkDirectoryId, string RelativePath, string Kind);

/// <summary>
/// Opaque media tokens for <c>GET /api/remote/media/{token}</c>: 32 random bytes, base64url. Sliding 15 min (renewed on each
/// successful lookup), absolute 12 h, LRU bound 2,000. A token is only valid for the device it was minted for.
/// ponytail: in memory, so tokens are lost when the PC restarts (clients call GetWorkFile again once on a 404); one lock, O(1) per call.
/// </summary>
public sealed class DysonRemoteMediaTokens(TimeProvider? clock = null, int capacity = DysonRemoteMediaTokens.DefaultCapacity)
{
    public const int DefaultCapacity = 2000;
    public static readonly TimeSpan SlidingTtl = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan AbsoluteTtl = TimeSpan.FromHours(12);

    private sealed class Node(string token, DysonRemoteMediaEntry entry, DateTimeOffset created)
    {
        public string Token { get; } = token;
        public DysonRemoteMediaEntry Entry { get; } = entry;
        public DateTimeOffset Created { get; } = created;
        public DateTimeOffset LastUsed { get; set; } = created;
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<Node>> _byToken = new(StringComparer.Ordinal);
    private readonly Dictionary<DysonRemoteMediaEntry, LinkedListNode<Node>> _byEntry = new();
    private readonly LinkedList<Node> _lru = new(); // first = most recently used

    public int Count
    {
        get { lock (_gate) return _byToken.Count; }
    }

    public string Mint(Guid deviceId, Guid workDirectoryId, string relativePath, string kind)
    {
        var entry = new DysonRemoteMediaEntry(deviceId, workDirectoryId, relativePath, kind);
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            // Re-minting on every A2UI push must not churn the LRU (and evict tokens a player is streaming): reuse a live token.
            if (_byEntry.TryGetValue(entry, out var live))
            {
                if (now - live.Value.LastUsed <= SlidingTtl && now - live.Value.Created <= AbsoluteTtl)
                {
                    live.Value.LastUsed = now;
                    _lru.Remove(live);
                    _lru.AddFirst(live);
                    return live.Value.Token;
                }

                Drop(live);
            }

            var token = Base64Url(RandomNumberGenerator.GetBytes(32));
            var linked = _lru.AddFirst(new Node(token, entry, now));
            _byToken[token] = linked;
            _byEntry[entry] = linked;
            while (_byToken.Count > Math.Max(1, capacity) && _lru.Last is { } oldest)
                Drop(oldest);

            return token;
        }
    }

    private void Drop(LinkedListNode<Node> linked)
    {
        _lru.Remove(linked);
        _byToken.Remove(linked.Value.Token);
        _byEntry.Remove(linked.Value.Entry);
    }

    /// <summary>True (and the sliding window renewed) for a live token of <paramref name="deviceId"/>. Another device's token is a plain miss.</summary>
    public bool TryGet(string? token, Guid deviceId, out DysonRemoteMediaEntry entry)
    {
        entry = null!;
        if (string.IsNullOrEmpty(token))
            return false;

        lock (_gate)
        {
            if (!_byToken.TryGetValue(token, out var linked) || linked.Value.Entry.DeviceId != deviceId)
                return false;

            var node = linked.Value;
            var now = _clock.GetUtcNow();
            if (now - node.LastUsed > SlidingTtl || now - node.Created > AbsoluteTtl)
            {
                Drop(linked);
                return false;
            }

            node.LastUsed = now;
            _lru.Remove(linked);
            _lru.AddFirst(linked);
            entry = node.Entry;
            return true;
        }
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
