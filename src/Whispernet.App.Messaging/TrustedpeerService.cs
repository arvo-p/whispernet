using System.Text.Json;
using Whispernet.Core;

namespace Whispernet.App.Messaging;

/// <summary>
/// Application-agnostic trustedPeer directory and organic mesh provider (used by Whispernet GUI, DMs, and future apps such as App.Feed).
/// </summary>
public interface ITrustedPeerDirectory
{
    bool RestrictDmsToTrustedPeers { get; }
    bool IsTrustedPeer(AuthorId peerAuthorId);
    TrustedPeerStatus GetStatus(AuthorId peerAuthorId);
    IReadOnlyList<TrustedPeerEntry> GetAcceptedTrustedPeers();
    IReadOnlyList<TrustedPeerEntry> GetIncomingRequests();
    IReadOnlyList<TrustedPeerEntry> GetOutgoingRequests();
    IReadOnlyList<NodeId> GetTrustedPeerNodeEndpoints(NodeId selfNodeId);

    event Action? TrustedPeersChanged;
    event Action? TrustedPeerRequestsChanged;
}

public sealed record PendingOutboundTrustedPeerPacket(
    AuthorId RecipientAuthorId,
    NodeId? TargetNodeId,
    GroupWirePacket Packet,
    DateTimeOffset QueuedAtUtc,
    Guid? PacketUuid = null,
    DateTimeOffset? LastAttemptAtUtc = null,
    DateTimeOffset? ExpiresAtUtc = null);

public sealed record MutualTrustedPeerPeerState(
    DateTimeOffset LastSyncedUtc,
    IReadOnlyList<AuthorId> MutualTrustedPeerIds);

public sealed record PersistedTrustedPeerVault(
    ulong MaxLogicalClock,
    bool RestrictDmsToTrustedPeers,
    IReadOnlyList<TrustedPeerEntry> Entries,
    IReadOnlyList<PendingOutboundTrustedPeerPacket>? PendingOutbound = null,
    IReadOnlyDictionary<string, MutualTrustedPeerPeerState>? MutualTrustedPeerSyncState = null);

/// <summary>
/// Manages persistent trustedPeer state, signed trust request/accept/reject/remove protocol,
/// out-of-band <c>whispernet://trustedpeer/...</c> links, and organic trustedPeer mesh synchronization.
/// </summary>
public sealed class TrustedpeerService : ITrustedPeerDirectory, IDisposable
{
    public const string TrustedPeerVaultRelativePath = "trusted_peers.json";
    private const string TrustedPeerLinkPrefix = "whispernet://trustedpeer/";
    public static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan DefaultPendingLifetime = TimeSpan.FromDays(7);
    public static readonly TimeSpan DefaultMutualSyncInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan PeerSeenRetryCooldown = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly IAccountService _accountService;
    private readonly TimeSpan _retryInterval;
    private readonly TimeSpan _pendingLifetime;
    private readonly object _sync = new();
    private readonly List<PendingOutboundTrustedPeerPacket> _pendingOutbound = new();
    private readonly Dictionary<AuthorId, MutualTrustedPeerPeerState> _mutualSyncByPeer = new();

    private TrustedPeerGraphState? _state;
    private AccountSession? _session;
    private IMeshTransport? _transport;
    private GroupMeshService? _meshService;
    private DirectMessagingService? _dmService;
    private bool _restrictDmsToTrustedPeers;
    private CancellationTokenSource? _retryLoopCts;

    public bool RestrictDmsToTrustedPeers
    {
        get
        {
            lock (_sync)
            {
                return _restrictDmsToTrustedPeers;
            }
        }
    }

    public int PendingOutboundCount
    {
        get
        {
            lock (_sync)
            {
                return _pendingOutbound.Count;
            }
        }
    }

    public event Action? TrustedPeersChanged;
    public event Action? TrustedPeerRequestsChanged;
    public event Action<string>? LogEmitted;

    public TrustedpeerService(
        IAccountService accountService,
        TimeSpan? retryInterval = null,
        TimeSpan? pendingLifetime = null)
    {
        _accountService = accountService ?? throw new ArgumentNullException(nameof(accountService));
        _retryInterval = retryInterval is { TotalMilliseconds: > 0 } ri ? ri : DefaultRetryInterval;
        _pendingLifetime = pendingLifetime is { TotalMilliseconds: > 0 } pl ? pl : DefaultPendingLifetime;
    }

    public void AttachMesh(
        IMeshTransport? transport,
        GroupMeshService? meshService,
        DirectMessagingService? dmService)
    {
        CancellationTokenSource? oldCts;
        CancellationTokenSource? newCts = null;
        lock (_sync)
        {
            _transport = transport;
            _meshService = meshService;
            _dmService = dmService;
            if (_dmService is not null)
            {
                _dmService.IsPeerAllowedForDm = IsAuthorAllowedForDm;
                _dmService.AcceptedTrustedPeersProvider = GetAcceptedTrustedPeers;
                _dmService.MutualTrustedPeersProvider = GetMutualTrustedPeersWith;
            }

            oldCts = _retryLoopCts;
            if (transport is not null)
            {
                newCts = new CancellationTokenSource();
                _retryLoopCts = newCts;
            }
            else
            {
                _retryLoopCts = null;
            }
        }

        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch { }
            oldCts.Dispose();
        }

