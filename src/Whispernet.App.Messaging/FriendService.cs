using System.Text.Json;
using Whispernet.Core;

namespace Whispernet.App.Messaging;

/// <summary>
/// Application-agnostic friend directory and organic mesh provider (used by Whispernet GUI, DMs, and future apps such as App.Feed).
/// </summary>
public interface IFriendDirectory
{
    bool RestrictDmsToFriends { get; }
    bool IsFriend(AuthorId peerAuthorId);
    FriendStatus GetStatus(AuthorId peerAuthorId);
    IReadOnlyList<FriendEntry> GetAcceptedFriends();
    IReadOnlyList<FriendEntry> GetIncomingRequests();
    IReadOnlyList<FriendEntry> GetOutgoingRequests();
    IReadOnlyList<NodeId> GetFriendNodeEndpoints(NodeId selfNodeId);

    event Action? FriendsChanged;
    event Action? FriendRequestsChanged;
}

public sealed record PendingOutboundFriendPacket(
    AuthorId RecipientAuthorId,
    NodeId? TargetNodeId,
    GroupWirePacket Packet,
    DateTimeOffset QueuedAtUtc,
    Guid? PacketUuid = null,
    DateTimeOffset? LastAttemptAtUtc = null,
    DateTimeOffset? ExpiresAtUtc = null);

public sealed record MutualFriendPeerState(
    DateTimeOffset LastSyncedUtc,
    IReadOnlyList<AuthorId> MutualFriendIds);

public sealed record PersistedFriendVault(
    ulong MaxLogicalClock,
    bool RestrictDmsToFriends,
    IReadOnlyList<FriendEntry> Entries,
    IReadOnlyList<PendingOutboundFriendPacket>? PendingOutbound = null,
    IReadOnlyDictionary<string, MutualFriendPeerState>? MutualFriendSyncState = null);

/// <summary>
/// Manages persistent friend state, signed friend request/accept/reject/remove protocol,
/// out-of-band <c>whispernet://friend/...</c> links, and organic friend mesh synchronization.
/// </summary>
public sealed class FriendService : IFriendDirectory, IDisposable
{
    public const string FriendVaultRelativePath = "friends.json";
    private const string FriendLinkPrefix = "whispernet://friend/";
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
    private readonly List<PendingOutboundFriendPacket> _pendingOutbound = new();
    private readonly Dictionary<AuthorId, MutualFriendPeerState> _mutualSyncByPeer = new();

    private FriendGraphState? _state;
    private AccountSession? _session;
    private IMeshTransport? _transport;
    private GroupMeshService? _meshService;
    private DirectMessagingService? _dmService;
    private bool _restrictDmsToFriends;
    private CancellationTokenSource? _retryLoopCts;

