using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Whispernet.App.Messaging;
using Whispernet.Core;
using Whispernet.Daemon.Contracts;
using Whispernet.Transport.Iroh;

namespace Whispernet.Daemon.Core;

/// <summary>
/// Cœur multiplateforme du démon <c>whispernetd</c> :
/// gère un unique endpoint Iroh QUIC (<c>daemon_iroh.key</c>), le cache de pairs,
/// le profilage horaire (jours ouvrés / week-ends), le relais aveugle des bundles DTN
/// (même lorsque 0 utilisateur n'est connecté) et la diffusion vers les clients IPC locaux.
/// </summary>
public sealed class WhispernetDaemonHost : IAsyncDisposable
{
    private const byte DirectMessageStreamId = 0x03;
    private readonly string _dataDirectory;
    private readonly string _alpn;
    private readonly ConnectionBudgetConfig _budgetConfig;
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private readonly ConcurrentDictionary<AuthorId, HashSet<string>> _watchedTagsByAuthor = new();
    private readonly ConcurrentDictionary<GroupId, HashSet<NodeId>> _subscribedGroups = new();
    private readonly ConcurrentDictionary<NodeId, (NodeRole Role, DateTimeOffset SeenAtUtc)> _onlinePeers = new();
    private readonly ConcurrentDictionary<NodeId, PeerAvailabilityState> _peerAvailability = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _relayDedupCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<GroupId, Queue<DateTimeOffset>> _groupRelayWindows = new();
    private readonly object _tagsLock = new();
    private readonly object _relayLock = new();

    private IrohEndpointAdapter? _transport;
    private SqlitePeerCacheRepository? _peerCache;
    private SqliteDirectMessageRepository? _dmRepo;
    private CancellationTokenSource? _cts;
    private int _heldDtnBundleCount;
    private int _connectedIpcClientCount;
    private PeerAvailabilityState? _manualAvailabilityOverride;

    public event Action<DaemonIncomingPacketDto>? IncomingPacketAvailable;
    public event Action<DaemonPeerSeenDto>? PeerSeenAvailable;
    public event Action<string>? LogEmitted;
    public event Action? ShutdownRequested;

    public PeerAvailabilityState CurrentAvailability
        => _manualAvailabilityOverride
           ?? (Volatile.Read(ref _connectedIpcClientCount) > 0
               ? PeerAvailabilityState.Open
               : PeerAvailabilityState.HybernatingMode);

    public void NotifyIpcClientConnected() => Interlocked.Increment(ref _connectedIpcClientCount);

    public void NotifyIpcClientDisconnected()
    {
        if (Interlocked.Decrement(ref _connectedIpcClientCount) <= 0)
        {
            Interlocked.Exchange(ref _connectedIpcClientCount, 0);
            _manualAvailabilityOverride = null;
        }
    }

    public void SetAvailability(PeerAvailabilityState state)
    {
        _manualAvailabilityOverride = state;
        LogEmitted?.Invoke($"[whispernetd] Availability set to {state}.");
    }

    public void RequestShutdown(){
        LogEmitted?.Invoke("[whispernetd] Shutdown requested via IPC.");
        ShutdownRequested?.Invoke();
    }

    public WhispernetDaemonHost(
        string dataDirectory,
        string alpn = "/whispernet/direct/1",
        ConnectionBudgetConfig? budgetConfig = null){
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _alpn = alpn;
        _budgetConfig = budgetConfig ?? ConnectionBudgetConfig.Default;
    }

    public NodeId SelfId => _transport?.SelfId ?? new NodeId(string.Empty);
    public string SelfTicket => _transport?.SelfTicket ?? string.Empty;

