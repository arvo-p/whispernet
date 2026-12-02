using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Whispernet.Core;
using Whispernet.Transport.Iroh;

namespace Whispernet.App.Messaging;

/// <summary>
/// Message applicatif échangé dans une conversation ou un groupe.
/// </summary>
public sealed record DirectChatMessage(
    string ConversationId,
    NodeId SenderId,
    string SenderName,
    string Content,
    DateTimeOffset SentAtUtc,
    AuthorId? AuthorId = null);

/// <summary>
/// Charge utile d'échange anti-entropie d'un groupe : manifeste courant + registre complet des membres.
/// </summary>
public sealed record GroupRosterSyncPayload(
    GroupManifest Manifest,
    IReadOnlyList<ModerationAction> MemberActions,
    NodeId? SenderNodeId = null,
    IReadOnlyDictionary<string, string>? MemberDisplayNames = null);

public enum GroupWirePacketKind
{
    None = 0,
    Chat = 1,
    JoinRequest = 2,
    RosterSync = 3,
    ModerationAction = 4,
    DagSyncRequest = 5,
    DagSyncBatch = 6,
    DirectMessage = 7,
    DirectMessageAck = 8,
    TypingIndicator = 9,
    DtnBundle = 10,
    DtnTagQuery = 11,
    TrustedPeerRequest = 12,
    TrustedPeerResponse = 13,
    TrustedPeerRemove = 14,
    OrganicAppPayload = 15,
    HashcashChallenge = 16,
    TrustedPeerPacketAck = 17,
    MutualTrustedPeerSync = 18
}

public sealed record OrganicAppPacket(
    string AppId,
    AuthorId SenderAuthorId,
    string PayloadJson,
    DateTimeOffset SentAtUtc);

public sealed record ChatDagSyncRequest(
    GroupId GroupId,
    NodeId RequesterNodeId,
    IReadOnlyList<string> KnownHeadIds,
    ChannelId? ChannelId = null,
    int? MaxMessages = null,
    ulong? SinceTimestampMs = null);

public sealed record ChatDagSyncBatch(
    GroupId GroupId,
    int BatchIndex,
    int TotalBatches,
    IReadOnlyList<ChatEvent> Events,
    NodeId? SenderNodeId = null,
    ChannelId? ChannelId = null);

/// <summary>
/// Enveloppe réseau multiplexée sur Iroh QUIC pour les messages de chat, demandes d'admission et synchro de groupe.
/// StreamId 0x02 est réservé à la synchronisation topologique par lots du DAG.
/// </summary>
public sealed record GroupWirePacket(
    GroupWirePacketKind Kind,
    DirectChatMessage? Chat = null,
    JoinApprovalRequest? JoinRequest = null,
    GroupRosterSyncPayload? SyncPayload = null,
    ModerationAction? ModerationAction = null,
    ChatDagSyncRequest? DagSyncRequest = null,
    ChatDagSyncBatch? DagSyncBatch = null,
    byte StreamId = 0x01,
    DirectMessageEnvelope? DirectMessage = null,
    DirectMessageAck? DirectMessageAck = null,
    TypingIndicatorPacket? TypingIndicator = null,
    DtnBundle? DtnBundle = null,
    DtnTagQuery? DtnTagQuery = null,
    TrustedPeerRequestPacket? TrustedPeerRequest = null,
    TrustedPeerResponsePacket? TrustedPeerResponse = null,
    TrustedPeerRemovePacket? TrustedPeerRemove = null,
    OrganicAppPacket? OrganicApp = null,
    HashcashStamp? Hashcash = null,
    HashcashChallengePacket? HashcashChallenge = null,
    TrustedPeerPacketAck? TrustedPeerPacketAck = null,
    MutualTrustedPeerSyncPacket? MutualTrustedPeerSync = null);

/// <summary>
/// Service unifié de messagerie de groupe avec topologie adaptative :
/// maillage 1-on-1 direct jusqu'à 16 pairs, puis bascule automatique vers Plumtree
/// (<c>ceil(ln(N)) + 2</c> connexions actives) avec hystérésis (repli sous 12 pairs),
/// gouvernance CRDT, échange de la liste des membres et comptage de références QUIC multi-groupes.
/// </summary>
public sealed class GroupMeshService
{
    public const byte DagSyncStreamId = 0x02;
    public const byte DirectMessageStreamId = 0x03;
    public const byte TrustedPeerStreamId = 0x04;
    public const int MaxWirePayloadBytes = 2 * 1024 * 1024;
    public const string TrustedPeerMeshConversationId = "__whispernet_organic_trusted_peers__";
    public const int DefaultMaxHotGroups = 10;
    public const int DefaultColdActiveViewSize = 2;
    public static readonly TimeSpan DefaultHotIdleTimeout = TimeSpan.FromMinutes(30);

    private readonly IMeshTransport _transport;
    private readonly IPeerCacheRepository? _peerCache;
    private readonly int _maxHotGroups;
    private readonly int _coldActiveViewSize;
    private readonly TimeSpan _hotIdleTimeout;
    private readonly ConcurrentDictionary<string, NodeState> _conversations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GroupGovernanceState> _groupGovernance = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GroupActivityState> _groupStates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _groupLastActivityUtc = new(StringComparer.Ordinal);
    private readonly object _saturationLock = new();
    private readonly HashcashRateLimiterState _rateLimiterState = new();
    private readonly object _rateLimitLock = new();

