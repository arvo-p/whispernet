namespace Whispernet.Core;

/// <summary>
/// In-memory state of an account's trustedPeer graph, used by messaging and organic mesh overlays (e.g. App.Feed).
/// </summary>
public sealed class TrustedPeerGraphState
{
    public AuthorId SelfAuthorId { get; }
    public ulong MaxLogicalClock { get; set; }
    public Dictionary<AuthorId, TrustedPeerEntry> Entries { get; } = new();

    public TrustedPeerGraphState(AuthorId selfAuthorId, ulong maxLogicalClock = 0)
    {
        SelfAuthorId = selfAuthorId;
        MaxLogicalClock = maxLogicalClock;
    }

    public TrustedPeerStatus GetStatus(AuthorId peerAuthorId)
        => Entries.TryGetValue(peerAuthorId, out TrustedPeerEntry? entry)
            ? entry.Status
            : TrustedPeerStatus.None;

    public bool IsTrustedPeer(AuthorId peerAuthorId)
        => GetStatus(peerAuthorId) == TrustedPeerStatus.Accepted;

    public IReadOnlyList<TrustedPeerEntry> GetByStatus(TrustedPeerStatus status)
        => Entries.Values
            .Where(e => e.Status == status)
            .OrderBy(static e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public IReadOnlyList<TrustedPeerEntry> GetAcceptedTrustedPeers()
        => GetByStatus(TrustedPeerStatus.Accepted);

    public IReadOnlyList<TrustedPeerEntry> GetIncomingRequests()
        => GetByStatus(TrustedPeerStatus.PendingIncoming);

    public IReadOnlyList<TrustedPeerEntry> GetOutgoingRequests()
        => GetByStatus(TrustedPeerStatus.PendingOutgoing);

    public IReadOnlyList<NodeId> GetTrustedPeerEndpoints(NodeId selfNodeId)
        => Entries.Values
            .Where(e => e.Status == TrustedPeerStatus.Accepted && e.LastKnownNodeId is NodeId nid && nid != selfNodeId)
            .Select(static e => e.LastKnownNodeId!.Value)
            .Distinct()
            .ToList();
}