    public async Task StartAsync(CancellationToken ct = default){
        Directory.CreateDirectory(_dataDirectory);

        _peerCache = new SqlitePeerCacheRepository(WhispernetPaths.GetPeerCacheDbPath(_dataDirectory));
        await _peerCache.InitializeAsync(ct).ConfigureAwait(false);

        _dmRepo = new SqliteDirectMessageRepository(WhispernetPaths.GetDirectMessagesDbPath(_dataDirectory));
        await _dmRepo.InitializeAsync(ct).ConfigureAwait(false);

        IReadOnlyList<DtnBundle> activeBundles = await _dmRepo.LoadActiveDtnBundlesAsync(DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        _heldDtnBundleCount = activeBundles.Count;

        IReadOnlyList<CachedPeerEntry> cachedPeers = await _peerCache.LoadCachedPeersAsync(100, ct).ConfigureAwait(false);
        foreach (CachedPeerEntry p in cachedPeers)
            _onlinePeers[p.NodeId] = (p.Role, p.LastSeenUtc);

        IReadOnlyDictionary<GroupId, List<NodeId>> persistedGroupPeers = await _dmRepo.LoadAllDaemonGroupPeersAsync(ct).ConfigureAwait(false);
        foreach ((GroupId gid, List<NodeId> gPeers) in persistedGroupPeers)
        {
            HashSet<NodeId> set = _subscribedGroups.GetOrAdd(gid, static _ => new HashSet<NodeId>());
            lock (set)
            {
                foreach (NodeId p in gPeers)
                {
                    if (!string.IsNullOrWhiteSpace(p.Value))
                    {
                        set.Add(p);
                    }
                }
            }
        }

        string keyPath = Path.Combine(_dataDirectory, "daemon_iroh.key");
        string secretB32 = IrohEndpointAdapter.GenerateOrLoadSecretKeyBase32(keyPath);
        _transport = IrohEndpointAdapter.CreateAndBind(
            alpn: _alpn,
            secretKeyBase32: secretB32,
            enableRelay: true,
            onlineTimeoutMs: 3000);

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _transport.StartAcceptLoop(HandleIncomingRawPayload, _cts.Token);

        LogEmitted?.Invoke($"[whispernetd] Started Iroh endpoint SelfId={_transport.SelfId.Value} (heldBundles={_heldDtnBundleCount}).");
    }

    public Task<DaemonStatusDto> GetStatusAsync(CancellationToken ct = default){
        DateTimeOffset now = DateTimeOffset.UtcNow;
        int recentPeers = _onlinePeers.Values.Count(v => (now - v.SeenAtUtc) <= TimeSpan.FromMinutes(15));
        long uptime = Math.Max(0L, (long)(now - _startedAtUtc).TotalSeconds);
        return Task.FromResult(new DaemonStatusDto(
            SelfId.Value,
            SelfTicket,
            recentPeers,
            _heldDtnBundleCount,
            uptime,
            CurrentAvailability));
    }

    public async Task<IReadOnlyList<byte[]>> RegisterWatchTagsAsync( RegisterWatchTagsRequest request, CancellationToken ct = default){
        ArgumentNullException.ThrowIfNull(request);
        lock (_tagsLock){
            HashSet<string> set = _watchedTagsByAuthor.GetOrAdd( request.AuthorId, static _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            foreach (string tag in request.BlindTagsHex)
                if (!string.IsNullOrWhiteSpace(tag))
                    set.Add(tag);
        }

        if (_dmRepo is null || request.BlindTagsHex.Count == 0)
            return Array.Empty<byte[]>();

        IReadOnlyList<DtnBundle> matches = await _dmRepo
            .QueryDtnBundlesByBlindTagsAsync(request.BlindTagsHex, DateTimeOffset.UtcNow, ct)
            .ConfigureAwait(false);

        var packets = new List<byte[]>(matches.Count);
        foreach (DtnBundle bundle in matches){
            var wire = new
            {
                Kind = (int)GroupWirePacketKind.DtnBundle,
                DtnBundle = bundle,
                StreamId = DirectMessageStreamId
            };
            packets.Add(JsonSerializer.SerializeToUtf8Bytes(wire));
        }

        return packets;
    }

    public async Task<bool> SendWirePacketAsync(SendWirePacketRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_transport is null)
        {
            return false;
        }

        // [TEST-ONLY] Same-daemon loopback: when a test account sends to its own daemon SelfId,
        // deliver directly to local IPC subscribers instead of dialing SelfId over Iroh QUIC.
        if (request.TargetNodeId == _transport.SelfId)
        {
            LogEmitted?.Invoke("[whispernetd] [TEST-ONLY] Looping back wire packet addressed to local SelfId.");
            IncomingPacketAvailable?.Invoke(new DaemonIncomingPacketDto(request.SerializedPacket, DateTimeOffset.UtcNow));
            return true;
        }

        try
        {
            await _transport.SendUniAsync(
                request.TargetNodeId,
                request.SerializedPacket,
                request.CachedTicket,
                request.AllowDhtLookup,
                ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            LogEmitted?.Invoke($"[whispernetd] SendWirePacket to {request.TargetNodeId} failed: {ex.Message}");
            return false;
        }
    }

    public Task<bool> ConnectPeerAsync(NodeId targetNodeId, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default)
    {
        if (_transport is null)
        {
            return Task.FromResult(false);
        }

        return _transport.ConnectSmartAsync(targetNodeId, cachedTicket, allowDhtLookup, ct);
    }

    public async Task<IReadOnlyList<byte[]>> SubscribeGroupAsync(SubscribeGroupRequest request, CancellationToken ct = default){
        ArgumentNullException.ThrowIfNull(request);
        HashSet<NodeId> set = _subscribedGroups.GetOrAdd(request.GroupId, static _ => new HashSet<NodeId>());
        var validPeers = new List<NodeId>();
        lock (set){
            foreach (NodeId peer in request.KnownPeers){
                if (peer != SelfId && !string.IsNullOrWhiteSpace(peer.Value)){
                    set.Add(peer);
                    validPeers.Add(peer);
                }
            }
        }

        if (_dmRepo is null)
            return Array.Empty<byte[]>();

        if (validPeers.Count > 0)
        {
            await _dmRepo.UpsertDaemonGroupPeersAsync(request.GroupId.Value, validPeers, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        }

        return await _dmRepo
            .DrainDaemonGroupPacketsAsync(request.GroupId.Value, DateTimeOffset.UtcNow, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Selects up to <see cref="ConnectionBudgetConfig.MaxReferredPeersPerResponse"/> known peers for a group
    /// (Option A: recently-online peers first, prioritizing Open over HybernatingMode, then older known group peers).
    /// </summary>
    public IReadOnlyList<ReferredGroupPeer> BuildGroupPeerReferrals(
        GroupId groupId,
        NodeId excludePeer,
        DateTimeOffset? nowUtc = null)
    {
        if (!_subscribedGroups.TryGetValue(groupId, out HashSet<NodeId>? set))
        {
            return Array.Empty<ReferredGroupPeer>();
        }

        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        List<NodeId> candidates;
        lock (set)
        {
            candidates = set
                .Where(p => p != SelfId && p != excludePeer && !string.IsNullOrWhiteSpace(p.Value))
                .ToList();
        }

        return candidates
            .OrderBy(p => IsPeerRecentlyOnline(p, now) ? 0 : 1)
            .ThenBy(p => GetKnownPeerAvailability(p) == PeerAvailabilityState.HybernatingMode ? 1 : 0)
            .Take(_budgetConfig.MaxReferredPeersPerResponse)
            .Select(p => new ReferredGroupPeer(p, GetKnownPeerAvailability(p)))
            .ToList();
    }

    private bool IsPeerRecentlyOnline(NodeId peer, DateTimeOffset now)
        => _onlinePeers.TryGetValue(peer, out (NodeRole Role, DateTimeOffset SeenAtUtc) info) &&
           (now - info.SeenAtUtc) <= _budgetConfig.OnlinePeerRecencyWindow;

    private PeerAvailabilityState GetKnownPeerAvailability(NodeId peer)
        => _peerAvailability.TryGetValue(peer, out PeerAvailabilityState state)
            ? state
            : PeerAvailabilityState.Open;

    private void HandleIncomingRawPayload(byte[] rawPayload)
        => _ = ProcessIncomingRawPayloadAsync(rawPayload);

    public async Task ProcessIncomingRawPayloadAsync(byte[] rawPayload, CancellationToken ct = default){
        DateTimeOffset now = DateTimeOffset.UtcNow;
        JsonDocument? doc = null;
        try{
            doc = JsonDocument.Parse(rawPayload);
        }
        catch (JsonException){
        }

        GroupId? groupId = null;
        NodeId? senderId = null;
        bool isDagSyncRequest = false;
        bool isRelayableGroupPacket = false;

        using (doc)
        {
            if (doc is not null &&
                doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Kind", out JsonElement kindEl) &&
                kindEl.TryGetInt32(out int kindInt))
            {
                JsonElement root = doc.RootElement;
                switch ((GroupWirePacketKind)kindInt)
                {
                    case GroupWirePacketKind.DtnTagQuery when root.TryGetProperty("DtnTagQuery", out JsonElement qEl) && qEl.ValueKind == JsonValueKind.Object:
                    {
                        DtnTagQuery? query = qEl.Deserialize<DtnTagQuery>();
                        if (query is not null)
                        {
                            RecordPeerSeen(query.RequesterNodeId, NodeRole.Peer, now);
                            await HandleDtnTagQueryAsync(query).ConfigureAwait(false);
                            return;
                        }
                        break;
                    }

                    case GroupWirePacketKind.DtnBundle when root.TryGetProperty("DtnBundle", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.Object:
                    {
                        DtnBundle? bundle = bEl.Deserialize<DtnBundle>();
                        if (bundle is not null)
                        {
                            await HandleIncomingDtnBundleAsync(bundle, rawPayload, now).ConfigureAwait(false);
                            return;
                        }
                        break;
                    }

                    case GroupWirePacketKind.PeerAvailabilityNotice when root.TryGetProperty("PeerAvailability", out JsonElement paEl) && paEl.ValueKind == JsonValueKind.Object:
                    {
                        PeerAvailabilityNoticePacket? pa = paEl.Deserialize<PeerAvailabilityNoticePacket>();
                        if (pa is not null)
                        {
                            _peerAvailability[pa.SenderNodeId] = pa.State;
                        }
                        break;
                    }

                    case GroupWirePacketKind.GroupPeerDiscoveryRequest when root.TryGetProperty("PeerDiscoveryRequest", out JsonElement pdEl) && pdEl.ValueKind == JsonValueKind.Object:
                    {
                        GroupPeerDiscoveryRequestPacket? req = pdEl.Deserialize<GroupPeerDiscoveryRequestPacket>();
                        if (req is not null)
                        {
                            if (!IsSubscribedGroupPeer(req.GroupId, req.RequesterNodeId))
                            {
                                return;
                            }
                            RecordPeerSeen(req.RequesterNodeId, NodeRole.Peer, now);
                            await SendGroupPeerReferralNoticeAsync(req.GroupId, req.RequesterNodeId, now, ct).ConfigureAwait(false);
                            return;
                        }
                        break;
                    }

                    case GroupWirePacketKind.DirectMessage:
                        if (TryReadNodeId(root, out NodeId dmSender, "DirectMessage", "SenderNodeId"))
                        {
                            RecordPeerSeen(dmSender, NodeRole.Peer, now);
                        }
                        break;

                    case GroupWirePacketKind.Chat:
                        if (TryReadNodeId(root, out NodeId chatSender, "Chat", "SenderId"))
                        {
                            senderId = chatSender;
                        }
                        if (TryReadString(root, out string? convId, "Chat", "ConversationId") &&
                            (Guid.TryParse(convId, out _) || convId.Length == 64))
                        {
                            groupId = new GroupId(convId);
                            isRelayableGroupPacket = true;
                        }
                        break;

                    case GroupWirePacketKind.RosterSync:
                        if (TryReadString(root, out string? rosterGid, "SyncPayload", "Manifest", "GroupId"))
                        {
                            groupId = new GroupId(rosterGid);
                            isRelayableGroupPacket = true;
                        }
                        if (TryReadNodeId(root, out NodeId syncSender, "SyncPayload", "SenderNodeId"))
                        {
                            senderId = syncSender;
                            RecordPeerSeen(syncSender, NodeRole.Peer, now);
                            if (root.TryGetProperty("SyncPayload", out JsonElement spEl) &&
                                spEl.TryGetProperty("SenderAvailability", out JsonElement avEl) &&
                                avEl.ValueKind == JsonValueKind.Number &&
                                avEl.TryGetInt32(out int avInt))
                            {
                                _peerAvailability[syncSender] = (PeerAvailabilityState)avInt;
                            }
                        }
                        break;

                    case GroupWirePacketKind.ModerationAction:
                        if (TryReadString(root, out string? modGid, "ModerationAction", "GroupId"))
                        {
                            groupId = new GroupId(modGid);
                            isRelayableGroupPacket = true;
                        }
                        break;

                    case GroupWirePacketKind.DagSyncRequest:
                        if (TryReadString(root, out string? reqGid, "DagSyncRequest", "GroupId") &&
                            TryReadNodeId(root, out NodeId reqNode, "DagSyncRequest", "RequesterNodeId"))
                        {
                            groupId = new GroupId(reqGid);
                            senderId = reqNode;
                            isDagSyncRequest = true;
                            RecordPeerSeen(reqNode, NodeRole.Peer, now);
                        }
                        break;

                    case GroupWirePacketKind.DagSyncBatch:
                        if (TryReadString(root, out string? batchGid, "DagSyncBatch", "GroupId"))
                        {
                            groupId = new GroupId(batchGid);
                            isRelayableGroupPacket = true;
                        }
                        if (TryReadNodeId(root, out NodeId batchSender, "DagSyncBatch", "SenderNodeId"))
                        {
                            senderId = batchSender;
                            RecordPeerSeen(batchSender, NodeRole.Peer, now);
                        }
                        break;
                }
            }
        }

        if (CurrentAvailability == PeerAvailabilityState.HybernatingMode &&
            groupId is GroupId gid &&
            _subscribedGroups.ContainsKey(gid))
        {
            if (isDagSyncRequest && senderId is NodeId requester && _transport is not null)
            {
                if (!IsSubscribedGroupPeer(gid, requester))
                {
                    return;
                }
                await SendGroupPeerReferralNoticeAsync(gid, requester, now, ct).ConfigureAwait(false);
                return;
            }

            if (isRelayableGroupPacket)
            {
                if (senderId is NodeId s && !IsSubscribedGroupPeer(gid, s))
                {
                    return;
                }
                await HandleHybernatingGroupPacketAsync(gid, senderId, rawPayload, now, ct).ConfigureAwait(false);
                return;
            }
        }

        IncomingPacketAvailable?.Invoke(new DaemonIncomingPacketDto(rawPayload, now));
    }

    private bool IsSubscribedGroupPeer(GroupId groupId, NodeId peer)
    {
        if (string.IsNullOrWhiteSpace(peer.Value) || peer == SelfId)
            return false;

        if (!_subscribedGroups.TryGetValue(groupId, out HashSet<NodeId>? set))
            return false;

        lock (set)
        {
            return set.Contains(peer);
        }
    }

    private async Task SendGroupPeerReferralNoticeAsync(
        GroupId groupId,
        NodeId requester,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (_transport is null || string.IsNullOrWhiteSpace(requester.Value) || requester == SelfId)
            return;

        IReadOnlyList<ReferredGroupPeer> referrals = BuildGroupPeerReferrals(groupId, requester, now);
        var notice = new
        {
            Kind = (int)GroupWirePacketKind.PeerAvailabilityNotice,
            PeerAvailability = new PeerAvailabilityNoticePacket(
                groupId,
                SelfId,
                CurrentAvailability,
                now,
                SuggestedPeers: referrals)
        };
        byte[] noticeBytes = JsonSerializer.SerializeToUtf8Bytes(notice);
        try
        {
            await _transport.SendUniAsync(requester, noticeBytes, allowDhtLookup: true, ct: ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task HandleHybernatingGroupPacketAsync(
        GroupId groupId,
        NodeId? senderId,
        byte[] rawPayload,
        DateTimeOffset now,
        CancellationToken ct)
    {
        string packetHashHex = Convert.ToHexStringLower(SHA256.HashData(rawPayload));

        // Always receive & persist updated group packets in SQLite (never dropped by outbound relay rate limit).
        if (_dmRepo is not null)
        {
            await _dmRepo.EnqueueDaemonGroupPacketAsync(
                groupId.Value,
                packetHashHex,
                rawPayload,
                now,
                _budgetConfig.MaxBufferedGroupPacketsPerGroup,
                _budgetConfig.BufferedGroupPacketTtl,
                ct).ConfigureAwait(false);
        }

        if (!TryMarkRelayPacketSeen(packetHashHex, now))
        {
            return;
        }

        if (!TryConsumeGroupRelayQuota(groupId, now))
        {
            return;
        }

        if (_transport is null || !_subscribedGroups.TryGetValue(groupId, out HashSet<NodeId>? peers))
        {
            return;
        }

        List<NodeId> targets;
        lock (peers)
        {
            targets = peers
                .Where(p => p != SelfId && (senderId is null || p != senderId.Value))
                .OrderBy(p => _peerAvailability.TryGetValue(p, out PeerAvailabilityState st) && st == PeerAvailabilityState.HybernatingMode ? 1 : 0)
                .Take(_budgetConfig.MaxHybernatingRelayPeersPerGroup)
                .ToList();
        }

        foreach (NodeId target in targets)
        {
            try
            {
                await _transport.SendUniAsync(target, rawPayload, allowDhtLookup: true, ct: ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private bool TryMarkRelayPacketSeen(string packetHashHex, DateTimeOffset now)
    {
        lock (_relayLock)
        {
            if (_relayDedupCache.TryGetValue(packetHashHex, out DateTimeOffset seenAt) &&
                (now - seenAt) < _budgetConfig.RelayDedupTtl)
            {
                return false;
            }

            if (_relayDedupCache.Count >= _budgetConfig.RelayDedupCacheMaxEntries)
            {
                DateTimeOffset cutoff = now - _budgetConfig.RelayDedupTtl;
                foreach (KeyValuePair<string, DateTimeOffset> kv in _relayDedupCache)
                {
                    if (kv.Value <= cutoff)
                    {
                        _relayDedupCache.TryRemove(kv.Key, out _);
                    }
                }
            }

            _relayDedupCache[packetHashHex] = now;
            return true;
        }
    }

    private bool TryConsumeGroupRelayQuota(GroupId groupId, DateTimeOffset now)
    {
        Queue<DateTimeOffset> window = _groupRelayWindows.GetOrAdd(groupId, static _ => new Queue<DateTimeOffset>());
        lock (window)
        {
            DateTimeOffset cutoff = now - TimeSpan.FromSeconds(10);
            while (window.Count > 0 && window.Peek() <= cutoff)
            {
                window.Dequeue();
            }

            if (window.Count >= _budgetConfig.HybernatingGroupRelayRateLimitPer10s)
            {
                return false;
            }

            window.Enqueue(now);
            return true;
        }
    }

    private async Task HandleIncomingDtnBundleAsync(DtnBundle bundle, byte[] rawPayload, DateTimeOffset now){
        if (bundle.ExpiresAtUtc <= now)
            return;

        bool hasLocalWatcher;
        lock (_tagsLock){
            hasLocalWatcher = _watchedTagsByAuthor.Values.Any(set => set.Contains(bundle.BlindRoutingTagHex));
        }

        if (hasLocalWatcher){
            IncomingPacketAvailable?.Invoke(new DaemonIncomingPacketDto(rawPayload, now));
        }

        int clampedMaxHops = Math.Min(bundle.MaxHops, 10);
        DateTimeOffset maxExpiry = now.AddDays(7);
        DateTimeOffset clampedExpiry = bundle.ExpiresAtUtc > maxExpiry ? maxExpiry : bundle.ExpiresAtUtc;

        if (_dmRepo is not null && bundle.HopCount < clampedMaxHops && clampedExpiry > now){
            DtnBundle stored = bundle with
            {
                HopCount = bundle.HopCount + 1,
                MaxHops = clampedMaxHops,
                ExpiresAtUtc = clampedExpiry
            };
            await _dmRepo.UpsertDtnBundleAsync(stored).ConfigureAwait(false);
            Interlocked.Increment(ref _heldDtnBundleCount);
            LogEmitted?.Invoke($"[whispernetd] Stored blind DTN bundle {bundle.BundleId.ToString("D")[..8]} (tag={bundle.BlindRoutingTagHex[..8]}..).");
        }
    }

    private async Task HandleDtnTagQueryAsync(DtnTagQuery query)
    {
        if (_dmRepo is null || _transport is null || query.BlindTagsHex.Count == 0)
            return;

        try{
            IReadOnlyList<DtnBundle> matches = await _dmRepo
                .QueryDtnBundlesByBlindTagsAsync(query.BlindTagsHex, DateTimeOffset.UtcNow)
                .ConfigureAwait(false);

            foreach (DtnBundle bundle in matches){
                var packet = new
                {
                    Kind = (int)GroupWirePacketKind.DtnBundle,
                    DtnBundle = bundle,
                    StreamId = DirectMessageStreamId
                };
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(packet);
                await _transport.SendUniAsync(query.RequesterNodeId, bytes, allowDhtLookup: true).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private static bool TryReadString(JsonElement root, out string value, params string[] path)
    {
        value = string.Empty;
        JsonElement cur = root;
        foreach (string key in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(key, out cur))
            {
                return false;
            }
        }
        if (cur.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        string? s = cur.GetString();
        if (string.IsNullOrWhiteSpace(s))
        {
            return false;
        }
        value = s;
        return true;
    }

    private static bool TryReadNodeId(JsonElement root, out NodeId nodeId, params string[] path)
    {
        if (TryReadString(root, out string val, path) ||
            TryReadString(root, out val, path.Append("Value").ToArray()))
        {
            nodeId = new NodeId(val);
            return true;
        }
        nodeId = default;
        return false;
    }

    private void RecordPeerSeen(NodeId nodeId, NodeRole role, DateTimeOffset seenAtUtc){
        if (string.IsNullOrWhiteSpace(nodeId.Value) || nodeId == SelfId)
            return;

        _onlinePeers[nodeId] = (role, seenAtUtc);
        PeerSeenAvailable?.Invoke(new DaemonPeerSeenDto(nodeId, role, seenAtUtc));

        if (_peerCache is not null)
        {
            var entry = new CachedPeerEntry(nodeId, role, null, seenAtUtc, 1, 0, 0, seenAtUtc);
            _ = _peerCache.ApplyCacheUpdateAsync(new[] { entry }, Array.Empty<NodeId>());
        }
    }

    public ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _transport?.Dispose();
        _transport = null;
        return ValueTask.CompletedTask;
    }
}
