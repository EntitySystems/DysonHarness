namespace DysonHarness;

// A peer's republished hub pushes. All are published on DysonBusScopes.RemotePeer(peerId) (the local machine uses Guid.Empty).

/// <summary>A pushed <see cref="TurnDto"/> of <paramref name="SessionId"/> on peer <paramref name="PeerId"/>.</summary>
public sealed record DysonRemoteTurnUpsertedEvent(Guid PeerId, Guid SessionId, TurnDto Turn) : IDysonMessageBusEvent;

public sealed record DysonRemoteSessionStatusEvent(Guid PeerId, Guid SessionId, SessionStatusDto Status) : IDysonMessageBusEvent;

/// <summary>Full agent tree snapshot of the Meta root <paramref name="SessionId"/>.</summary>
public sealed record DysonRemoteMetaAgentsEvent(Guid PeerId, Guid SessionId, MetaAgentsDto Agents) : IDysonMessageBusEvent;

/// <summary>Full plan list of the Meta root <paramref name="SessionId"/>'s work directory.</summary>
public sealed record DysonRemotePlansEvent(Guid PeerId, Guid SessionId, IReadOnlyList<PlanDto> Plans) : IDysonMessageBusEvent;

/// <summary>Full scratch list (C40) of <paramref name="WorkDirectoryId"/> on the peer, newest first.</summary>
public sealed record DysonRemoteScratchEvent(Guid PeerId, Guid WorkDirectoryId, IReadOnlyList<ScratchFileSummaryDto> Files) : IDysonMessageBusEvent;

/// <summary>HUD (C45) of the Meta root <paramref name="SessionId"/>; null means no HUD (never written or deleted).</summary>
public sealed record DysonRemoteMetaHudEvent(Guid PeerId, Guid SessionId, DysonRemoteMetaHud? Hud) : IDysonMessageBusEvent;

public sealed record DysonRemoteMachineStateEvent(Guid PeerId, DysonMachineConnectionState State) : IDysonMessageBusEvent;
