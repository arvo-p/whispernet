namespace Whispernet.Core;

/// <summary>
/// Centralized configuration for connection saturation control (Hot/Cold groups),
/// peer availability preferences (<see cref="PeerAvailabilityState"/>),
/// and <see cref="PeerAvailabilityState.HybernatingMode"/> daemon group relaying/buffering.
/// </summary>
public sealed record ConnectionBudgetConfig
{
    public static ConnectionBudgetConfig Default { get; } = new();

    // --- Hot / Cold Connection Budget (GroupMeshService) ---
    public int MaxHotGroups { get; init; } = 10;
    public int ColdActiveViewSize { get; init; } = 2;
    public TimeSpan HotIdleTimeout { get; init; } = TimeSpan.FromMinutes(30);

    // --- Peer Availability & ActiveView Selection ---
    /// <summary>
    /// Maximum number of HybernatingMode peers kept in a group's ActiveView before
    /// the connecting peer looks elsewhere for Open peers.
    /// </summary>
    public int MaxHybernatingPeersInActiveView { get; init; } = 2;

    // --- Daemon HybernatingMode Group Relay & SQLite Buffer ---
    public int MaxHybernatingRelayPeersPerGroup { get; init; } = 3;

    /// <summary>
    /// Outbound relay rate limit per group per 10 seconds (does NOT restrict inbound reception/buffering).
    /// </summary>
    public int HybernatingGroupRelayRateLimitPer10s { get; init; } = 20;

    public int MaxBufferedGroupPacketsPerGroup { get; init; } = 50;
    public TimeSpan BufferedGroupPacketTtl { get; init; } = TimeSpan.FromHours(24);
    public int RelayDedupCacheMaxEntries { get; init; } = 512;
    public TimeSpan RelayDedupTtl { get; init; } = TimeSpan.FromMinutes(10);

    // --- Daemon Group Peer Discovery & Referral ---
    public int MaxReferredPeersPerResponse { get; init; } = 6;
    public TimeSpan OnlinePeerRecencyWindow { get; init; } = TimeSpan.FromMinutes(15);
}