        SyncOrganicMeshAndContacts();
        if (newCts is not null)
        {
            _ = RunRetryLoopAsync(newCts.Token);
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            cts = _retryLoopCts;
            _retryLoopCts = null;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private async Task RunRetryLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(_retryInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await FlushPendingOutboundAsync(ct: ct).ConfigureAwait(false);
                    await SyncMutualTrustedPeersIfDueAsync(ct: ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Keep retry loop alive across transient errors
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown
        }
    }

    public async Task LoadFromVaultAsync(AccountSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        TrustedPeerGraphState loadedState = new(session.Profile.AuthorId);
        bool restrictDms = false;
        var pending = new List<PendingOutboundTrustedPeerPacket>();
        var mutualSync = new Dictionary<AuthorId, MutualTrustedPeerPeerState>();

        try
        {
            byte[] bytes = await _accountService.ReadVaultFileAsync(session, TrustedPeerVaultRelativePath, ct).ConfigureAwait(false);
            PersistedTrustedPeerVault? persisted = JsonSerializer.Deserialize<PersistedTrustedPeerVault>(bytes, JsonOptions);
            if (persisted is not null)
            {
                loadedState.MaxLogicalClock = persisted.MaxLogicalClock;
                restrictDms = persisted.RestrictDmsToTrustedPeers;
                foreach (TrustedPeerEntry entry in persisted.Entries)
                {
                    loadedState.Entries[entry.PeerAuthorId] = entry;
                }
                if (persisted.PendingOutbound is not null)
                {
                    pending.AddRange(persisted.PendingOutbound);
                }
                if (persisted.MutualTrustedPeerSyncState is not null)
                {
                    foreach ((string k, MutualTrustedPeerPeerState v) in persisted.MutualTrustedPeerSyncState)
                    {
                        mutualSync[new AuthorId(k)] = v;
                    }
                }
            }
        }
        catch (FileNotFoundException)
        {
            // First run for this account: start with an empty trustedPeer graph
        }

        bool pruned;
        lock (_sync)
        {
            _session = session;
            _state = loadedState;
            _restrictDmsToTrustedPeers = restrictDms;
            _pendingOutbound.Clear();
            _pendingOutbound.AddRange(pending);
            _mutualSyncByPeer.Clear();
            foreach ((AuthorId k, MutualTrustedPeerPeerState v) in mutualSync)
            {
                _mutualSyncByPeer[k] = v;
            }
            pruned = PruneExpiredLocked(DateTimeOffset.UtcNow);
            if (_dmService is not null)
            {
                _dmService.IsPeerAllowedForDm = IsAuthorAllowedForDm;
                _dmService.AcceptedTrustedPeersProvider = GetAcceptedTrustedPeers;
                _dmService.MutualTrustedPeersProvider = GetMutualTrustedPeersWith;
            }
        }

        if (pruned)
        {
            await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        }

        SyncOrganicMeshAndContacts();
        await ConsumeTestLoopbackInboxAsync(session, ct).ConfigureAwait(false);
        TrustedPeersChanged?.Invoke();
        TrustedPeerRequestsChanged?.Invoke();
    }

    // [TEST-ONLY] Local filesystem mailbox for same-machine / same-daemon multi-account testing.
    private static string? GetTestLoopbackInboxDir(AccountSession session, AuthorId targetAuthorId)
    {
        string? accountsDir = Directory.GetParent(session.AccountDirectory)?.FullName;
        string? rootDir = accountsDir is not null ? Directory.GetParent(accountsDir)?.FullName : null;
        if (string.IsNullOrWhiteSpace(rootDir))
        {
            return null;
        }

        return Path.Combine(rootDir, "test-loopback-trusted-peer-inbox", targetAuthorId.Value);
    }

    public Task ConsumeTestLoopbackInboxAsync(CancellationToken ct = default)
    {
        AccountSession? session;
        lock (_sync)
        {
            session = _session;
        }
        return session is null ? Task.CompletedTask : ConsumeTestLoopbackInboxAsync(session, ct);
    }

    private async Task ConsumeTestLoopbackInboxAsync(AccountSession session, CancellationToken ct)
    {
        string? inboxDir = GetTestLoopbackInboxDir(session, session.Profile.AuthorId);
        if (string.IsNullOrWhiteSpace(inboxDir) || !Directory.Exists(inboxDir))
        {
            return;
        }

        string[] files = Directory.GetFiles(inboxDir, "*.json").OrderBy(static f => f, StringComparer.Ordinal).ToArray();
        if (files.Length == 0)
        {
            return;
        }

        int consumed = 0;
        foreach (string file in files)
        {
            try
            {
                byte[] bytes = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
                GroupWirePacket? packet = JsonSerializer.Deserialize<GroupWirePacket>(bytes);
                if (packet is not null)
                {
                    switch (packet.Kind)
                    {
                        case GroupWirePacketKind.TrustedPeerRequest when packet.TrustedPeerRequest is not null:
                            await HandleIncomingTrustedPeerRequestAsync(packet.TrustedPeerRequest, ct).ConfigureAwait(false);
                            consumed++;
                            break;
                        case GroupWirePacketKind.TrustedPeerResponse when packet.TrustedPeerResponse is not null:
                            await HandleIncomingTrustedPeerResponseAsync(packet.TrustedPeerResponse, ct).ConfigureAwait(false);
                            consumed++;
                            break;
                        case GroupWirePacketKind.TrustedPeerRemove when packet.TrustedPeerRemove is not null:
                            await HandleIncomingTrustedPeerRemoveAsync(packet.TrustedPeerRemove, ct).ConfigureAwait(false);
                            consumed++;
                            break;
                        case GroupWirePacketKind.TrustedPeerPacketAck when packet.TrustedPeerPacketAck is not null:
                            await HandleIncomingTrustedPeerPacketAckAsync(packet.TrustedPeerPacketAck, ct).ConfigureAwait(false);
                            consumed++;
                            break;
                    }
                }
            }
            catch
            {
                // Ignore malformed test loopback file
            }
            finally
            {
                try { File.Delete(file); } catch { }
            }
        }

        if (consumed > 0)
        {
            LogEmitted?.Invoke($"[TrustedPeer] [TEST-ONLY] Consumed {consumed} same-daemon loopback packet(s) from test-loopback-trusted-peer-inbox.");
        }
    }

    public bool IsAuthorAllowedForDm(AuthorId peerAuthorId)
    {
        lock (_sync)
        {
            if (!_restrictDmsToTrustedPeers)
            {
                return true;
            }

            return _state?.IsTrustedPeer(peerAuthorId) == true;
        }
    }

    public bool IsTrustedPeer(AuthorId peerAuthorId)
    {
        lock (_sync)
        {
            return _state?.IsTrustedPeer(peerAuthorId) == true;
        }
    }

    public TrustedPeerStatus GetStatus(AuthorId peerAuthorId)
    {
        lock (_sync)
        {
            return _state?.GetStatus(peerAuthorId) ?? TrustedPeerStatus.None;
        }
    }

    public IReadOnlyList<TrustedPeerEntry> GetAcceptedTrustedPeers()
    {
        lock (_sync)
        {
            return _state?.GetAcceptedTrustedPeers() ?? Array.Empty<TrustedPeerEntry>();
        }
    }

    public IReadOnlyList<TrustedPeerEntry> GetIncomingRequests()
    {
        lock (_sync)
        {
            return _state?.GetIncomingRequests() ?? Array.Empty<TrustedPeerEntry>();
        }
    }

    public IReadOnlyList<TrustedPeerEntry> GetOutgoingRequests()
    {
        lock (_sync)
        {
            if (_state is null)
            {
                return Array.Empty<TrustedPeerEntry>();
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            return _state.GetOutgoingRequests()
                .Where(e => now - e.UpdatedAtUtc < _pendingLifetime)
                .ToList();
        }
    }

    public IReadOnlyList<NodeId> GetTrustedPeerNodeEndpoints(NodeId selfNodeId)
    {
        lock (_sync)
        {
            return _state?.GetTrustedPeerEndpoints(selfNodeId) ?? Array.Empty<NodeId>();
        }
    }

    public async Task SetRestrictDmsToTrustedPeersAsync(bool restrict, CancellationToken ct = default)
    {
        AccountSession? session;
        lock (_sync)
        {
            _restrictDmsToTrustedPeers = restrict;
            session = _session;
        }

        if (session is not null)
        {
            await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        }

        TrustedPeersChanged?.Invoke();
    }

    public string CreateTrustedPeerLink(AccountSession session, NodeId selfNodeId)
    {
        ArgumentNullException.ThrowIfNull(session);
        var data = new TrustedPeerInvitationData(
            AuthorId: session.Profile.AuthorId,
            PublicKeySpkiBase64: session.Profile.PublicKeySpkiBase64,
            DisplayName: session.Profile.Username,
            BootstrapNodeId: selfNodeId);

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions);
        return $"{TrustedPeerLinkPrefix}{ToBase64Url(jsonBytes)}";
    }

    public static TrustedPeerInvitationData ParseTrustedPeerLink(string link)
    {
        if (string.IsNullOrWhiteSpace(link))
        {
            throw new ArgumentException("Trusted peer link cannot be empty.", nameof(link));
        }

        string trimmed = link.Trim();
        if (!trimmed.StartsWith(TrustedPeerLinkPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("Trusted peer link must start with 'whispernet://trustedpeer/'.");
        }

        string payload = trimmed[TrustedPeerLinkPrefix.Length..];
        byte[] jsonBytes = FromBase64Url(payload);
        TrustedPeerInvitationData data = JsonSerializer.Deserialize<TrustedPeerInvitationData>(jsonBytes, JsonOptions)
            ?? throw new InvalidDataException("Invalid trusted peer link payload.");

        if (!TrustedPeerGraphEngine.TryValidateAuthorSpki(data.AuthorId, data.PublicKeySpkiBase64, out _, out string? err))
        {
            throw new InvalidDataException($"Invalid trusted peer link identity: {err}");
        }

        return data;
    }

    public async Task<TrustedPeerEntry> SendTrustedPeerRequestAsync(
        AuthorId recipientAuthorId,
        string recipientPublicKeySpkiBase64,
        string recipientDisplayName,
        NodeId? recipientNodeId = null,
        CancellationToken ct = default)
    {
        AccountSession session;
        TrustedPeerGraphState state;
        IMeshTransport? transport;
        lock (_sync)
        {
            session = _session ?? throw new InvalidOperationException("No active unlocked account session.");
            state = _state ?? throw new InvalidOperationException("TrustedPeer graph not loaded.");
            transport = _transport;
        }

        if (recipientAuthorId == session.Profile.AuthorId)
        {
            throw new InvalidOperationException("You cannot add yourself as a trusted peer.");
        }

        if (!TrustedPeerGraphEngine.TryValidateAuthorSpki(recipientAuthorId, recipientPublicKeySpkiBase64, out _, out string? err))
        {
            throw new InvalidOperationException($"Invalid recipient public key: {err}");
        }

        TrustedPeerRequestPacket signedPacket;
        TrustedPeerEntry entry;
        lock (_sync)
        {
            TrustedPeerStatus curStatus = state.GetStatus(recipientAuthorId);
            if (curStatus == TrustedPeerStatus.Accepted)
            {
                return state.Entries[recipientAuthorId];
            }

            // If we already have a PendingIncoming from them, accept it instead!
            if (curStatus == TrustedPeerStatus.PendingIncoming)
            {
                // Fall through to accept below
                goto AcceptExisting;
            }

            ulong clock = TrustedPeerGraphEngine.NextClock(state, recipientAuthorId);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var unsigned = new TrustedPeerRequestPacket(
                PacketUuid: Guid.NewGuid(),
                SenderAuthorId: session.Profile.AuthorId,
                RecipientAuthorId: recipientAuthorId,
                SenderPublicKeySpkiBase64: session.Profile.PublicKeySpkiBase64,
                SenderDisplayName: session.Profile.Username,
                SenderNodeId: transport?.SelfId,
                LogicalClock: clock,
                SentAtUtc: now,
                SignatureBase64: string.Empty);

            byte[] sig = _accountService.SignData(session, unsigned.BuildSignableBytes());
            signedPacket = unsigned with { SignatureBase64 = Convert.ToBase64String(sig) };

            entry = new TrustedPeerEntry(
                PeerAuthorId: recipientAuthorId,
                PeerPublicKeySpkiBase64: recipientPublicKeySpkiBase64,
                DisplayName: string.IsNullOrWhiteSpace(recipientDisplayName) ? recipientAuthorId.Value : recipientDisplayName.Trim(),
                LastKnownNodeId: recipientNodeId,
                Status: TrustedPeerStatus.PendingOutgoing,
                LogicalClock: clock,
                UpdatedAtUtc: now);

            state.Entries[recipientAuthorId] = entry;
            goto Dispatch;
        }

    AcceptExisting:
        return await AcceptTrustedPeerRequestAsync(recipientAuthorId, ct).ConfigureAwait(false);

    Dispatch:
        var wirePacket = new GroupWirePacket(
            GroupWirePacketKind.TrustedPeerRequest,
            StreamId: GroupMeshService.TrustedPeerStreamId,
            TrustedPeerRequest: signedPacket);

        await SendOrQueuePacketAsync(session, recipientAuthorId, recipientNodeId, wirePacket, ct).ConfigureAwait(false);
        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        TrustedPeerRequestsChanged?.Invoke();
        LogEmitted?.Invoke($"[TrustedPeer] Sent trust request to {entry.DisplayName} ({recipientAuthorId}).");
        return entry;
    }

    public async Task<TrustedPeerEntry> AcceptTrustedPeerRequestAsync(AuthorId peerAuthorId, CancellationToken ct = default)
        => await RespondToRequestAsync(peerAuthorId, accepted: true, ct).ConfigureAwait(false);

    public async Task<TrustedPeerEntry> RejectTrustedPeerRequestAsync(AuthorId peerAuthorId, CancellationToken ct = default)
        => await RespondToRequestAsync(peerAuthorId, accepted: false, ct).ConfigureAwait(false);

    private async Task<TrustedPeerEntry> RespondToRequestAsync(AuthorId peerAuthorId, bool accepted, CancellationToken ct)
    {
        AccountSession session;
        TrustedPeerGraphState state;
        IMeshTransport? transport;
        TrustedPeerResponsePacket signedPacket;
        TrustedPeerEntry updated;
        NodeId? targetNode;

        lock (_sync)
        {
            session = _session ?? throw new InvalidOperationException("No active unlocked account session.");
            state = _state ?? throw new InvalidOperationException("TrustedPeer graph not loaded.");
            transport = _transport;

            if (!state.Entries.TryGetValue(peerAuthorId, out TrustedPeerEntry? existing) ||
                existing.Status != TrustedPeerStatus.PendingIncoming)
            {
                throw new InvalidOperationException($"No pending incoming trust request from {peerAuthorId}.");
            }

            ulong clock = TrustedPeerGraphEngine.NextClock(state, peerAuthorId);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var unsigned = new TrustedPeerResponsePacket(
                PacketUuid: Guid.NewGuid(),
                SenderAuthorId: session.Profile.AuthorId,
                RecipientAuthorId: peerAuthorId,
                SenderPublicKeySpkiBase64: session.Profile.PublicKeySpkiBase64,
                SenderDisplayName: session.Profile.Username,
                SenderNodeId: transport?.SelfId,
                Accepted: accepted,
                LogicalClock: clock,
                RespondedAtUtc: now,
                SignatureBase64: string.Empty);

            byte[] sig = _accountService.SignData(session, unsigned.BuildSignableBytes());
            signedPacket = unsigned with { SignatureBase64 = Convert.ToBase64String(sig) };

            updated = existing with
            {
                Status = accepted ? TrustedPeerStatus.Accepted : TrustedPeerStatus.Rejected,
                LogicalClock = clock,
                UpdatedAtUtc = now
            };
            state.Entries[peerAuthorId] = updated;
            targetNode = existing.LastKnownNodeId;
        }

        var wirePacket = new GroupWirePacket(
            GroupWirePacketKind.TrustedPeerResponse,
            StreamId: GroupMeshService.TrustedPeerStreamId,
            TrustedPeerResponse: signedPacket);

        await SendOrQueuePacketAsync(session, peerAuthorId, targetNode, wirePacket, ct).ConfigureAwait(false);
        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        SyncOrganicMeshAndContacts();
        TrustedPeersChanged?.Invoke();
        TrustedPeerRequestsChanged?.Invoke();
        LogEmitted?.Invoke($"[TrustedPeer] {(accepted ? "Accepted" : "Rejected")} trust request from {updated.DisplayName}.");
        return updated;
    }

    public async Task RemoveTrustedPeerAsync(AuthorId peerAuthorId, CancellationToken ct = default)
    {
        AccountSession session;
        TrustedPeerGraphState state;
        TrustedPeerRemovePacket? signedPacket = null;
        NodeId? targetNode = null;
        string displayName = peerAuthorId.Value;

        lock (_sync)
        {
            session = _session ?? throw new InvalidOperationException("No active unlocked account session.");
            state = _state ?? throw new InvalidOperationException("TrustedPeer graph not loaded.");

            if (!state.Entries.TryGetValue(peerAuthorId, out TrustedPeerEntry? existing))
            {
                return;
            }

            displayName = existing.DisplayName;
            targetNode = existing.LastKnownNodeId;
            ulong clock = TrustedPeerGraphEngine.NextClock(state, peerAuthorId);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            var unsigned = new TrustedPeerRemovePacket(
                PacketUuid: Guid.NewGuid(),
                SenderAuthorId: session.Profile.AuthorId,
                RecipientAuthorId: peerAuthorId,
                SenderPublicKeySpkiBase64: session.Profile.PublicKeySpkiBase64,
                LogicalClock: clock,
                RemovedAtUtc: now,
                SignatureBase64: string.Empty);

            byte[] sig = _accountService.SignData(session, unsigned.BuildSignableBytes());
            signedPacket = unsigned with { SignatureBase64 = Convert.ToBase64String(sig) };

            state.Entries[peerAuthorId] = existing with
            {
                Status = TrustedPeerStatus.Removed,
                LogicalClock = clock,
                UpdatedAtUtc = now
            };
        }

        if (signedPacket is not null)
        {
            var wirePacket = new GroupWirePacket(
                GroupWirePacketKind.TrustedPeerRemove,
                StreamId: GroupMeshService.TrustedPeerStreamId,
                TrustedPeerRemove: signedPacket);

            await SendOrQueuePacketAsync(session, peerAuthorId, targetNode, wirePacket, ct).ConfigureAwait(false);
        }

        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        SyncOrganicMeshAndContacts();
        TrustedPeersChanged?.Invoke();
        TrustedPeerRequestsChanged?.Invoke();
        LogEmitted?.Invoke($"[TrustedPeer] Removed {displayName} from trusted peers.");
    }

    public async Task HandleIncomingTrustedPeerRequestAsync(TrustedPeerRequestPacket packet, CancellationToken ct = default)
    {
        AccountSession? session;
        TrustedPeerGraphState? state;
        bool autoAccepted;
        bool isDuplicateRetry;

        lock (_sync)
        {
            session = _session;
            state = _state;
            if (session is null || state is null)
            {
                return;
            }

            if (!TrustedPeerGraphEngine.TryApplyIncomingRequest(state, packet, _accountService.VerifySignature, out autoAccepted, out isDuplicateRetry, out string? error))
            {
                if (isDuplicateRetry)
                {
                    goto SendAckOnly;
                }
                LogEmitted?.Invoke($"[TrustedPeer] Ignored incoming TrustedPeerRequest: {error}");
                return;
            }

            if (autoAccepted)
            {
                _pendingOutbound.RemoveAll(p =>
                    p.RecipientAuthorId == packet.SenderAuthorId &&
                    p.Packet.Kind == GroupWirePacketKind.TrustedPeerRequest);
            }
        }

        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        SyncOrganicMeshAndContacts();
        if (autoAccepted)
        {
            TrustedPeersChanged?.Invoke();
        }
        TrustedPeerRequestsChanged?.Invoke();
        LogEmitted?.Invoke(autoAccepted
            ? $"[TrustedPeer] Mutual trusted peer request with {packet.SenderDisplayName} auto-accepted."
            : $"[TrustedPeer] Received trust request from {packet.SenderDisplayName}.");

    SendAckOnly:
        await SendTrustedPeerPacketAckAsync(session, packet.PacketUuid, packet.SenderAuthorId, packet.SenderNodeId, ct).ConfigureAwait(false);
    }

    public async Task HandleIncomingTrustedPeerResponseAsync(TrustedPeerResponsePacket packet, CancellationToken ct = default)
    {
        AccountSession? session;
        TrustedPeerGraphState? state;
        bool isDuplicateRetry;

        lock (_sync)
        {
            session = _session;
            state = _state;
            if (session is null || state is null)
            {
                return;
            }

            if (!TrustedPeerGraphEngine.TryApplyIncomingResponse(state, packet, _accountService.VerifySignature, out isDuplicateRetry, out string? error))
            {
                if (isDuplicateRetry)
                {
                    goto SendAckOnly;
                }
                LogEmitted?.Invoke($"[TrustedPeer] Ignored incoming TrustedPeerResponse: {error}");
                return;
            }

            // Response received: no need to keep retrying the original TrustedPeerRequest
            _pendingOutbound.RemoveAll(p =>
                p.RecipientAuthorId == packet.SenderAuthorId &&
                p.Packet.Kind == GroupWirePacketKind.TrustedPeerRequest);
        }

        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        SyncOrganicMeshAndContacts();
        TrustedPeersChanged?.Invoke();
        TrustedPeerRequestsChanged?.Invoke();
        LogEmitted?.Invoke($"[TrustedPeer] {packet.SenderDisplayName} {(packet.Accepted ? "accepted" : "rejected")} your trust request.");

    SendAckOnly:
        await SendTrustedPeerPacketAckAsync(session, packet.PacketUuid, packet.SenderAuthorId, packet.SenderNodeId, ct).ConfigureAwait(false);
    }

    public async Task HandleIncomingTrustedPeerPacketAckAsync(TrustedPeerPacketAck ack, CancellationToken ct = default)
    {
        AccountSession? session;
        bool removed = false;

        lock (_sync)
        {
            session = _session;
            TrustedPeerGraphState? state = _state;
            if (session is null || state is null)
            {
                return;
            }

            if (!TrustedPeerGraphEngine.TryVerifyAckSignature(state, ack, _accountService.VerifySignature, out string? error))
            {
                LogEmitted?.Invoke($"[TrustedPeer] Ignored incoming TrustedPeerPacketAck: {error}");
                return;
            }

            int count = _pendingOutbound.RemoveAll(p =>
                p.RecipientAuthorId == ack.SenderAuthorId &&
                (GetPacketUuid(p.Packet) ?? p.PacketUuid) == ack.AckedPacketUuid);
            removed = count > 0;

            if (ack.SenderNodeId is NodeId senderNode &&
                state.Entries.TryGetValue(ack.SenderAuthorId, out TrustedPeerEntry? entry) &&
                entry.LastKnownNodeId != senderNode)
            {
                state.Entries[ack.SenderAuthorId] = entry with { LastKnownNodeId = senderNode };
            }
        }

        if (removed)
        {
            await SaveToVaultAsync(session, ct).ConfigureAwait(false);
            LogEmitted?.Invoke($"[TrustedPeer] Received ACK for packet {ack.AckedPacketUuid:N} from {ack.SenderAuthorId}.");
        }
    }

    public async Task HandleIncomingTrustedPeerRemoveAsync(TrustedPeerRemovePacket packet, CancellationToken ct = default)
    {
        AccountSession? session;
        TrustedPeerGraphState? state;

        lock (_sync)
        {
            session = _session;
            state = _state;
            if (session is null || state is null)
            {
                return;
            }

            if (!TrustedPeerGraphEngine.TryApplyIncomingRemove(state, packet, _accountService.VerifySignature, out string? error))
            {
                LogEmitted?.Invoke($"[TrustedPeer] Ignored incoming TrustedPeerRemove: {error}");
                return;
            }
        }

        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        SyncOrganicMeshAndContacts();
        TrustedPeersChanged?.Invoke();
        TrustedPeerRequestsChanged?.Invoke();
        LogEmitted?.Invoke($"[TrustedPeer] {packet.SenderAuthorId} removed trust relationship.");
    }

    public async Task FlushPendingOutboundAsync(
        NodeId? connectedNodeId = null,
        bool forceImmediate = false,
        CancellationToken ct = default)
    {
        AccountSession? session;
        IMeshTransport? transport;
        List<PendingOutboundTrustedPeerPacket> snapshot;
        bool pruned;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        lock (_sync)
        {
            session = _session;
            transport = _transport;
            if (session is null)
            {
                return;
            }

            pruned = PruneExpiredLocked(now);
            if (transport is null || _pendingOutbound.Count == 0)
            {
                snapshot = new List<PendingOutboundTrustedPeerPacket>();
            }
            else
            {
                snapshot = _pendingOutbound
                    .Where(p =>
                        (connectedNodeId is null || p.TargetNodeId == connectedNodeId) &&
                        IsDueForAttempt(p, now, connectedNodeId is not null || forceImmediate))
                    .ToList();
            }
        }

        if (pruned)
        {
            await SaveToVaultAsync(session, ct).ConfigureAwait(false);
            TrustedPeerRequestsChanged?.Invoke();
        }

        if (transport is null || snapshot.Count == 0)
        {
            return;
        }

        var attemptedUuids = new HashSet<Guid>();
        foreach (PendingOutboundTrustedPeerPacket item in snapshot)
        {
            NodeId? target = item.TargetNodeId ?? ResolveKnownNodeId(item.RecipientAuthorId);
            if (target is not NodeId nodeId)
            {
                continue;
            }

            Guid? uuid = GetPacketUuid(item.Packet) ?? item.PacketUuid;
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(item.Packet);
            try
            {
                await transport.SendUniAsync(nodeId, bytes, ct: ct).ConfigureAwait(false);
            }
            catch
            {
                // Peer still offline; keep queued for next retry
            }

            if (uuid is Guid id)
            {
                attemptedUuids.Add(id);
            }
        }

        if (attemptedUuids.Count > 0)
        {
            lock (_sync)
            {
                for (int i = 0; i < _pendingOutbound.Count; i++)
                {
                    PendingOutboundTrustedPeerPacket p = _pendingOutbound[i];
                    Guid? id = GetPacketUuid(p.Packet) ?? p.PacketUuid;
                    if (id is Guid gid && attemptedUuids.Contains(gid))
                    {
                        _pendingOutbound[i] = p with { LastAttemptAtUtc = now };
                    }
                }
            }
            await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        }
    }

    private bool IsDueForAttempt(PendingOutboundTrustedPeerPacket packet, DateTimeOffset now, bool peerConnectedOrForced)
    {
        if (packet.LastAttemptAtUtc is not DateTimeOffset lastAttempt)
        {
            return true;
        }

        TimeSpan elapsed = now - lastAttempt;
        return peerConnectedOrForced
            ? elapsed >= PeerSeenRetryCooldown
            : elapsed >= _retryInterval;
    }

    private bool PruneExpiredLocked(DateTimeOffset nowUtc)
    {
        bool changed = false;
        if (_state is not null)
        {
            IReadOnlyList<AuthorId> expiredPeers = TrustedPeerGraphEngine.PruneExpiredPendingOutgoing(_state, nowUtc, _pendingLifetime);
            if (expiredPeers.Count > 0)
            {
                changed = true;
                var expiredSet = expiredPeers.ToHashSet();
                _pendingOutbound.RemoveAll(p => expiredSet.Contains(p.RecipientAuthorId));
                foreach (AuthorId peer in expiredPeers)
                {
                    LogEmitted?.Invoke($"[TrustedPeer] Expired outgoing trust request to {peer} after {_pendingLifetime.TotalDays:0} days.");
                }
            }
        }

        int removedOutbound = _pendingOutbound.RemoveAll(p =>
            (p.ExpiresAtUtc ?? (p.QueuedAtUtc + _pendingLifetime)) <= nowUtc);
        if (removedOutbound > 0)
        {
            changed = true;
        }

        return changed;
    }

    private static Guid? GetPacketUuid(GroupWirePacket packet)
        => packet.TrustedPeerRequest?.PacketUuid
           ?? packet.TrustedPeerResponse?.PacketUuid
           ?? packet.TrustedPeerRemove?.PacketUuid;

    private async Task SendTrustedPeerPacketAckAsync(
        AccountSession session,
        Guid ackedPacketUuid,
        AuthorId recipientAuthorId,
        NodeId? targetNodeId,
        CancellationToken ct)
    {
        IMeshTransport? transport;
        NodeId? resolvedNode;
        lock (_sync)
        {
            transport = _transport;
            resolvedNode = targetNodeId ?? ResolveKnownNodeId(recipientAuthorId);
        }

        var unsigned = new TrustedPeerPacketAck(
            AckedPacketUuid: ackedPacketUuid,
            SenderAuthorId: session.Profile.AuthorId,
            RecipientAuthorId: recipientAuthorId,
            SenderPublicKeySpkiBase64: session.Profile.PublicKeySpkiBase64,
            SenderNodeId: transport?.SelfId,
            AckedAtUtc: DateTimeOffset.UtcNow,
            SignatureBase64: string.Empty);

        byte[] sig = _accountService.SignData(session, unsigned.BuildSignableBytes());
        TrustedPeerPacketAck signedAck = unsigned with { SignatureBase64 = Convert.ToBase64String(sig) };
        var wirePacket = new GroupWirePacket(
            GroupWirePacketKind.TrustedPeerPacketAck,
            StreamId: GroupMeshService.TrustedPeerStreamId,
            TrustedPeerPacketAck: signedAck);

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(wirePacket);

        bool isLocalLoopbackTarget = transport is not null && resolvedNode == transport.SelfId;
        if (!isLocalLoopbackTarget && resolvedNode is null)
        {
            string? accountsDir = Directory.GetParent(session.AccountDirectory)?.FullName;
            isLocalLoopbackTarget = accountsDir is not null && Directory.Exists(Path.Combine(accountsDir, recipientAuthorId.Value));
        }

        if (isLocalLoopbackTarget)
        {
            string? inboxDir = GetTestLoopbackInboxDir(session, recipientAuthorId);
            if (!string.IsNullOrWhiteSpace(inboxDir))
            {
                try
                {
                    Directory.CreateDirectory(inboxDir);
                    string filePath = Path.Combine(inboxDir, $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid():N}.json");
                    await File.WriteAllBytesAsync(filePath, bytes, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort loopback ACK
                }
            }
        }

        if (transport is not null && resolvedNode is NodeId nodeId)
        {
            try
            {
                await transport.SendUniAsync(nodeId, bytes, ct: ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort ACK; sender will retry if ACK was lost
            }
        }
    }

    private NodeId? ResolveKnownNodeId(AuthorId authorId)
    {
        lock (_sync)
        {
            if (_state is not null &&
                _state.Entries.TryGetValue(authorId, out TrustedPeerEntry? entry) &&
                entry.LastKnownNodeId is NodeId nid)
            {
                return nid;
            }
            return null;
        }
    }

    private async Task SendOrQueuePacketAsync(
        AccountSession session,
        AuthorId recipientAuthorId,
        NodeId? targetNodeId,
        GroupWirePacket packet,
        CancellationToken ct)
    {
        IMeshTransport? transport;
        lock (_sync)
        {
            transport = _transport;
        }

        bool loopbackDelivered = false;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(packet);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // [TEST-ONLY] When recipient is a local account on this same machine/daemon (either SelfId or local account folder),
        // also drop the signed packet into test-loopback-trusted-peer-inbox so switching accounts in one GUI receives it.
        bool isLocalLoopbackTarget = transport is not null && targetNodeId == transport.SelfId;
        if (!isLocalLoopbackTarget && targetNodeId is null)
        {
            string? accountsDir = Directory.GetParent(session.AccountDirectory)?.FullName;
            isLocalLoopbackTarget = accountsDir is not null && Directory.Exists(Path.Combine(accountsDir, recipientAuthorId.Value));
        }

        if (isLocalLoopbackTarget)
        {
            string? inboxDir = GetTestLoopbackInboxDir(session, recipientAuthorId);
            if (!string.IsNullOrWhiteSpace(inboxDir))
            {
                Directory.CreateDirectory(inboxDir);
                string filePath = Path.Combine(inboxDir, $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid():N}.json");
                await File.WriteAllBytesAsync(filePath, bytes, ct).ConfigureAwait(false);
                LogEmitted?.Invoke($"[TrustedPeer] [TEST-ONLY] Same-daemon loopback: wrote signed packet for {recipientAuthorId} to test-loopback-trusted-peer-inbox.");
                loopbackDelivered = true;
            }
        }

        // Queue outbound TrustedPeerRequest/TrustedPeerResponse/TrustedPeerRemove until an explicit TrustedPeerPacketAck is received (or 7-day TTL expires),
        // unless this is purely a local same-daemon loopback delivery.
        if (!loopbackDelivered)
        {
            Guid? packetUuid = GetPacketUuid(packet);
            lock (_sync)
            {
                _pendingOutbound.RemoveAll(p =>
                    p.RecipientAuthorId == recipientAuthorId &&
                    p.Packet.Kind == packet.Kind);
                _pendingOutbound.Add(new PendingOutboundTrustedPeerPacket(
                    recipientAuthorId,
                    targetNodeId,
                    packet,
                    now,
                    PacketUuid: packetUuid,
                    LastAttemptAtUtc: now,
                    ExpiresAtUtc: now + _pendingLifetime));
            }
        }

        if (transport is not null && targetNodeId is NodeId nodeId)
        {
            try
            {
                await transport.SendUniAsync(nodeId, bytes, ct: ct).ConfigureAwait(false);
            }
            catch
            {
                // Peer offline or unreachable; queued in _pendingOutbound for 30-min retries until ACK or 7-day expiration
            }
        }
    }

    private void SyncOrganicMeshAndContacts()
    {
        TrustedPeerGraphState? state;
        IMeshTransport? transport;
        GroupMeshService? meshService;
        DirectMessagingService? dmService;

        lock (_sync)
        {
            state = _state;
            transport = _transport;
            meshService = _meshService;
            dmService = _dmService;
        }

        if (state is null)
        {
            return;
        }

        IReadOnlyList<TrustedPeerEntry> trustedPeers = state.GetAcceptedTrustedPeers();
        if (dmService is not null)
        {
            foreach (TrustedPeerEntry f in trustedPeers)
            {
                dmService.RegisterContact(f.PeerAuthorId, f.PeerPublicKeySpkiBase64, f.LastKnownNodeId);
            }
        }

        if (meshService is not null && transport is not null)
        {
            meshService.RegisterOrganicTrustedPeerMesh(state.GetTrustedPeerEndpoints(transport.SelfId));
        }
    }

    public IReadOnlySet<AuthorId> GetMutualTrustedPeersWith(AuthorId peerAuthorId)
    {
        lock (_sync)
        {
            if (_mutualSyncByPeer.TryGetValue(peerAuthorId, out MutualTrustedPeerPeerState? state) &&
                state.MutualTrustedPeerIds.Count > 0)
            {
                return state.MutualTrustedPeerIds.ToHashSet();
            }
            return new HashSet<AuthorId>();
        }
    }

    public async Task SyncMutualTrustedPeersIfDueAsync(NodeId? connectedNodeId = null, CancellationToken ct = default)
    {
        AccountSession? session;
        IMeshTransport? transport;
        List<TrustedPeerEntry> dueTrustedPeers;
        List<TrustedPeerEntry> allAccepted;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        lock (_sync)
        {
            session = _session;
            transport = _transport;
            if (session is null || transport is null || _state is null)
            {
                return;
            }

            allAccepted = _state.GetAcceptedTrustedPeers().ToList();
            if (allAccepted.Count <= 1)
            {
                return;
            }

            dueTrustedPeers = allAccepted
                .Where(f =>
                    f.LastKnownNodeId is NodeId nid &&
                    (connectedNodeId is null || nid == connectedNodeId) &&
                    (!_mutualSyncByPeer.TryGetValue(f.PeerAuthorId, out MutualTrustedPeerPeerState? st) ||
                     now - st.LastSyncedUtc >= DefaultMutualSyncInterval))
                .ToList();
        }

        if (dueTrustedPeers.Count == 0)
        {
            return;
        }

        long dayIndex = now.ToUnixTimeSeconds() / 86400L;
        bool anySent = false;

        foreach (TrustedPeerEntry peer in dueTrustedPeers)
        {
            if (peer.LastKnownNodeId is not NodeId targetNode)
            {
                continue;
            }

            if (await SendMutualTrustedPeerSyncToPeerAsync(session, transport, peer, allAccepted, dayIndex, now, ct).ConfigureAwait(false))
            {
                anySent = true;
            }
        }

        if (anySent)
        {
            await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> SendMutualTrustedPeerSyncToPeerAsync(
        AccountSession session,
        IMeshTransport transport,
        TrustedPeerEntry peer,
        IReadOnlyList<TrustedPeerEntry> allAccepted,
        long dayIndex,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        if (peer.LastKnownNodeId is not NodeId targetNode)
        {
            return false;
        }

        byte[] peerSpki;
        try
        {
            peerSpki = Convert.FromBase64String(peer.PeerPublicKeySpkiBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        byte[] pairSecret = _accountService.DerivePairSecret(session, peerSpki);
        var hashes = new List<string>(allAccepted.Count);
        try
        {
            foreach (TrustedPeerEntry other in allAccepted)
            {
                if (other.PeerAuthorId == peer.PeerAuthorId || other.PeerAuthorId == session.Profile.AuthorId)
                {
                    continue;
                }
                hashes.Add(AccountCrypto.ComputeMutualTrustedPeerHashHex(pairSecret, dayIndex, other.PeerAuthorId));
            }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(pairSecret);
        }

        var unsigned = new MutualTrustedPeerSyncPacket(
            PacketUuid: Guid.NewGuid(),
            SenderAuthorId: session.Profile.AuthorId,
            RecipientAuthorId: peer.PeerAuthorId,
            SenderPublicKeySpkiBase64: session.Profile.PublicKeySpkiBase64,
            SenderNodeId: transport.SelfId,
            DayIndex: dayIndex,
            SaltedTrustedPeerHashesHex: hashes,
            SentAtUtc: nowUtc,
            SignatureBase64: string.Empty);

        byte[] sig = _accountService.SignData(session, unsigned.BuildSignableBytes());
        MutualTrustedPeerSyncPacket signed = unsigned with { SignatureBase64 = Convert.ToBase64String(sig) };
        var wire = new GroupWirePacket(
            GroupWirePacketKind.MutualTrustedPeerSync,
            StreamId: GroupMeshService.TrustedPeerStreamId,
            MutualTrustedPeerSync: signed);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(wire);

        lock (_sync)
        {
            IReadOnlyList<AuthorId> existingMutuals = _mutualSyncByPeer.TryGetValue(peer.PeerAuthorId, out MutualTrustedPeerPeerState? prev)
                ? prev.MutualTrustedPeerIds
                : Array.Empty<AuthorId>();
            _mutualSyncByPeer[peer.PeerAuthorId] = new MutualTrustedPeerPeerState(nowUtc, existingMutuals);
        }

        try
        {
            await transport.SendUniAsync(targetNode, bytes, ct: ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task HandleIncomingMutualTrustedPeerSyncAsync(MutualTrustedPeerSyncPacket packet, CancellationToken ct = default)
    {
        AccountSession? session;
        IMeshTransport? transport;
        TrustedPeerEntry? senderEntry;
        List<TrustedPeerEntry> allAccepted;
        bool shouldReplySync = false;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long currentDay = now.ToUnixTimeSeconds() / 86400L;

        if (Math.Abs(packet.DayIndex - currentDay) > 1)
        {
            LogEmitted?.Invoke($"[TrustedPeer] Ignored MutualTrustedPeerSync from {packet.SenderAuthorId}: dayIndex {packet.DayIndex} out of window.");
            return;
        }

        lock (_sync)
        {
            session = _session;
            transport = _transport;
            if (session is null || _state is null)
            {
                return;
            }

            if (!TrustedPeerGraphEngine.TryVerifyMutualTrustedPeerSyncSignature(_state, packet, _accountService.VerifySignature, out string? error))
            {
                LogEmitted?.Invoke($"[TrustedPeer] Ignored MutualTrustedPeerSync: {error}");
                return;
            }

            if (!_state.Entries.TryGetValue(packet.SenderAuthorId, out senderEntry) ||
                senderEntry.Status != TrustedPeerStatus.Accepted)
            {
                return;
            }

            if (packet.SenderNodeId is NodeId sn && senderEntry.LastKnownNodeId != sn)
            {
                senderEntry = senderEntry with { LastKnownNodeId = sn };
                _state.Entries[packet.SenderAuthorId] = senderEntry;
            }

            allAccepted = _state.GetAcceptedTrustedPeers().ToList();
        }

        byte[] peerSpki;
        try
        {
            peerSpki = Convert.FromBase64String(packet.SenderPublicKeySpkiBase64);
        }
        catch (FormatException)
        {
            return;
        }

        var remoteHashSet = new HashSet<string>(packet.SaltedTrustedPeerHashesHex, StringComparer.OrdinalIgnoreCase);
        var mutualIds = new List<AuthorId>();
        byte[] pairSecret = _accountService.DerivePairSecret(session, peerSpki);
        try
        {
            foreach (TrustedPeerEntry localTrustedPeer in allAccepted)
            {
                if (localTrustedPeer.PeerAuthorId == packet.SenderAuthorId || localTrustedPeer.PeerAuthorId == session.Profile.AuthorId)
                {
                    continue;
                }
                string expectedHash = AccountCrypto.ComputeMutualTrustedPeerHashHex(pairSecret, packet.DayIndex, localTrustedPeer.PeerAuthorId);
                if (remoteHashSet.Contains(expectedHash))
                {
                    mutualIds.Add(localTrustedPeer.PeerAuthorId);
                }
            }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(pairSecret);
        }

        lock (_sync)
        {
            DateTimeOffset prevSync = _mutualSyncByPeer.TryGetValue(packet.SenderAuthorId, out MutualTrustedPeerPeerState? prev)
                ? prev.LastSyncedUtc
                : DateTimeOffset.MinValue;
            shouldReplySync = transport is not null && now - prevSync >= DefaultMutualSyncInterval;
            _mutualSyncByPeer[packet.SenderAuthorId] = new MutualTrustedPeerPeerState(
                prevSync == DateTimeOffset.MinValue ? DateTimeOffset.MinValue : prevSync,
                mutualIds);
        }

        if (shouldReplySync && transport is not null && senderEntry is not null)
        {
            await SendMutualTrustedPeerSyncToPeerAsync(session, transport, senderEntry, allAccepted, currentDay, now, ct).ConfigureAwait(false);
        }

        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        LogEmitted?.Invoke($"[TrustedPeer] Synced {mutualIds.Count} mutual trusted peer(s) with {senderEntry?.DisplayName ?? packet.SenderAuthorId.Value}.");
    }

    private async Task SaveToVaultAsync(AccountSession session, CancellationToken ct)
    {
        PersistedTrustedPeerVault snapshot;
        lock (_sync)
        {
            TrustedPeerGraphState state = _state ?? new TrustedPeerGraphState(session.Profile.AuthorId);
            snapshot = new PersistedTrustedPeerVault(
                MaxLogicalClock: state.MaxLogicalClock,
                RestrictDmsToTrustedPeers: _restrictDmsToTrustedPeers,
                Entries: state.Entries.Values.ToList(),
                PendingOutbound: _pendingOutbound.ToList(),
                MutualTrustedPeerSyncState: _mutualSyncByPeer.ToDictionary(
                    static kv => kv.Key.Value,
                    static kv => kv.Value,
                    StringComparer.Ordinal));
        }

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
        await _accountService.WriteVaultFileAsync(session, TrustedPeerVaultRelativePath, bytes, ct).ConfigureAwait(false);
    }

    private static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        string padded = value.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }
}
