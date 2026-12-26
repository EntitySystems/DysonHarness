namespace DysonHarness;

/// <summary>
/// Whether someone is using Dyson on this PC right now (C46): any Blazor circuit (desktop window or a localhost tab) reporting
/// itself focused within <see cref="Ttl"/>. Circuits heartbeat every <see cref="HeartbeatInterval"/> while focused, so a crashed
/// window or a dropped circuit ages out. <see cref="Changed"/> fires only on transitions, outside the lock.
/// ponytail: one lock, linear sweep over a handful of circuit keys; a timer ticks every 5 s for the life of the process.
/// </summary>
public sealed class DysonDesktopPresence : IDisposable
{
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private volatile bool _active;

    public DysonDesktopPresence(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _timer = _time.CreateTimer(_ => Sweep(), null, SweepInterval, SweepInterval);
    }

    /// <summary>Any circuit focused and fresh (last report within <see cref="Ttl"/>) as of the last report or sweep.</summary>
    public bool IsActive => _active;

    /// <summary>Raised only when <see cref="IsActive"/> flips, on the reporting or timer thread, outside any lock.</summary>
    public event Action<bool>? Changed;

    /// <summary>Focused stores/refreshes the circuit now; not focused removes it.</summary>
    public void Report(string circuitKey, bool focused)
    {
        ArgumentNullException.ThrowIfNull(circuitKey);
        Update(circuitKey, focused);
    }

    /// <summary>Circuit disposed or its JS failed.</summary>
    public void Remove(string circuitKey)
    {
        ArgumentNullException.ThrowIfNull(circuitKey);
        Update(circuitKey, false);
    }

    /// <summary>Drops stale keys (timer and tests).</summary>
    public void Sweep() => Update(null, false);

    public void Dispose() => _timer.Dispose();

    private void Update(string? key, bool focused)
    {
        bool now;
        lock (_gate)
        {
            var at = _time.GetUtcNow();
            if (key is not null)
            {
                if (focused)
                    _seen[key] = at;
                else
                    _seen.Remove(key);
            }

            foreach (var stale in _seen.Where(p => at - p.Value > Ttl).Select(p => p.Key).ToList())
                _seen.Remove(stale);

            now = _seen.Count > 0;
            if (now == _active)
                return;
            _active = now;
        }

        Changed?.Invoke(now);
    }
}
