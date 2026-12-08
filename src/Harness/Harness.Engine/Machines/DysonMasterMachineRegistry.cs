using System.Collections.Concurrent;

namespace DysonHarness;

/// <summary>
/// The local machine plus every registered remote one. Process-wide (shared by all circuits).
/// Connect / disconnect / forget arrive with the remote machine type; this only holds and looks up.
/// </summary>
public sealed class DysonMasterMachineRegistry
{
    public const string UnknownMachineError = "unknown_machine";

    private readonly ConcurrentDictionary<Guid, (IDysonMasterMachine Machine, Action<DysonMachineConnectionState> Handler)> _remotes = new();

    public DysonMasterMachineRegistry(DysonLocalMasterMachine local)
    {
        Local = local ?? throw new ArgumentNullException(nameof(local));
    }

    public DysonLocalMasterMachine Local { get; }

    /// <summary>Raised after a machine is registered or unregistered and whenever a registered machine's state changes.</summary>
    public event Action? Changed;

    /// <summary>The local machine followed by the remote machines whose state is <see cref="DysonMachineConnectionState.Connected"/>.</summary>
    public IReadOnlyList<IDysonMasterMachine> Connected =>
    [
        Local,
        .. _remotes.Values.Select(r => r.Machine).Where(m => m.State == DysonMachineConnectionState.Connected).OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase),
    ];

    /// <summary>Every registered remote machine in any state.</summary>
    public IReadOnlyList<IDysonMasterMachine> Remotes =>
        _remotes.Values.Select(r => r.Machine).OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    public Result<IDysonMasterMachine, string> Get(DysonMachineId id)
    {
        if (id.IsLocal)
            return Result<IDysonMasterMachine, string>.AsValue(Local);
        return _remotes.TryGetValue(id.PeerId, out var entry)
            ? Result<IDysonMasterMachine, string>.AsValue(entry.Machine)
            : Result<IDysonMasterMachine, string>.AsError(UnknownMachineError);
    }

    /// <summary>Adds (or replaces) a remote machine. Only remote machines register; the local one is built in.</summary>
    public VoidResult<string> Register(IDysonMasterMachine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (!machine.IsRemote || machine.Id.IsLocal)
            return VoidResult<string>.AsError("Only a remote machine can be registered.");

        void OnState(DysonMachineConnectionState _) => Changed?.Invoke();
        var peerId = machine.Id.PeerId;
        if (_remotes.TryRemove(peerId, out var previous))
            previous.Machine.StateChanged -= previous.Handler;

        _remotes[peerId] = (machine, OnState);
        machine.StateChanged += OnState;
        Changed?.Invoke();
        return VoidResult<string>.Success;
    }

    public VoidResult<string> Unregister(Guid peerId)
    {
        if (!_remotes.TryRemove(peerId, out var entry))
            return VoidResult<string>.AsError(UnknownMachineError);

        entry.Machine.StateChanged -= entry.Handler;
        Changed?.Invoke();
        return VoidResult<string>.Success;
    }
}