    public event Action<DirectChatMessage>? MessageReceived;
    public event Action<JoinApprovalRequest>? JoinRequestReceived;
    public event Action<GroupRosterSyncPayload>? RosterSyncReceived;
    public event Action<ModerationAction>? ModerationActionReceived;
    public event Action<ChatDagSyncRequest>? DagSyncRequestReceived;
    public event Action<ChatDagSyncBatch>? DagSyncBatchReceived;
    public event Action<DirectMessageEnvelope>? DirectMessageReceived;
    public event Action<DirectMessageAck>? DirectMessageAckReceived;
    public event Action<TypingIndicatorPacket>? TypingIndicatorReceived;
    public event Action<DtnBundle>? DtnBundleReceived;
    public event Action<DtnTagQuery>? DtnTagQueryReceived;
    public event Action<TrustedPeerRequestPacket>? TrustedPeerRequestReceived;
    public event Action<TrustedPeerResponsePacket>? TrustedPeerResponseReceived;
    public event Action<TrustedPeerRemovePacket>? TrustedPeerRemoveReceived;
    public event Action<TrustedPeerPacketAck>? TrustedPeerPacketAckReceived;
    public event Action<MutualTrustedPeerSyncPacket>? MutualTrustedPeerSyncReceived;
    public event Action<OrganicAppPacket>? OrganicAppPacketReceived;
    public event Action<HashcashChallengePacket>? HashcashChallengeReceived;
    public event Action<string, string>? SpamViolationDetected;

    /// <summary>
    /// Optional provider returning known display names (<c>AuthorId.Value -> Username</c>) for members
    /// of a group so joining peers learn existing members' names during <see cref="GroupRosterSyncPayload"/>.
    /// </summary>
    public Func<GroupId, IReadOnlyDictionary<string, string>>? MemberDisplayNamesProvider { get; set; }

    /// <summary>
    /// Raised when a group transitions between <see cref="GroupActivityState.Hot"/> and <see cref="GroupActivityState.Cold"/>
    /// to prevent connection saturation across many groups.
    /// </summary>
    public event Action<GroupId, GroupActivityState>? GroupStateChanged;

    public GroupMeshService(
        IMeshTransport transport,
        IPeerCacheRepository? peerCache = null,
        int maxHotGroups = DefaultMaxHotGroups,
        int coldActiveViewSize = DefaultColdActiveViewSize,
        TimeSpan? hotIdleTimeout = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _peerCache = peerCache;
        _maxHotGroups = Math.Max(1, maxHotGroups);
        _coldActiveViewSize = Math.Max(0, coldActiveViewSize);
        _hotIdleTimeout = hotIdleTimeout is { TotalMilliseconds: > 0 } t ? t : DefaultHotIdleTimeout;
    }

    /// <summary>
    /// Enregistre ou met à jour la liste des participants d'une conversation ou d'un groupe
    /// en utilisant <see cref="HyParViewConfig.AdaptiveGroupDefaults"/>.
    /// </summary>
    public void RegisterConversation(string conversationId, IEnumerable<NodeId> memberIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);

        var distinctMembers = memberIds
            .Where(id => id != _transport.SelfId)
            .Distinct()
            .ToHashSet();

        var nodeState = new NodeState(_transport.SelfId, NodeRole.Peer, HyParViewConfig.AdaptiveGroupDefaults);
        foreach (NodeId member in distinctMembers)
        {
            nodeState.HyParView.ActiveView.Add(member);
        }

        var actions = new List<OutAction>();
        HyParViewEngine.TrimActiveViewToEffectiveCapacity(nodeState.HyParView, actions, Random.Shared);
        foreach (NodeId activePeer in nodeState.HyParView.ActiveView)
        {
            nodeState.Plumtree.EagerPeers.Add(activePeer);
        }