    public bool RestrictDmsToFriends
    {
        get
        {
            lock (_sync)
            {
                return _restrictDmsToFriends;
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

    public event Action? FriendsChanged;
    public event Action? FriendRequestsChanged;
    public event Action<string>? LogEmitted;

    public FriendService(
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
                _dmService.AcceptedFriendsProvider = GetAcceptedFriends;
                _dmService.MutualFriendsProvider = GetMutualFriendsWith;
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
                    await SyncMutualFriendsIfDueAsync(ct: ct).ConfigureAwait(false);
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

        FriendGraphState loadedState = new(session.Profile.AuthorId);
        bool restrictDms = false;
        var pending = new List<PendingOutboundFriendPacket>();
        var mutualSync = new Dictionary<AuthorId, MutualFriendPeerState>();

        try
        {
            byte[] bytes = await _accountService.ReadVaultFileAsync(session, FriendVaultRelativePath, ct).ConfigureAwait(false);
            PersistedFriendVault? persisted = JsonSerializer.Deserialize<PersistedFriendVault>(bytes, JsonOptions);
            if (persisted is not null)
            {
                loadedState.MaxLogicalClock = persisted.MaxLogicalClock;
                restrictDms = persisted.RestrictDmsToFriends;
                foreach (FriendEntry entry in persisted.Entries)
                {
                    loadedState.Entries[entry.PeerAuthorId] = entry;
                }
                if (persisted.PendingOutbound is not null)
                {
                    pending.AddRange(persisted.PendingOutbound);
                }
                if (persisted.MutualFriendSyncState is not null)
                {
                    foreach ((string k, MutualFriendPeerState v) in persisted.MutualFriendSyncState)
                    {
                        mutualSync[new AuthorId(k)] = v;
                    }
                }
            }
        }
        catch (FileNotFoundException)
        {
            // First run for this account: start with an empty friend graph
        }

        bool pruned;
        lock (_sync)
        {
            _session = session;
            _state = loadedState;
            _restrictDmsToFriends = restrictDms;
            _pendingOutbound.Clear();
            _pendingOutbound.AddRange(pending);
            _mutualSyncByPeer.Clear();
            foreach ((AuthorId k, MutualFriendPeerState v) in mutualSync)
            {
                _mutualSyncByPeer[k] = v;
            }
            pruned = PruneExpiredLocked(DateTimeOffset.UtcNow);
            if (_dmService is not null)
            {
                _dmService.IsPeerAllowedForDm = IsAuthorAllowedForDm;
                _dmService.AcceptedFriendsProvider = GetAcceptedFriends;
                _dmService.MutualFriendsProvider = GetMutualFriendsWith;
            }
        }

        if (pruned)
        {
            await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        }

        SyncOrganicMeshAndContacts();
        await ConsumeTestLoopbackInboxAsync(session, ct).ConfigureAwait(false);
        FriendsChanged?.Invoke();
        FriendRequestsChanged?.Invoke();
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

        return Path.Combine(rootDir, "test-loopback-friend-inbox", targetAuthorId.Value);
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
                        case GroupWirePacketKind.FriendRequest when packet.FriendRequest is not null:
                            await HandleIncomingFriendRequestAsync(packet.FriendRequest, ct).ConfigureAwait(false);
                            consumed++;
                            break;
                        case GroupWirePacketKind.FriendResponse when packet.FriendResponse is not null:
                            await HandleIncomingFriendResponseAsync(packet.FriendResponse, ct).ConfigureAwait(false);
                            consumed++;
                            break;
                        case GroupWirePacketKind.FriendRemove when packet.FriendRemove is not null:
                            await HandleIncomingFriendRemoveAsync(packet.FriendRemove, ct).ConfigureAwait(false);
                            consumed++;
                            break;
                        case GroupWirePacketKind.FriendPacketAck when packet.FriendPacketAck is not null:
                            await HandleIncomingFriendPacketAckAsync(packet.FriendPacketAck, ct).ConfigureAwait(false);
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
            LogEmitted?.Invoke($"[Friend] [TEST-ONLY] Consumed {consumed} same-daemon loopback packet(s) from test-loopback-friend-inbox.");
        }
    }

    public bool IsAuthorAllowedForDm(AuthorId peerAuthorId)
    {
        lock (_sync)
        {
            if (!_restrictDmsToFriends)
            {
                return true;
            }

            return _state?.IsFriend(peerAuthorId) == true;
        }
    }

    public bool IsFriend(AuthorId peerAuthorId)
    {
        lock (_sync)
        {
            return _state?.IsFriend(peerAuthorId) == true;
        }
    }

    public FriendStatus GetStatus(AuthorId peerAuthorId)
    {
        lock (_sync)
        {
            return _state?.GetStatus(peerAuthorId) ?? FriendStatus.None;
        }
    }

    public IReadOnlyList<FriendEntry> GetAcceptedFriends()
    {
        lock (_sync)
        {
            return _state?.GetAcceptedFriends() ?? Array.Empty<FriendEntry>();
        }
    }

    public IReadOnlyList<FriendEntry> GetIncomingRequests()
    {
        lock (_sync)
        {
            return _state?.GetIncomingRequests() ?? Array.Empty<FriendEntry>();
        }
    }

    public IReadOnlyList<FriendEntry> GetOutgoingRequests()
    {
        lock (_sync)
        {
            if (_state is null)
            {
                return Array.Empty<FriendEntry>();
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            return _state.GetOutgoingRequests()
                .Where(e => now - e.UpdatedAtUtc < _pendingLifetime)
                .ToList();
        }
    }

    public IReadOnlyList<NodeId> GetFriendNodeEndpoints(NodeId selfNodeId)
    {
        lock (_sync)
        {
            return _state?.GetFriendEndpoints(selfNodeId) ?? Array.Empty<NodeId>();
        }
    }

    public async Task SetRestrictDmsToFriendsAsync(bool restrict, CancellationToken ct = default)
    {
        AccountSession? session;
        lock (_sync)
        {
            _restrictDmsToFriends = restrict;
            session = _session;
        }

        if (session is not null)
        {
            await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        }

        FriendsChanged?.Invoke();
    }

    public string CreateFriendLink(AccountSession session, NodeId selfNodeId)
    {
        ArgumentNullException.ThrowIfNull(session);
        var data = new FriendInvitationData(
            AuthorId: session.Profile.AuthorId,
            PublicKeySpkiBase64: session.Profile.PublicKeySpkiBase64,
            DisplayName: session.Profile.Username,
            BootstrapNodeId: selfNodeId);

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions);
        return $"{FriendLinkPrefix}{ToBase64Url(jsonBytes)}";
    }

    public static FriendInvitationData ParseFriendLink(string link)
    {
        if (string.IsNullOrWhiteSpace(link))
        {
            throw new ArgumentException("Friend link cannot be empty.", nameof(link));
        }

        string trimmed = link.Trim();
        if (!trimmed.StartsWith(FriendLinkPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("Friend link must start with 'whispernet://friend/'.");
        }

        string payload = trimmed[FriendLinkPrefix.Length..];
        byte[] jsonBytes = FromBase64Url(payload);
        FriendInvitationData data = JsonSerializer.Deserialize<FriendInvitationData>(jsonBytes, JsonOptions)
            ?? throw new InvalidDataException("Invalid friend link payload.");

        if (!FriendGraphEngine.TryValidateAuthorSpki(data.AuthorId, data.PublicKeySpkiBase64, out _, out string? err))
        {
            throw new InvalidDataException($"Invalid friend link identity: {err}");
        }

        return data;
    }

    public async Task<FriendEntry> SendFriendRequestAsync(
        AuthorId recipientAuthorId,
        string recipientPublicKeySpkiBase64,
        string recipientDisplayName,
        NodeId? recipientNodeId = null,
        CancellationToken ct = default)
    {
        AccountSession session;
        FriendGraphState state;
        IMeshTransport? transport;
        lock (_sync)
        {
            session = _session ?? throw new InvalidOperationException("No active unlocked account session.");
            state = _state ?? throw new InvalidOperationException("Friend graph not loaded.");
            transport = _transport;
        }

        if (recipientAuthorId == session.Profile.AuthorId)
        {
            throw new InvalidOperationException("You cannot add yourself as a friend.");
        }

        if (!FriendGraphEngine.TryValidateAuthorSpki(recipientAuthorId, recipientPublicKeySpkiBase64, out _, out string? err))
        {
            throw new InvalidOperationException($"Invalid recipient public key: {err}");
        }

        FriendRequestPacket signedPacket;
        FriendEntry entry;
        lock (_sync)
        {
            FriendStatus curStatus = state.GetStatus(recipientAuthorId);
            if (curStatus == FriendStatus.Accepted)
            {
                return state.Entries[recipientAuthorId];
            }

            // If we already have a PendingIncoming from them, accept it instead!
            if (curStatus == FriendStatus.PendingIncoming)
            {
                // Fall through to accept below
                goto AcceptExisting;
            }

            ulong clock = FriendGraphEngine.NextClock(state, recipientAuthorId);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var unsigned = new FriendRequestPacket(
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

            entry = new FriendEntry(
                PeerAuthorId: recipientAuthorId,
                PeerPublicKeySpkiBase64: recipientPublicKeySpkiBase64,
                DisplayName: string.IsNullOrWhiteSpace(recipientDisplayName) ? recipientAuthorId.Value : recipientDisplayName.Trim(),
                LastKnownNodeId: recipientNodeId,
                Status: FriendStatus.PendingOutgoing,
                LogicalClock: clock,
                UpdatedAtUtc: now);

            state.Entries[recipientAuthorId] = entry;
            goto Dispatch;
        }

    AcceptExisting:
        return await AcceptFriendRequestAsync(recipientAuthorId, ct).ConfigureAwait(false);

    Dispatch:
        var wirePacket = new GroupWirePacket(
            GroupWirePacketKind.FriendRequest,
            StreamId: GroupMeshService.FriendStreamId,
            FriendRequest: signedPacket);

        await SendOrQueuePacketAsync(session, recipientAuthorId, recipientNodeId, wirePacket, ct).ConfigureAwait(false);
        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        FriendRequestsChanged?.Invoke();
        LogEmitted?.Invoke($"[Friend] Sent friend request to {entry.DisplayName} ({recipientAuthorId}).");
        return entry;
    }

    public async Task<FriendEntry> AcceptFriendRequestAsync(AuthorId peerAuthorId, CancellationToken ct = default)
        => await RespondToRequestAsync(peerAuthorId, accepted: true, ct).ConfigureAwait(false);

    public async Task<FriendEntry> RejectFriendRequestAsync(AuthorId peerAuthorId, CancellationToken ct = default)
        => await RespondToRequestAsync(peerAuthorId, accepted: false, ct).ConfigureAwait(false);

    private async Task<FriendEntry> RespondToRequestAsync(AuthorId peerAuthorId, bool accepted, CancellationToken ct)
    {
        AccountSession session;
        FriendGraphState state;
        IMeshTransport? transport;
        FriendResponsePacket signedPacket;
        FriendEntry updated;
        NodeId? targetNode;

        lock (_sync)
        {
            session = _session ?? throw new InvalidOperationException("No active unlocked account session.");
            state = _state ?? throw new InvalidOperationException("Friend graph not loaded.");
            transport = _transport;

            if (!state.Entries.TryGetValue(peerAuthorId, out FriendEntry? existing) ||
                existing.Status != FriendStatus.PendingIncoming)
            {
                throw new InvalidOperationException($"No pending incoming friend request from {peerAuthorId}.");
            }

            ulong clock = FriendGraphEngine.NextClock(state, peerAuthorId);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var unsigned = new FriendResponsePacket(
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
                Status = accepted ? FriendStatus.Accepted : FriendStatus.Rejected,
                LogicalClock = clock,
                UpdatedAtUtc = now
            };
            state.Entries[peerAuthorId] = updated;
            targetNode = existing.LastKnownNodeId;
        }

        var wirePacket = new GroupWirePacket(
            GroupWirePacketKind.FriendResponse,
            StreamId: GroupMeshService.FriendStreamId,
            FriendResponse: signedPacket);

        await SendOrQueuePacketAsync(session, peerAuthorId, targetNode, wirePacket, ct).ConfigureAwait(false);
        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        SyncOrganicMeshAndContacts();
        FriendsChanged?.Invoke();
        FriendRequestsChanged?.Invoke();
        LogEmitted?.Invoke($"[Friend] {(accepted ? "Accepted" : "Rejected")} friend request from {updated.DisplayName}.");
        return updated;
    }

    public async Task RemoveFriendAsync(AuthorId peerAuthorId, CancellationToken ct = default)
    {
        AccountSession session;
        FriendGraphState state;
        FriendRemovePacket? signedPacket = null;
        NodeId? targetNode = null;
        string displayName = peerAuthorId.Value;

        lock (_sync)
        {
            session = _session ?? throw new InvalidOperationException("No active unlocked account session.");
            state = _state ?? throw new InvalidOperationException("Friend graph not loaded.");

            if (!state.Entries.TryGetValue(peerAuthorId, out FriendEntry? existing))
            {
                return;
            }

            displayName = existing.DisplayName;
            targetNode = existing.LastKnownNodeId;
            ulong clock = FriendGraphEngine.NextClock(state, peerAuthorId);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            var unsigned = new FriendRemovePacket(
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
                Status = FriendStatus.Removed,
                LogicalClock = clock,
                UpdatedAtUtc = now
            };
        }

        if (signedPacket is not null)
        {
            var wirePacket = new GroupWirePacket(
                GroupWirePacketKind.FriendRemove,
                StreamId: GroupMeshService.FriendStreamId,
                FriendRemove: signedPacket);

            await SendOrQueuePacketAsync(session, peerAuthorId, targetNode, wirePacket, ct).ConfigureAwait(false);
        }

        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        SyncOrganicMeshAndContacts();
        FriendsChanged?.Invoke();
        FriendRequestsChanged?.Invoke();
        LogEmitted?.Invoke($"[Friend] Removed {displayName} from friends.");
    }

    public async Task HandleIncomingFriendRequestAsync(FriendRequestPacket packet, CancellationToken ct = default)
    {
        AccountSession? session;
        FriendGraphState? state;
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

            if (!FriendGraphEngine.TryApplyIncomingRequest(state, packet, _accountService.VerifySignature, out autoAccepted, out isDuplicateRetry, out string? error))
            {
                if (isDuplicateRetry)
                {
                    goto SendAckOnly;
                }
                LogEmitted?.Invoke($"[Friend] Ignored incoming FriendRequest: {error}");
                return;
            }

            if (autoAccepted)
            {
                _pendingOutbound.RemoveAll(p =>
                    p.RecipientAuthorId == packet.SenderAuthorId &&
                    p.Packet.Kind == GroupWirePacketKind.FriendRequest);
            }
        }

        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        SyncOrganicMeshAndContacts();
        if (autoAccepted)
        {
            FriendsChanged?.Invoke();
        }
        FriendRequestsChanged?.Invoke();
        LogEmitted?.Invoke(autoAccepted
            ? $"[Friend] Mutual friend request with {packet.SenderDisplayName} auto-accepted."
            : $"[Friend] Received friend request from {packet.SenderDisplayName}.");

    SendAckOnly:
        await SendFriendPacketAckAsync(session, packet.PacketUuid, packet.SenderAuthorId, packet.SenderNodeId, ct).ConfigureAwait(false);
    }

    public async Task HandleIncomingFriendResponseAsync(FriendResponsePacket packet, CancellationToken ct = default)
    {
        AccountSession? session;
        FriendGraphState? state;
        bool isDuplicateRetry;

        lock (_sync)
        {
            session = _session;
            state = _state;
            if (session is null || state is null)
            {
                return;
            }

            if (!FriendGraphEngine.TryApplyIncomingResponse(state, packet, _accountService.VerifySignature, out isDuplicateRetry, out string? error))
            {
                if (isDuplicateRetry)
                {
                    goto SendAckOnly;
                }
                LogEmitted?.Invoke($"[Friend] Ignored incoming FriendResponse: {error}");
                return;
            }

            // Response received: no need to keep retrying the original FriendRequest
            _pendingOutbound.RemoveAll(p =>
                p.RecipientAuthorId == packet.SenderAuthorId &&
                p.Packet.Kind == GroupWirePacketKind.FriendRequest);
        }

        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        SyncOrganicMeshAndContacts();
        FriendsChanged?.Invoke();
        FriendRequestsChanged?.Invoke();
        LogEmitted?.Invoke($"[Friend] {packet.SenderDisplayName} {(packet.Accepted ? "accepted" : "rejected")} your friend request.");

    SendAckOnly:
        await SendFriendPacketAckAsync(session, packet.PacketUuid, packet.SenderAuthorId, packet.SenderNodeId, ct).ConfigureAwait(false);
    }

    public async Task HandleIncomingFriendPacketAckAsync(FriendPacketAck ack, CancellationToken ct = default)
    {
        AccountSession? session;
        bool removed = false;

        lock (_sync)
        {
            session = _session;
            FriendGraphState? state = _state;
            if (session is null || state is null)
            {
                return;
            }

            if (!FriendGraphEngine.TryVerifyAckSignature(state, ack, _accountService.VerifySignature, out string? error))
            {
                LogEmitted?.Invoke($"[Friend] Ignored incoming FriendPacketAck: {error}");
                return;
            }

            int count = _pendingOutbound.RemoveAll(p =>
                p.RecipientAuthorId == ack.SenderAuthorId &&
                (GetPacketUuid(p.Packet) ?? p.PacketUuid) == ack.AckedPacketUuid);
            removed = count > 0;

            if (ack.SenderNodeId is NodeId senderNode &&
                state.Entries.TryGetValue(ack.SenderAuthorId, out FriendEntry? entry) &&
                entry.LastKnownNodeId != senderNode)
            {
                state.Entries[ack.SenderAuthorId] = entry with { LastKnownNodeId = senderNode };
            }
        }

        if (removed)
        {
            await SaveToVaultAsync(session, ct).ConfigureAwait(false);
            LogEmitted?.Invoke($"[Friend] Received ACK for packet {ack.AckedPacketUuid:N} from {ack.SenderAuthorId}.");
        }
    }

    public async Task HandleIncomingFriendRemoveAsync(FriendRemovePacket packet, CancellationToken ct = default)
    {
        AccountSession? session;
        FriendGraphState? state;

        lock (_sync)
        {
            session = _session;
            state = _state;
            if (session is null || state is null)
            {
                return;
            }

            if (!FriendGraphEngine.TryApplyIncomingRemove(state, packet, _accountService.VerifySignature, out string? error))
            {
                LogEmitted?.Invoke($"[Friend] Ignored incoming FriendRemove: {error}");
                return;
            }
        }

        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        SyncOrganicMeshAndContacts();
        FriendsChanged?.Invoke();
        FriendRequestsChanged?.Invoke();
        LogEmitted?.Invoke($"[Friend] {packet.SenderAuthorId} removed friendship.");
    }

    public async Task FlushPendingOutboundAsync(
        NodeId? connectedNodeId = null,
        bool forceImmediate = false,
        CancellationToken ct = default)
    {
        AccountSession? session;
        IMeshTransport? transport;
        List<PendingOutboundFriendPacket> snapshot;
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
                snapshot = new List<PendingOutboundFriendPacket>();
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
            FriendRequestsChanged?.Invoke();
        }

        if (transport is null || snapshot.Count == 0)
        {
            return;
        }

        var attemptedUuids = new HashSet<Guid>();
        foreach (PendingOutboundFriendPacket item in snapshot)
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
                    PendingOutboundFriendPacket p = _pendingOutbound[i];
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

    private bool IsDueForAttempt(PendingOutboundFriendPacket packet, DateTimeOffset now, bool peerConnectedOrForced)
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
            IReadOnlyList<AuthorId> expiredPeers = FriendGraphEngine.PruneExpiredPendingOutgoing(_state, nowUtc, _pendingLifetime);
            if (expiredPeers.Count > 0)
            {
                changed = true;
                var expiredSet = expiredPeers.ToHashSet();
                _pendingOutbound.RemoveAll(p => expiredSet.Contains(p.RecipientAuthorId));
                foreach (AuthorId peer in expiredPeers)
                {
                    LogEmitted?.Invoke($"[Friend] Expired outgoing friend request to {peer} after {_pendingLifetime.TotalDays:0} days.");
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
        => packet.FriendRequest?.PacketUuid
           ?? packet.FriendResponse?.PacketUuid
           ?? packet.FriendRemove?.PacketUuid;

    private async Task SendFriendPacketAckAsync(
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

        var unsigned = new FriendPacketAck(
            AckedPacketUuid: ackedPacketUuid,
            SenderAuthorId: session.Profile.AuthorId,
            RecipientAuthorId: recipientAuthorId,
            SenderPublicKeySpkiBase64: session.Profile.PublicKeySpkiBase64,
            SenderNodeId: transport?.SelfId,
            AckedAtUtc: DateTimeOffset.UtcNow,
            SignatureBase64: string.Empty);

        byte[] sig = _accountService.SignData(session, unsigned.BuildSignableBytes());
        FriendPacketAck signedAck = unsigned with { SignatureBase64 = Convert.ToBase64String(sig) };
        var wirePacket = new GroupWirePacket(
            GroupWirePacketKind.FriendPacketAck,
            StreamId: GroupMeshService.FriendStreamId,
            FriendPacketAck: signedAck);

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
                _state.Entries.TryGetValue(authorId, out FriendEntry? entry) &&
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
        // also drop the signed packet into test-loopback-friend-inbox so switching accounts in one GUI receives it.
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
                LogEmitted?.Invoke($"[Friend] [TEST-ONLY] Same-daemon loopback: wrote signed packet for {recipientAuthorId} to test-loopback-friend-inbox.");
                loopbackDelivered = true;
            }
        }

        // Queue outbound FriendRequest/FriendResponse/FriendRemove until an explicit FriendPacketAck is received (or 7-day TTL expires),
        // unless this is purely a local same-daemon loopback delivery.
        if (!loopbackDelivered)
        {
            Guid? packetUuid = GetPacketUuid(packet);
            lock (_sync)
            {
                _pendingOutbound.RemoveAll(p =>
                    p.RecipientAuthorId == recipientAuthorId &&
                    p.Packet.Kind == packet.Kind);
                _pendingOutbound.Add(new PendingOutboundFriendPacket(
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
        FriendGraphState? state;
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

        IReadOnlyList<FriendEntry> friends = state.GetAcceptedFriends();
        if (dmService is not null)
        {
            foreach (FriendEntry f in friends)
            {
                dmService.RegisterContact(f.PeerAuthorId, f.PeerPublicKeySpkiBase64, f.LastKnownNodeId);
            }
        }

        if (meshService is not null && transport is not null)
        {
            meshService.RegisterOrganicFriendMesh(state.GetFriendEndpoints(transport.SelfId));
        }
    }

    public IReadOnlySet<AuthorId> GetMutualFriendsWith(AuthorId peerAuthorId)
    {
        lock (_sync)
        {
            if (_mutualSyncByPeer.TryGetValue(peerAuthorId, out MutualFriendPeerState? state) &&
                state.MutualFriendIds.Count > 0)
            {
                return state.MutualFriendIds.ToHashSet();
            }
            return new HashSet<AuthorId>();
        }
    }

    public async Task SyncMutualFriendsIfDueAsync(NodeId? connectedNodeId = null, CancellationToken ct = default)
    {
        AccountSession? session;
        IMeshTransport? transport;
        List<FriendEntry> dueFriends;
        List<FriendEntry> allAccepted;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        lock (_sync)
        {
            session = _session;
            transport = _transport;
            if (session is null || transport is null || _state is null)
            {
                return;
            }

            allAccepted = _state.GetAcceptedFriends().ToList();
            if (allAccepted.Count <= 1)
            {
                return;
            }

            dueFriends = allAccepted
                .Where(f =>
                    f.LastKnownNodeId is NodeId nid &&
                    (connectedNodeId is null || nid == connectedNodeId) &&
                    (!_mutualSyncByPeer.TryGetValue(f.PeerAuthorId, out MutualFriendPeerState? st) ||
                     now - st.LastSyncedUtc >= DefaultMutualSyncInterval))
                .ToList();
        }

        if (dueFriends.Count == 0)
        {
            return;
        }

        long dayIndex = now.ToUnixTimeSeconds() / 86400L;
        bool anySent = false;

        foreach (FriendEntry peer in dueFriends)
        {
            if (peer.LastKnownNodeId is not NodeId targetNode)
            {
                continue;
            }

            if (await SendMutualFriendSyncToPeerAsync(session, transport, peer, allAccepted, dayIndex, now, ct).ConfigureAwait(false))
            {
                anySent = true;
            }
        }

        if (anySent)
        {
            await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> SendMutualFriendSyncToPeerAsync(
        AccountSession session,
        IMeshTransport transport,
        FriendEntry peer,
        IReadOnlyList<FriendEntry> allAccepted,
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
            foreach (FriendEntry other in allAccepted)
            {
                if (other.PeerAuthorId == peer.PeerAuthorId || other.PeerAuthorId == session.Profile.AuthorId)
                {
                    continue;
                }
                hashes.Add(AccountCrypto.ComputeMutualFriendHashHex(pairSecret, dayIndex, other.PeerAuthorId));
            }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(pairSecret);
        }

        var unsigned = new MutualFriendSyncPacket(
            PacketUuid: Guid.NewGuid(),
            SenderAuthorId: session.Profile.AuthorId,
            RecipientAuthorId: peer.PeerAuthorId,
            SenderPublicKeySpkiBase64: session.Profile.PublicKeySpkiBase64,
            SenderNodeId: transport.SelfId,
            DayIndex: dayIndex,
            SaltedFriendHashesHex: hashes,
            SentAtUtc: nowUtc,
            SignatureBase64: string.Empty);

        byte[] sig = _accountService.SignData(session, unsigned.BuildSignableBytes());
        MutualFriendSyncPacket signed = unsigned with { SignatureBase64 = Convert.ToBase64String(sig) };
        var wire = new GroupWirePacket(
            GroupWirePacketKind.MutualFriendSync,
            StreamId: GroupMeshService.FriendStreamId,
            MutualFriendSync: signed);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(wire);

        lock (_sync)
        {
            IReadOnlyList<AuthorId> existingMutuals = _mutualSyncByPeer.TryGetValue(peer.PeerAuthorId, out MutualFriendPeerState? prev)
                ? prev.MutualFriendIds
                : Array.Empty<AuthorId>();
            _mutualSyncByPeer[peer.PeerAuthorId] = new MutualFriendPeerState(nowUtc, existingMutuals);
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

    public async Task HandleIncomingMutualFriendSyncAsync(MutualFriendSyncPacket packet, CancellationToken ct = default)
    {
        AccountSession? session;
        IMeshTransport? transport;
        FriendEntry? senderEntry;
        List<FriendEntry> allAccepted;
        bool shouldReplySync = false;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long currentDay = now.ToUnixTimeSeconds() / 86400L;

        if (Math.Abs(packet.DayIndex - currentDay) > 1)
        {
            LogEmitted?.Invoke($"[Friend] Ignored MutualFriendSync from {packet.SenderAuthorId}: dayIndex {packet.DayIndex} out of window.");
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

            if (!FriendGraphEngine.TryVerifyMutualFriendSyncSignature(_state, packet, _accountService.VerifySignature, out string? error))
            {
                LogEmitted?.Invoke($"[Friend] Ignored MutualFriendSync: {error}");
                return;
            }

            if (!_state.Entries.TryGetValue(packet.SenderAuthorId, out senderEntry) ||
                senderEntry.Status != FriendStatus.Accepted)
            {
                return;
            }

            if (packet.SenderNodeId is NodeId sn && senderEntry.LastKnownNodeId != sn)
            {
                senderEntry = senderEntry with { LastKnownNodeId = sn };
                _state.Entries[packet.SenderAuthorId] = senderEntry;
            }

            allAccepted = _state.GetAcceptedFriends().ToList();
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

        var remoteHashSet = new HashSet<string>(packet.SaltedFriendHashesHex, StringComparer.OrdinalIgnoreCase);
        var mutualIds = new List<AuthorId>();
        byte[] pairSecret = _accountService.DerivePairSecret(session, peerSpki);
        try
        {
            foreach (FriendEntry localFriend in allAccepted)
            {
                if (localFriend.PeerAuthorId == packet.SenderAuthorId || localFriend.PeerAuthorId == session.Profile.AuthorId)
                {
                    continue;
                }
                string expectedHash = AccountCrypto.ComputeMutualFriendHashHex(pairSecret, packet.DayIndex, localFriend.PeerAuthorId);
                if (remoteHashSet.Contains(expectedHash))
                {
                    mutualIds.Add(localFriend.PeerAuthorId);
                }
            }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(pairSecret);
        }

        lock (_sync)
        {
            DateTimeOffset prevSync = _mutualSyncByPeer.TryGetValue(packet.SenderAuthorId, out MutualFriendPeerState? prev)
                ? prev.LastSyncedUtc
                : DateTimeOffset.MinValue;
            shouldReplySync = transport is not null && now - prevSync >= DefaultMutualSyncInterval;
            _mutualSyncByPeer[packet.SenderAuthorId] = new MutualFriendPeerState(
                prevSync == DateTimeOffset.MinValue ? DateTimeOffset.MinValue : prevSync,
                mutualIds);
        }

        if (shouldReplySync && transport is not null && senderEntry is not null)
        {
            await SendMutualFriendSyncToPeerAsync(session, transport, senderEntry, allAccepted, currentDay, now, ct).ConfigureAwait(false);
        }

        await SaveToVaultAsync(session, ct).ConfigureAwait(false);
        LogEmitted?.Invoke($"[Friend] Synced {mutualIds.Count} mutual friend(s) with {senderEntry?.DisplayName ?? packet.SenderAuthorId.Value}.");
    }

    private async Task SaveToVaultAsync(AccountSession session, CancellationToken ct)
    {
        PersistedFriendVault snapshot;
        lock (_sync)
        {
            FriendGraphState state = _state ?? new FriendGraphState(session.Profile.AuthorId);
            snapshot = new PersistedFriendVault(
                MaxLogicalClock: state.MaxLogicalClock,
                RestrictDmsToFriends: _restrictDmsToFriends,
                Entries: state.Entries.Values.ToList(),
                PendingOutbound: _pendingOutbound.ToList(),
                MutualFriendSyncState: _mutualSyncByPeer.ToDictionary(
                    static kv => kv.Key.Value,
                    static kv => kv.Value,
                    StringComparer.Ordinal));
        }

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
        await _accountService.WriteVaultFileAsync(session, FriendVaultRelativePath, bytes, ct).ConfigureAwait(false);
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