        _conversations[conversationId] = nodeState;
    }

    /// <summary>
    /// Enregistre un groupe gouverné (manifeste + liste d'admis CRDT) et initialise son overlay adaptatif.
    /// </summary>
    public void RegisterGroup(GroupGovernanceState governanceState, IEnumerable<NodeId>? bootstrapPeers = null)
    {
        ArgumentNullException.ThrowIfNull(governanceState);
        string key = governanceState.GroupId.Value;
        _groupGovernance[key] = governanceState;

        var members = new HashSet<NodeId>(governanceState.GetRoomMemberEndpoints(_transport.SelfId));
        var evictedBannedPeers = new List<NodeId>();
        if (_conversations.TryGetValue(key, out NodeState? existingState))
        {
            foreach (NodeId existingPeer in existingState.HyParView.ActiveView)
            {
                if (IsNodeBannedInGroup(governanceState, existingPeer))
                {
                    evictedBannedPeers.Add(existingPeer);
                }
                else
                {
                    members.Add(existingPeer);
                }
            }
        }
        if (bootstrapPeers is not null)
        {
            foreach (NodeId peer in bootstrapPeers)
            {
                if (!IsNodeBannedInGroup(governanceState, peer))
                {
                    members.Add(peer);
                }
            }
        }

        RegisterConversation(key, members);
        MarkGroupHotInternal(governanceState.GroupId, alreadyRegistered: true);

        foreach (NodeId bannedPeer in evictedBannedPeers)
        {
            if (_conversations.TryGetValue(key, out NodeState? updatedState))
            {
                updatedState.HyParView.PassiveView.Remove(bannedPeer);
            }
            if (ShouldClosePhysicalConnection(bannedPeer, key))
            {
                _transport.CloseConnection(bannedPeer);
            }
        }
    }

    public bool IsNodeBannedInGroup(GroupGovernanceState govState, NodeId nodeId)
    {
        ArgumentNullException.ThrowIfNull(govState);
        if (govState.GetRoomMemberEndpoints(_transport.SelfId).Contains(nodeId))
        {
            return false;
        }

        foreach ((AuthorId authorId, ModerationAction action) in govState.MemberStates)
        {
            if (action.TargetLastKnownNodeId == nodeId &&
                govState.GetMemberStatus(authorId) == MemberStatus.Banned)
            {
                return true;
            }
        }

        foreach ((AuthorId authorId, NodeId knownNode) in govState.KnownAuthorNodes)
        {
            if (knownNode == nodeId &&
                govState.GetMemberStatus(authorId) == MemberStatus.Banned)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads the current Hot/Cold overlay state of a group (used to prevent connection saturation).
    /// </summary>
    public GroupActivityState GetGroupState(GroupId groupId)
        => _groupStates.TryGetValue(groupId.Value, out GroupActivityState state)
            ? state
            : GroupActivityState.Cold;

    /// <summary>
    /// Returns a snapshot of Hot/Cold states for all registered groups (used to prevent connection saturation).
    /// </summary>
    public IReadOnlyDictionary<GroupId, GroupActivityState> GetAllGroupStates()
    {
        var result = new Dictionary<GroupId, GroupActivityState>(_groupStates.Count);
        foreach ((string gid, GroupActivityState state) in _groupStates)
        {
            result[new GroupId(gid)] = state;
        }
        return result;
    }

    /// <summary>
    /// Promotes a group to <see cref="GroupActivityState.Hot"/> (restoring its full adaptive ActiveView)
    /// and cools excess least-recently-active groups only if Hot groups exceed <see cref="_maxHotGroups"/>
    /// to prevent connection saturation.
    /// </summary>
    public bool SetGroupHot(GroupId groupId)
        => MarkGroupHotInternal(groupId, alreadyRegistered: false);

    private bool MarkGroupHotInternal(GroupId groupId, bool alreadyRegistered)
    {
        string gid = groupId.Value;
        bool transitionedToHot = false;
        var cooledGroups = new List<GroupId>();

        lock (_saturationLock)
        {
            _groupLastActivityUtc[gid] = DateTimeOffset.UtcNow;
            bool wasCold = !_groupStates.TryGetValue(gid, out GroupActivityState prev) || prev == GroupActivityState.Cold;

            if (wasCold)
            {
                if (!alreadyRegistered && _groupGovernance.TryGetValue(gid, out GroupGovernanceState? govState))
                {
                    var members = new HashSet<NodeId>(govState.GetRoomMemberEndpoints(_transport.SelfId));
                    if (_conversations.TryGetValue(gid, out NodeState? existingState))
                    {
                        foreach (NodeId p in existingState.HyParView.ActiveView)
                        {
                            members.Add(p);
                        }
                        foreach (NodeId p in existingState.HyParView.PassiveView)
                        {
                            members.Add(p);
                        }
                    }
                    RegisterConversation(gid, members);
                }

                _groupStates[gid] = GroupActivityState.Hot;
                transitionedToHot = true;
            }

            // Never create dormant groups when total Hot groups <= _maxHotGroups
            cooledGroups.AddRange(EnforceHotGroupLimitLocked(excludeGroupId: gid, nowUtc: null));
        }

        if (transitionedToHot)
        {
            GroupStateChanged?.Invoke(groupId, GroupActivityState.Hot);
        }

        foreach (GroupId cooled in cooledGroups)
        {
            GroupStateChanged?.Invoke(cooled, GroupActivityState.Cold);
        }

        return transitionedToHot;
    }

    /// <summary>
    /// Demotes a group to <see cref="GroupActivityState.Cold"/> to prevent connection saturation,
    /// keeping up to <see cref="_coldActiveViewSize"/> (2) active connections for wake-up traffic
    /// and closing any remaining unshared physical connections.
    /// </summary>
    public bool SetGroupCold(GroupId groupId)
    {
        bool transitioned;
        lock (_saturationLock)
        {
            transitioned = TransitionToColdLocked(groupId.Value);
        }

        if (transitioned)
        {
            GroupStateChanged?.Invoke(groupId, GroupActivityState.Cold);
        }
        return transitioned;
    }

    /// <summary>
    /// Evaluates whether excess groups above <see cref="_maxHotGroups"/> should transition to Cold
    /// to prevent connection saturation. Below <see cref="_maxHotGroups"/>, no groups are made dormant.
    /// </summary>
    public int EvaluateColdTransitions(DateTimeOffset? nowUtc = null)
    {
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        List<GroupId> cooled;
        lock (_saturationLock)
        {
            cooled = EnforceHotGroupLimitLocked(excludeGroupId: null, nowUtc: now);
        }

        foreach (GroupId gid in cooled)
        {
            GroupStateChanged?.Invoke(gid, GroupActivityState.Cold);
        }
        return cooled.Count;
    }

    private List<GroupId> EnforceHotGroupLimitLocked(string? excludeGroupId, DateTimeOffset? nowUtc)
    {
        List<string> hotGroups = _groupStates
            .Where(kv => kv.Value == GroupActivityState.Hot)
            .Select(static kv => kv.Key)
            .ToList();

        if (hotGroups.Count <= _maxHotGroups)
        {
            return new List<GroupId>();
        }

        int excess = hotGroups.Count - _maxHotGroups;
        IEnumerable<string> candidates = hotGroups
            .Where(gid => !string.Equals(gid, excludeGroupId, StringComparison.Ordinal))
            .OrderByDescending(gid => nowUtc is DateTimeOffset n &&
                _groupLastActivityUtc.TryGetValue(gid, out DateTimeOffset last) &&
                (n - last) >= _hotIdleTimeout)
            .ThenBy(gid => _groupLastActivityUtc.TryGetValue(gid, out DateTimeOffset last)
                ? last
                : DateTimeOffset.MinValue);

        var cooled = new List<GroupId>(excess);
        foreach (string gid in candidates.Take(excess))
        {
            if (TransitionToColdLocked(gid))
            {
                cooled.Add(new GroupId(gid));
            }
        }
        return cooled;
    }

    private bool TransitionToColdLocked(string gid)
    {
        if (!_groupStates.TryGetValue(gid, out GroupActivityState cur) || cur == GroupActivityState.Cold)
        {
            return false;
        }

        _groupStates[gid] = GroupActivityState.Cold;

        if (_conversations.TryGetValue(gid, out NodeState? nodeState))
        {
            // Keep up to _coldActiveViewSize (2) active connections, preferring peers already active in other Hot groups
            var hotSharedPeers = new HashSet<NodeId>();
            foreach ((string otherGid, NodeState otherState) in _conversations)
            {
                if (string.Equals(otherGid, gid, StringComparison.Ordinal))
                {
                    continue;
                }
                if (_groupStates.TryGetValue(otherGid, out GroupActivityState st) && st == GroupActivityState.Cold)
                {
                    continue;
                }
                foreach (NodeId p in otherState.HyParView.ActiveView)
                {
                    hotSharedPeers.Add(p);
                }
            }

            List<NodeId> retained = nodeState.HyParView.ActiveView
                .OrderByDescending(p => hotSharedPeers.Contains(p))
                .ThenBy(static p => p.Value, StringComparer.Ordinal)
                .Take(_coldActiveViewSize)
                .ToList();
            var retainedSet = retained.ToHashSet();

            var toEvict = nodeState.HyParView.ActiveView
                .Where(p => !retainedSet.Contains(p))
                .ToList();

            foreach (NodeId peer in toEvict)
            {
                nodeState.HyParView.ActiveView.Remove(peer);
                nodeState.HyParView.PassiveView.Add(peer);
                nodeState.Plumtree.EagerPeers.Remove(peer);
                nodeState.Plumtree.LazyPeers.Remove(peer);
                if (ShouldClosePhysicalConnection(peer, gid))
                {
                    _transport.CloseConnection(peer);
                }
            }
        }

        return true;
    }

    public bool TryGetConversationState(string conversationId, out NodeState? state)
        => _conversations.TryGetValue(conversationId, out state);

    public bool TryGetGroupGovernanceState(GroupId groupId, out GroupGovernanceState? state)
        => _groupGovernance.TryGetValue(groupId.Value, out state);

    /// <summary>
    /// Retourne true uniquement si le pair n'est présent dans la ActiveView d'aucun autre groupe actif
    /// (évite de fermer une connexion QUIC partagée à l'intersection de plusieurs groupes).
    /// </summary>
    public bool ShouldClosePhysicalConnection(NodeId peer, string leavingGroupId)
    {
        foreach ((string groupId, NodeState state) in _conversations)
        {
            if (groupId.Equals(leavingGroupId, StringComparison.Ordinal))
            {
                continue;
            }

            if (state.HyParView.ActiveView.Contains(peer))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Construit le résumé anti-entropie d'un groupe donné (synchronisation strictement par groupe).
    /// </summary>
    public GroupStateDigest BuildGroupDigest(GroupId groupId)
    {
        if (!_groupGovernance.TryGetValue(groupId.Value, out GroupGovernanceState? govState))
        {
            throw new KeyNotFoundException($"Group {groupId} is not registered.");
        }

        return govState.GetDigest();
    }

    /// <summary>
    /// Construit le paquet de synchronisation complet (manifeste + liste des membres admis/modérés).
    /// </summary>
    public GroupRosterSyncPayload BuildSyncPayload(GroupId groupId)
    {
        if (!_groupGovernance.TryGetValue(groupId.Value, out GroupGovernanceState? govState))
        {
            throw new KeyNotFoundException($"Group {groupId} is not registered.");
        }

        // Share current moderator list updates (PromoteModerator / DemoteModerator) BEFORE MemberModeration logs
        List<ModerationAction> orderedActions = govState.GovernanceLog.Values
            .OrderBy(static a => a.Kind is GovernanceActionKind.PromoteModerator or GovernanceActionKind.DemoteModerator ? 0 : 1)
            .ThenBy(static a => a.LamportClock)
            .ToList();

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((AuthorId authorId, string displayName) in govState.KnownAuthorNames)
        {
            if (!string.IsNullOrWhiteSpace(displayName))
            {
                names[authorId.Value] = displayName;
            }
        }
        if (MemberDisplayNamesProvider?.Invoke(groupId) is IReadOnlyDictionary<string, string> extraNames)
        {
            foreach ((string k, string v) in extraNames)
            {
                if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
                {
                    names[k] = v;
                }
            }
        }

        return new GroupRosterSyncPayload(
            govState.CurrentManifest,
            orderedActions,
            _transport.SelfId,
            names);
    }

    /// <summary>
    /// Applique un paquet de synchronisation anti-entropie entrant et met à jour l'overlay du groupe.
    /// </summary>
    public bool ApplySyncPayload(
        GroupRosterSyncPayload payload,
        GroupGovernanceEngine.SignatureVerifier verifySignature,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(payload);

        GroupId groupId = payload.Manifest.GroupId;
        if (!_groupGovernance.TryGetValue(groupId.Value, out GroupGovernanceState? govState))
        {
            if (!GroupGovernanceEngine.TryValidateManifest(payload.Manifest, verifySignature, out error))
            {
                return false;
            }
            govState = new GroupGovernanceState(payload.Manifest);
            _groupGovernance[groupId.Value] = govState;
        }
        else if (payload.Manifest.Version > govState.CurrentManifest.Version)
        {
            if (!GroupGovernanceEngine.TryApplyManifest(govState, payload.Manifest, verifySignature, out error))
            {
                return false;
            }
        }

        if (!govState.CurrentManifest.IsTerminated)
        {
            // Apply moderator list updates (PromoteModerator / DemoteModerator) BEFORE MemberModeration logs
            IEnumerable<ModerationAction> ordered = payload.MemberActions
                .OrderBy(static a => a.Kind is GovernanceActionKind.PromoteModerator or GovernanceActionKind.DemoteModerator ? 0 : 1)
                .ThenBy(static a => a.LamportClock);

            foreach (ModerationAction action in ordered)
            {
                if (!GroupGovernanceEngine.TryApplyModerationAction(govState, action, verifySignature, out _, out error))
                {
                    return false;
                }
            }

            GroupGovernanceEngine.CompactGovernanceLog(govState);
        }

        IEnumerable<NodeId>? bootstrap = null;
        if (payload.SenderNodeId is NodeId senderNode)
        {
            bootstrap = new[] { senderNode };
            foreach (AuthorId memberAuthor in govState.MemberStates.Keys)
            {
                if (!govState.KnownAuthorNodes.ContainsKey(memberAuthor) &&
                    govState.GetMemberStatus(memberAuthor) is MemberStatus.Admitted or MemberStatus.Silenced)
                {
                    govState.KnownAuthorNodes[memberAuthor] = senderNode;
                }
            }
        }
        if (payload.MemberDisplayNames is not null)
        {
            foreach ((string authorHex, string displayName) in payload.MemberDisplayNames)
            {
                if (!string.IsNullOrWhiteSpace(authorHex) && !string.IsNullOrWhiteSpace(displayName))
                {
                    govState.KnownAuthorNames[new AuthorId(authorHex)] = displayName;
                }
            }
        }

        RegisterGroup(govState, bootstrap);
        error = null;
        return true;
    }

    public void RegisterOrganicTrustedPeerMesh(IEnumerable<NodeId> trustedPeerNodes)
    {
        RegisterConversation(TrustedPeerMeshConversationId, trustedPeerNodes);
    }

    public async Task<int> BroadcastOrganicAppPayloadAsync(
        string appId,
        AuthorId senderAuthorId,
        string payloadJson,
        CancellationToken ct = default)
    {
        if (!_conversations.TryGetValue(TrustedPeerMeshConversationId, out NodeState? nodeState))
        {
            return 0;
        }

        List<NodeId> targets = nodeState.HyParView.ActiveView
            .Where(id => id != _transport.SelfId)
            .Distinct()
            .ToList();
        if (targets.Count == 0)
        {
            return 0;
        }

        var packet = new GroupWirePacket(
            GroupWirePacketKind.OrganicAppPayload,
            StreamId: TrustedPeerStreamId,
            OrganicApp: new OrganicAppPacket(appId, senderAuthorId, payloadJson, DateTimeOffset.UtcNow));
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(packet);
        int delivered = 0;
        foreach (NodeId target in targets)
        {
            try
            {
                await _transport.SendUniAsync(target, bytes, ct: ct).ConfigureAwait(false);
                delivered++;
            }
            catch
            {
                // Ignore unreachable organic mesh peer
            }
        }
        return delivered;
    }

    /// <summary>
    /// Retourne les cibles de reconnexion pour un groupe : amis en ligne en priorité,
    /// puis repli automatique sur les autres membres admis du salon (non-amis) si 0 ami n'est disponible.
    /// </summary>
    public IReadOnlyList<NodeId> GetReconnectTargets(GroupId groupId, IEnumerable<NodeId>? onlineTrustedPeers = null)
    {
        List<NodeId> trustedPeers = onlineTrustedPeers?
            .Where(id => id != _transport.SelfId)
            .Distinct()
            .ToList() ?? new List<NodeId>();

        if (trustedPeers.Count > 0)
        {
            return trustedPeers;
        }

        if (_groupGovernance.TryGetValue(groupId.Value, out GroupGovernanceState? govState))
        {
            return govState.GetRoomMemberEndpoints(_transport.SelfId);
        }

        return Array.Empty<NodeId>();
    }

    /// <summary>
    /// Vérifie si un message entrant respecte les règles de gouvernance (Admitted, non Silenced, non expiré).
    /// </summary>
    public bool CanAcceptGroupPost(GroupId groupId, AuthorId authorId, DateTimeOffset sentAtUtc, DateTimeOffset nowUtc)
    {
        if (!_groupGovernance.TryGetValue(groupId.Value, out GroupGovernanceState? govState))
        {
            return false;
        }

        if (!GroupGovernanceEngine.CanAuthorPost(govState, authorId))
        {
            return false;
        }

        if (govState.CurrentManifest.EphemeralMessageTtl is TimeSpan ttl && (nowUtc - sentAtUtc) > ttl)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Envoie un message aux voisins actifs de la conversation (tous les pairs en Full Mesh &lt;= 16,
    /// ou <c>ceil(ln(N)) + 2</c> pairs actifs en mode Plumtree) via Mainline DHT / cache SQLite.
    /// </summary>
    public async Task<IReadOnlyDictionary<NodeId, bool>> SendMessageAsync(
        string conversationId,
        string senderName,
        string content,
        CancellationToken ct = default,
        AuthorId? senderAuthorId = null)
    {
        if (!_conversations.TryGetValue(conversationId, out NodeState? nodeState) ||
            nodeState.HyParView.ActiveView.Count == 0)
        {
            throw new InvalidOperationException($"Unknown conversation '{conversationId}' or no active peers.");
        }

        if (_groupGovernance.TryGetValue(conversationId, out GroupGovernanceState? govState) &&
            senderAuthorId is AuthorId authorId &&
            !GroupGovernanceEngine.CanAuthorPost(govState, authorId))
        {
            throw new UnauthorizedAccessException($"Author {authorId} is not allowed to post in group {conversationId}.");
        }

        List<NodeId> targets = nodeState.HyParView.ActiveView.ToList();

        var msg = new DirectChatMessage(
            ConversationId: conversationId,
            SenderId: _transport.SelfId,
            SenderName: senderName,
            Content: content,
            SentAtUtc: DateTimeOffset.UtcNow,
            AuthorId: senderAuthorId);

        byte[] payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msg));
        return await SendPayloadToTargetsAsync(targets, payload, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Diffuse un <see cref="ChatEvent"/> signé (encapsulé en lot d'un élément sur le flux 0x02)
    /// à tous les pairs actifs du groupe.
    /// </summary>
    public async Task<IReadOnlyDictionary<NodeId, bool>> BroadcastChatEventAsync(
        GroupId groupId,
        ChatEvent evt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        SetGroupHot(groupId);

        if (!_conversations.TryGetValue(groupId.Value, out NodeState? nodeState) ||
            nodeState.HyParView.ActiveView.Count == 0)
        {
            return new Dictionary<NodeId, bool>();
        }

        if (_groupGovernance.TryGetValue(groupId.Value, out GroupGovernanceState? govState))
        {
            AuthorId authorId = evt.GetAuthorId();
            if (!GroupGovernanceEngine.CanAuthorPost(govState, authorId))
            {
                throw new UnauthorizedAccessException($"Author {authorId} is not allowed to post in group {groupId}.");
            }
        }

        var evtChannelId = new ChannelId(evt.EffectiveChannelIdHex);
        var batch = new ChatDagSyncBatch(groupId, 0, 1, new[] { evt }, _transport.SelfId, evtChannelId);
        var packet = new GroupWirePacket(
            GroupWirePacketKind.DagSyncBatch,
            DagSyncBatch: batch,
            StreamId: DagSyncStreamId);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(packet);

        List<NodeId> targets = nodeState.HyParView.ActiveView.ToList();
        return await SendPayloadToTargetsAsync(targets, payload, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<NodeId, bool>> SendPayloadToTargetsAsync(
        IReadOnlyList<NodeId> targets,
        byte[] payload,
        CancellationToken ct)
    {
        // Charger les éventuels tickets déjà en cache SQLite pour accélérer la connexion avant le fallback DHT
        Dictionary<NodeId, CachedPeerEntry> cachedLookup = new();
        if (_peerCache is not null)
        {
            var cached = await _peerCache.LoadCachedPeersAsync(100, ct).ConfigureAwait(false);
            foreach (CachedPeerEntry entry in cached)
            {
                cachedLookup[entry.NodeId] = entry;
            }
        }

        var results = new ConcurrentDictionary<NodeId, bool>();
        var sendTasks = targets.Select(async memberId =>
        {
            cachedLookup.TryGetValue(memberId, out CachedPeerEntry? cachedEntry);
            try
            {
                await _transport.SendUniAsync(
                    target: memberId,
                    payload: payload,
                    cachedTicket: cachedEntry?.EndpointTicket,
                    allowDhtLookup: true,
                    ct: ct).ConfigureAwait(false);

                results[memberId] = true;

                if (_peerCache is not null)
                {
                    var updated = cachedEntry is not null
                        ? cachedEntry with
                        {
                            LastSeenUtc = DateTimeOffset.UtcNow,
                            SuccessCount = cachedEntry.SuccessCount + 1,
                            ConsecutiveFailures = 0,
                            LastAttemptUtc = DateTimeOffset.UtcNow
                        }
                        : new CachedPeerEntry(memberId, NodeRole.Peer, null, DateTimeOffset.UtcNow, SuccessCount: 1);

                    await _peerCache.ApplyCacheUpdateAsync(new[] { updated }, Array.Empty<NodeId>(), ct).ConfigureAwait(false);
                }
            }
            catch
            {
                results[memberId] = false;
            }
        });

        await Task.WhenAll(sendTasks).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// Envoie une demande d'admission (<see cref="JoinApprovalRequest"/>) à un pair ou modérateur via Iroh QUIC.
    /// </summary>
    public async Task SendJoinRequestAsync(
        NodeId targetPeer,
        JoinApprovalRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var packet = new GroupWirePacket(GroupWirePacketKind.JoinRequest, JoinRequest: request);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(packet);
        await _transport.SendUniAsync(targetPeer, payload, allowDhtLookup: true, ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Envoie l'état complet d'un groupe (<see cref="GroupRosterSyncPayload"/>) à un pair via Iroh QUIC.
    /// </summary>
    public async Task SendSyncPayloadAsync(
        NodeId targetPeer,
        GroupRosterSyncPayload syncPayload,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(syncPayload);
        var packet = new GroupWirePacket(GroupWirePacketKind.RosterSync, SyncPayload: syncPayload);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(packet);
        await _transport.SendUniAsync(targetPeer, payload, allowDhtLookup: true, ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Diffuse le manifeste et l'état courant du groupe (ex: mise à jour des règles ou fermeture définitive)
    /// à tous les pairs actifs du groupe.
    /// </summary>
    public async Task BroadcastSyncPayloadAsync(
        GroupId groupId,
        CancellationToken ct = default)
    {
        if (!_conversations.TryGetValue(groupId.Value, out NodeState? nodeState))
        {
            return;
        }
        SetGroupHot(groupId);

        GroupRosterSyncPayload syncPayload = BuildSyncPayload(groupId);
        var packet = new GroupWirePacket(GroupWirePacketKind.RosterSync, SyncPayload: syncPayload);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(packet);

        IEnumerable<Task> tasks = nodeState.HyParView.ActiveView.Select(peer =>
            _transport.SendUniAsync(peer, payload, allowDhtLookup: true, ct: ct));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Diffuse une décision de modération signée aux pairs actifs du groupe.
    /// </summary>
    public async Task BroadcastModerationActionAsync(
        GroupId groupId,
        ModerationAction action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!_conversations.TryGetValue(groupId.Value, out NodeState? nodeState))
        {
            return;
        }
        SetGroupHot(groupId);

        var packet = new GroupWirePacket(GroupWirePacketKind.ModerationAction, ModerationAction: action);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(packet);

        IEnumerable<Task> tasks = nodeState.HyParView.ActiveView.Select(peer =>
            _transport.SendUniAsync(peer, payload, allowDhtLookup: true, ct: ct));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Envoie uniquement les têtes courantes (<see cref="ChatRoomDagState.HeadIds"/>) sur le flux 0x02
    /// pour demander la tranche topologique manquante en lots (sans jamais récupérer les parents un par un).
    /// </summary>
    public async Task SendDagSyncRequestAsync(
        NodeId targetPeer,
        GroupId groupId,
        ChatRoomDagState localDag,
        CancellationToken ct = default,
        ChannelId? channelId = null,
        int maxMessages = CausalDagEngine.DefaultMaxSyncMessages,
        TimeSpan? maxAge = null)
    {
        ArgumentNullException.ThrowIfNull(localDag);
        ChannelId effectiveChannel = channelId ?? new ChannelId(localDag.RoomIdHex);
        int clampedMax = Math.Clamp(maxMessages, 1, CausalDagEngine.DefaultMaxSyncMessages);
        TimeSpan effectiveAge = maxAge is { TotalMilliseconds: > 0 } age && age <= CausalDagEngine.DefaultMaxSyncAge
            ? age
            : CausalDagEngine.DefaultMaxSyncAge;
        ulong sinceMs = (ulong)Math.Max(0, (DateTimeOffset.UtcNow - effectiveAge).ToUnixTimeMilliseconds());

        var req = new ChatDagSyncRequest(
            groupId,
            _transport.SelfId,
            localDag.HeadIds.ToList(),
            effectiveChannel,
            clampedMax,
            sinceMs);
        var packet = new GroupWirePacket(
            GroupWirePacketKind.DagSyncRequest,
            DagSyncRequest: req,
            StreamId: DagSyncStreamId);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(packet);
        await _transport.SendUniAsync(targetPeer, payload, allowDhtLookup: true, ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Calcule la tranche topologique manquante entre les têtes distantes et les têtes locales
    /// (bornée à 5000 messages et 30 jours max), puis la diffuse par lots (du plus récent au plus ancien par défaut) sur le flux 0x02.
    /// </summary>
    public async Task<int> StreamTopologicalSliceAsync(
        NodeId targetPeer,
        GroupId groupId,
        ChatRoomDagState localDag,
        IReadOnlyList<string> remoteHeadIds,
        int batchSize = CausalDagEngine.DefaultSyncBatchSize,
        CancellationToken ct = default,
        ChannelId? channelId = null,
        int? maxMessages = null,
        ulong? sinceTimestampMs = null,
        bool newestFirst = true)
    {
        ArgumentNullException.ThrowIfNull(localDag);
        ChannelId effectiveChannel = channelId ?? new ChannelId(localDag.RoomIdHex);
        int effectiveMax = Math.Clamp(maxMessages ?? CausalDagEngine.DefaultMaxSyncMessages, 1, CausalDagEngine.DefaultMaxSyncMessages);
        ulong minAllowedSinceMs = (ulong)Math.Max(0, (DateTimeOffset.UtcNow - CausalDagEngine.DefaultMaxSyncAge).ToUnixTimeMilliseconds());
        ulong effectiveSinceMs = sinceTimestampMs is ulong reqSince
            ? Math.Max(reqSince, minAllowedSinceMs)
            : minAllowedSinceMs;

        IReadOnlyList<ChatEvent> slice = CausalDagEngine.ComputeMissingTopologicalSlice(
            localDag,
            remoteHeadIds,
            effectiveMax,
            effectiveSinceMs);
        IReadOnlyList<IReadOnlyList<ChatEvent>> batches = CausalDagEngine.ChunkTopologicalSlice(slice, batchSize, newestFirst);

        for (int i = 0; i < batches.Count; i++)
        {
            var batch = new ChatDagSyncBatch(groupId, i, batches.Count, batches[i], _transport.SelfId, effectiveChannel);
            var packet = new GroupWirePacket(
                GroupWirePacketKind.DagSyncBatch,
                DagSyncBatch: batch,
                StreamId: DagSyncStreamId);
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(packet);
            await _transport.SendUniAsync(targetPeer, payload, allowDhtLookup: true, ct: ct).ConfigureAwait(false);
        }

        return batches.Count;
    }

    public async Task SendDirectPacketAsync(NodeId targetPeer, GroupWirePacket packet, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(packet);
        await _transport.SendUniAsync(targetPeer, payload, allowDhtLookup: true, ct: ct).ConfigureAwait(false);
    }

    public PeerRateLimitDecision EvaluateInboundRateLimit(
        string peerKey,
        TrafficClass trafficClass,
        HashcashStamp? stamp,
        string contextBindingHex)
    {
        PeerRateLimitDecision decision;
        lock (_rateLimitLock)
        {
            decision = HashcashRateLimiterEngine.Evaluate(
                _rateLimiterState,
                peerKey,
                trafficClass,
                stamp,
                contextBindingHex,
                DateTimeOffset.UtcNow);
        }

        if (!decision.Allowed)
        {
            SpamViolationDetected?.Invoke(peerKey, decision.Reason ?? "Rate limit exceeded.");
        }
        return decision;
    }

    public void RecordInboundInvalidSignature(string peerKey)
    {
        lock (_rateLimitLock)
        {
            HashcashRateLimiterEngine.RecordInvalidSignature(_rateLimiterState, peerKey, DateTimeOffset.UtcNow);
        }
        SpamViolationDetected?.Invoke(peerKey, "Invalid cryptographic signature penalty applied.");
    }

    public IReadOnlyDictionary<(string PeerKey, TrafficClass Class), PeerTrafficWindow> GetTrafficSnapshot()
    {
        lock (_rateLimitLock)
        {
            return new Dictionary<(string PeerKey, TrafficClass Class), PeerTrafficWindow>(_rateLimiterState.Windows);
        }
    }

    /// <summary>
    /// Traite un payload entrant reçu par la couche transport pour cette messagerie de groupe.
    /// </summary>
    public void HandleIncomingPayload(byte[] payload)
    {
        if (payload.Length > MaxWirePayloadBytes)
        {
            SpamViolationDetected?.Invoke("unknown", $"Dropped oversized wire payload ({payload.Length} bytes > {MaxWirePayloadBytes}).");
            return;
        }

        GroupWirePacket? packet = null;
        try
        {
            packet = JsonSerializer.Deserialize<GroupWirePacket>(payload);
        }
        catch (JsonException)
        {
            // Fallback vers DirectChatMessage brut
        }

        if (packet is not null && packet.Kind != GroupWirePacketKind.None)
        {
            switch (packet.Kind)
            {
                case GroupWirePacketKind.Chat when packet.Chat is not null:
                    if (packet.Chat.Content.Length > ChatEventService.MaxGroupMessageChars)
                        return;
                    if (!EvaluateInboundRateLimit(packet.Chat.SenderId.Value, TrafficClass.HumanMessage, packet.Hashcash, packet.Chat.ConversationId).Allowed)
                        return;
                    if (Guid.TryParse(packet.Chat.ConversationId, out _) || packet.Chat.ConversationId.Length == 64)
                    {
                        SetGroupHot(new GroupId(packet.Chat.ConversationId));
                    }
                    DispatchChatMessage(packet.Chat);
                    return;

                case GroupWirePacketKind.JoinRequest when packet.JoinRequest is not null:
                    if (!EvaluateInboundRateLimit(packet.JoinRequest.RequesterAuthorId.Value, TrafficClass.UnsolicitedRequest, packet.Hashcash, packet.JoinRequest.GroupId.Value).Allowed)
                        return;
                    JoinRequestReceived?.Invoke(packet.JoinRequest);
                    return;

                case GroupWirePacketKind.RosterSync when packet.SyncPayload is not null:
                    RosterSyncReceived?.Invoke(packet.SyncPayload);
                    return;

                case GroupWirePacketKind.ModerationAction when packet.ModerationAction is not null:
                    ModerationActionReceived?.Invoke(packet.ModerationAction);
                    return;

                case GroupWirePacketKind.DagSyncRequest when packet.DagSyncRequest is not null:
                    if (_groupGovernance.TryGetValue(packet.DagSyncRequest.GroupId.Value, out GroupGovernanceState? reqGov))
                    {
                        if (IsNodeBannedInGroup(reqGov, packet.DagSyncRequest.RequesterNodeId))
                        {
                            return;
                        }
                        RegisterGroup(reqGov, new[] { packet.DagSyncRequest.RequesterNodeId });
                    }
                    DagSyncRequestReceived?.Invoke(packet.DagSyncRequest);
                    return;

                case GroupWirePacketKind.DagSyncBatch when packet.DagSyncBatch is not null:
                    if (_groupGovernance.TryGetValue(packet.DagSyncBatch.GroupId.Value, out GroupGovernanceState? batchGov))
                    {
                        if (packet.DagSyncBatch.SenderNodeId is NodeId senderCheck &&
                            IsNodeBannedInGroup(batchGov, senderCheck))
                        {
                            return;
                        }
                        SetGroupHot(packet.DagSyncBatch.GroupId);
                        if (packet.DagSyncBatch.SenderNodeId is NodeId batchSender)
                        {
                            RegisterGroup(batchGov, new[] { batchSender });
                        }
                    }
                    DagSyncBatchReceived?.Invoke(packet.DagSyncBatch);
                    return;

                case GroupWirePacketKind.DirectMessage when packet.DirectMessage is not null:
                    DirectMessageReceived?.Invoke(packet.DirectMessage);
                    return;

                case GroupWirePacketKind.DirectMessageAck when packet.DirectMessageAck is not null:
                    DirectMessageAckReceived?.Invoke(packet.DirectMessageAck);
                    return;

                case GroupWirePacketKind.TypingIndicator when packet.TypingIndicator is not null:
                    TypingIndicatorReceived?.Invoke(packet.TypingIndicator);
                    return;

                case GroupWirePacketKind.DtnBundle when packet.DtnBundle is not null:
                    DtnBundleReceived?.Invoke(packet.DtnBundle);
                    return;

                case GroupWirePacketKind.DtnTagQuery when packet.DtnTagQuery is not null:
                    DtnTagQueryReceived?.Invoke(packet.DtnTagQuery);
                    return;

                case GroupWirePacketKind.TrustedPeerRequest when packet.TrustedPeerRequest is not null:
                    if (!EvaluateInboundRateLimit(packet.TrustedPeerRequest.SenderAuthorId.Value, TrafficClass.UnsolicitedRequest, packet.Hashcash, packet.TrustedPeerRequest.PacketUuid.ToString("N")).Allowed)
                        return;
                    TrustedPeerRequestReceived?.Invoke(packet.TrustedPeerRequest);
                    return;

                case GroupWirePacketKind.TrustedPeerResponse when packet.TrustedPeerResponse is not null:
                    TrustedPeerResponseReceived?.Invoke(packet.TrustedPeerResponse);
                    return;

                case GroupWirePacketKind.TrustedPeerRemove when packet.TrustedPeerRemove is not null:
                    TrustedPeerRemoveReceived?.Invoke(packet.TrustedPeerRemove);
                    return;

                case GroupWirePacketKind.TrustedPeerPacketAck when packet.TrustedPeerPacketAck is not null:
                    TrustedPeerPacketAckReceived?.Invoke(packet.TrustedPeerPacketAck);
                    return;

                case GroupWirePacketKind.MutualTrustedPeerSync when packet.MutualTrustedPeerSync is not null:
                    MutualTrustedPeerSyncReceived?.Invoke(packet.MutualTrustedPeerSync);
                    return;

                case GroupWirePacketKind.OrganicAppPayload when packet.OrganicApp is not null:
                    OrganicAppPacketReceived?.Invoke(packet.OrganicApp);
                    return;

                case GroupWirePacketKind.HashcashChallenge when packet.HashcashChallenge is not null:
                    HashcashChallengeReceived?.Invoke(packet.HashcashChallenge);
                    return;
            }
        }

        DirectChatMessage? msg = JsonSerializer.Deserialize<DirectChatMessage>(payload);
        if (msg is not null)
        {
            DispatchChatMessage(msg);
        }
    }

    private void DispatchChatMessage(DirectChatMessage msg)
    {
        if (_groupGovernance.TryGetValue(msg.ConversationId, out GroupGovernanceState? govState))
        {
            if (msg.AuthorId is not AuthorId authorId ||
                !CanAcceptGroupPost(govState.GroupId, authorId, msg.SentAtUtc, DateTimeOffset.UtcNow))
            {
                return;
            }
        }

        MessageReceived?.Invoke(msg);
    }
}
