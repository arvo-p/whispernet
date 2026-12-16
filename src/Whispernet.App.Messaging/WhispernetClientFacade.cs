using System.Text;
using Whispernet.Core;
using Whispernet.Daemon.Client;
using Whispernet.Transport.Iroh;

namespace Whispernet.App.Messaging;

public sealed record MeshRuntimeHandle(
    IMeshTransport Transport,
    GroupMeshService MeshService,
    DirectMessagingService? DmService,
    bool IsDaemonConnected);

public sealed record ChannelMessageItem(
    string EventIdHex,
    ChannelId ChannelId,
    AuthorId AuthorId,
    string AuthorName,
    string Content,
    ulong LogicalClock,
    DateTimeOffset TimestampUtc,
    ChatEvent RawEvent);

/// <summary>
/// Developer-trustedPeerly high-level facade bridging UI/collaborator code with Whispernet's
/// low-level cryptography, Causal DAG, CRDT governance, trustedPeer mesh, and Iroh QUIC/DTN services.
/// </summary>
public sealed class WhispernetClientFacade
{
    private readonly IAccountService _accountService;
    private readonly GroupGovernanceService _govService;
    private readonly ChatEventService _chatEventService;
    private readonly TrustedpeerService _trustedPeerService;

    private AccountSession? _session;
    private IMeshTransport? _transport;
    private GroupMeshService? _meshService;
    private DirectMessagingService? _dmService;
    private volatile bool _isHashcashBlocked;
    private volatile bool _isModerationBlocked;
    private int? _activeHashcashDifficultyBits;

    public event Action<WhispernetNotification>? NotificationRaised;
    public event Action<string>? StatusChanged;
    public event Action<bool, int?>? ComposerBlockChanged;
    public event Action<DirectMessageRecord>? DirectMessageReceived;

    /// <summary>
    /// Raised when a group transitions between <see cref="GroupActivityState.Hot"/> and <see cref="GroupActivityState.Cold"/>
    /// to prevent connection saturation across many groups.
    /// </summary>
    public event Action<GroupId, GroupActivityState>? GroupStateChanged;

    public bool IsComposerBlocked => _isHashcashBlocked || _isModerationBlocked;
    public int? ActiveHashcashDifficultyBits => _activeHashcashDifficultyBits;

    public WhispernetClientFacade(
        IAccountService accountService,
        GroupGovernanceService govService,
        ChatEventService chatEventService,
        TrustedpeerService trustedPeerService)
    {
        _accountService = accountService ?? throw new ArgumentNullException(nameof(accountService));
        _govService = govService ?? throw new ArgumentNullException(nameof(govService));
        _chatEventService = chatEventService ?? throw new ArgumentNullException(nameof(chatEventService));
        _trustedPeerService = trustedPeerService ?? throw new ArgumentNullException(nameof(trustedPeerService));
        _trustedPeerService.TrustedPeersChanged += EnsureTrustedPeerAvatars;
    }

    public AccountSession? CurrentSession => _session;
    public IMeshTransport? CurrentTransport => _transport;
    public GroupMeshService? MeshService => _meshService;
    public DirectMessagingService? DmService => _dmService;
    public bool IsMeshOnline => _transport is not null;
    public bool IsDaemonConnected => _transport is DaemonMeshTransport;
    public ITrustedPeerDirectory TrustedPeers => _trustedPeerService;
    public AvatarCacheService Avatars { get; } = new();

    private SqlitePeerCacheRepository? _peerCacheRepo;
    private SqliteDirectMessageRepository? _dmRepo;
    private SqliteChatHistoryRepository? _chatHistoryRepo;
    private string? _dataRootDirectory;

    public void EnableAutoAvatars(IAvatarGenerator generator, string cacheDirectory, int sizePx = 64)
    {
        Avatars.Enable(generator, cacheDirectory, sizePx);
        if (_session is not null)
        {
            Avatars.EnsureAvatarInBackground(AvatarKind.Peer, _session.Profile.AuthorId.Value);
        }
        EnsureTrustedPeerAvatars();
    }

    public async Task<MeshRuntimeHandle> StartMeshRuntimeAsync(
        string rootDirectory,
        Func<IReadOnlyList<GroupGovernanceState>> governedGroupsProvider,
        Func<GroupId, IReadOnlyDictionary<string, string>>? memberDisplayNamesProvider = null,
        string alpn = "/whispernet/direct/1",
        bool forceStandalone = false,
        Action<NodeId, NodeRole, DateTimeOffset>? onDaemonPeerSeen = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(governedGroupsProvider);

        StopMeshRuntime();
        _dataRootDirectory = rootDirectory;

        if (_peerCacheRepo is null)
        {
            string cacheDbPath = WhispernetPaths.GetPeerCacheDbPath(rootDirectory);
            _peerCacheRepo = new SqlitePeerCacheRepository(cacheDbPath);
            await _peerCacheRepo.InitializeAsync(ct).ConfigureAwait(false);
        }

        if (_chatHistoryRepo is null)
        {
            string chatDbPath = WhispernetPaths.GetChatHistoryDbPath(rootDirectory);
            _chatHistoryRepo = new SqliteChatHistoryRepository(chatDbPath);
            await _chatHistoryRepo.InitializeAsync(ct).ConfigureAwait(false);
        }

        IMeshTransport? transport = null;
        if (!forceStandalone)
        {
            var daemonClient = new DaemonMeshTransport();
            try
            {
                await daemonClient.ConnectAsync(ct).ConfigureAwait(false);
                daemonClient.PeerSeen += seen =>
                {
                    onDaemonPeerSeen?.Invoke(seen.NodeId, seen.Role, seen.SeenAtUtc);
                    _dmService?.RecordPeerActivity(null, seen.NodeId, seen.SeenAtUtc);
                };
                transport = daemonClient;
                StatusChanged?.Invoke($"Connected to whispernetd (SelfId={daemonClient.SelfId.Value}).");
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"whispernetd not reachable ({ex.GetType().Name}); using in-process Iroh.");
                daemonClient.Dispose();
            }
        }

        if (transport is null)
        {
            string keyPath = _session is not null
                ? Path.Combine(_session.AccountDirectory, "iroh_node.key")
                : Path.Combine(rootDirectory, "iroh_node.key");
            string secretKeyB32 = IrohEndpointAdapter.GenerateOrLoadSecretKeyBase32(keyPath);
            transport = IrohEndpointAdapter.CreateAndBind(
                alpn: alpn,
                secretKeyBase32: secretKeyB32,
                enableRelay: true,
                onlineTimeoutMs: 3000);
        }

        var meshService = new GroupMeshService(transport, _peerCacheRepo);
        if (memberDisplayNamesProvider is not null)
        {
            meshService.MemberDisplayNamesProvider = memberDisplayNamesProvider;
        }

        DirectMessagingService? dmService = null;
        if (_session is not null)
        {
            string dmDbPath = WhispernetPaths.GetDirectMessagesDbPath(rootDirectory, _session.Profile.AuthorId);
            _dmRepo = new SqliteDirectMessageRepository(dmDbPath);
            await _dmRepo.InitializeAsync(ct).ConfigureAwait(false);
            dmService = new DirectMessagingService(
                _accountService,
                _session,
                transport,
                meshService,
                _dmRepo,
                governedGroupsProvider);
            await dmService.HydrateFromStorageAsync(ct).ConfigureAwait(false);
            await dmService.ConsumeTestLoopbackInboxAsync().ConfigureAwait(false);

            if (transport is DaemonMeshTransport daemonClient)
            {
                IReadOnlyList<string> tags = dmService.ComputeExpectedBlindTags(DateTimeOffset.UtcNow);
                if (tags.Count > 0)
                {
                    _ = daemonClient.RegisterWatchTagsAsync(_session.Profile.AuthorId, tags, ct);
                }
            }
        }

        AttachRuntime(_session, transport, meshService, dmService);
        return new MeshRuntimeHandle(transport, meshService, dmService, transport is DaemonMeshTransport);
    }

    public void StopMeshRuntime()
    {
        if (_meshService is not null)
        {
            _meshService.GroupStateChanged -= OnMeshGroupStateChanged;
            _meshService.RosterSyncReceived -= OnMeshRosterSyncReceived;
        }
        if (_dmService is not null)
        {
            _dmService.DirectMessageReceived -= OnDirectMessageReceived;
        }

        _dmService?.Dispose();
        _dmService = null;
        _dmRepo = null;
        _chatHistoryRepo = null;
        _meshService = null;
        _transport?.Dispose();
        _transport = null;
    }

    private void EnsureTrustedPeerAvatars()
    {
        if (!Avatars.IsEnabled)
        {
            return;
        }
        foreach (TrustedPeerEntry tp in _trustedPeerService.GetAcceptedTrustedPeers())
        {
            Avatars.EnsureAvatarInBackground(AvatarKind.Peer, tp.PeerAuthorId.Value);
        }
    }

    public void AttachRuntime(
        AccountSession? session = null,
        IMeshTransport? transport = null,
        GroupMeshService? meshService = null,
        DirectMessagingService? dmService = null)
    {
        if (_meshService is not null)
        {
            _meshService.GroupStateChanged -= OnMeshGroupStateChanged;
            _meshService.RosterSyncReceived -= OnMeshRosterSyncReceived;
        }
        if (_dmService is not null)
        {
            _dmService.DirectMessageReceived -= OnDirectMessageReceived;
        }

        _session = session;
        _transport = transport;
        _meshService = meshService;
        _dmService = dmService;

        if (_meshService is not null)
        {
            _meshService.GroupStateChanged += OnMeshGroupStateChanged;
            _meshService.RosterSyncReceived += OnMeshRosterSyncReceived;
        }
        if (_dmService is not null)
        {
            _dmService.DirectMessageReceived += OnDirectMessageReceived;
        }

        if (_session is not null)
        {
            Avatars.EnsureAvatarInBackground(AvatarKind.Peer, _session.Profile.AuthorId.Value);
        }
        EnsureTrustedPeerAvatars();
    }

    private void OnMeshGroupStateChanged(GroupId groupId, GroupActivityState state)
        => GroupStateChanged?.Invoke(groupId, state);

    private void OnDirectMessageReceived(DirectMessageRecord record)
        => DirectMessageReceived?.Invoke(record);

    private void OnMeshRosterSyncReceived(GroupRosterSyncPayload payload)
    {
        if (!Avatars.IsEnabled)
        {
            return;
        }
        foreach (AuthorId modId in payload.Manifest.ModeratorPublicKeysSpkiBase64.Keys)
        {
            Avatars.EnsureAvatarInBackground(AvatarKind.Peer, modId.Value);
        }
        foreach (ModerationAction action in payload.MemberActions)
        {
            Avatars.EnsureAvatarInBackground(AvatarKind.Peer, action.TargetAuthorId.Value);
            Avatars.EnsureAvatarInBackground(AvatarKind.Peer, action.SignerAuthorId.Value);
        }
    }

    // =========================================================================
    // 1. ACCOUNT FUNCTIONS
    // =========================================================================

    public Task<IReadOnlyList<AccountProfile>> ListAccountsAsync(CancellationToken ct = default)
        => _accountService.ListAccountsAsync(ct);

    public Task<AccountProfile> CreateAccountAsync(string username, string? password = null, CancellationToken ct = default)
        => _accountService.CreateAccountAsync(username, password, ct);

    public async Task<AccountSession> UnlockAccountAsync(AuthorId authorId, string? password = null, CancellationToken ct = default)
    {
        AccountSession session = await _accountService.UnlockAccountAsync(authorId, password, ct).ConfigureAwait(false);
        _session = session;
        await _trustedPeerService.LoadFromVaultAsync(session, ct).ConfigureAwait(false);
        StatusChanged?.Invoke($"Unlocked account '{session.Profile.Username}'.");
        return session;
    }

    public void LockAccount()
    {
        if (_meshService is not null)
        {
            _meshService.GroupStateChanged -= OnMeshGroupStateChanged;
            _meshService.RosterSyncReceived -= OnMeshRosterSyncReceived;
        }
        if (_dmService is not null)
        {
            _dmService.DirectMessageReceived -= OnDirectMessageReceived;
        }
        bool wasBlocked = IsComposerBlocked;
        _isHashcashBlocked = false;
        _isModerationBlocked = false;
        _activeHashcashDifficultyBits = null;
        _session = null;
        _transport = null;
        _meshService = null;
        _dmService = null;
        if (wasBlocked)
        {
            ComposerBlockChanged?.Invoke(false, null);
        }
        StatusChanged?.Invoke("Account locked.");
    }

    public void SetComposerModerationBlocked(bool isBlocked)
    {
        bool prevEffective = IsComposerBlocked;
        _isModerationBlocked = isBlocked;
        bool nextEffective = IsComposerBlocked;
        if (prevEffective != nextEffective)
        {
            ComposerBlockChanged?.Invoke(nextEffective, _isHashcashBlocked ? _activeHashcashDifficultyBits : null);
        }
    }

    // =========================================================================
    // 1b. GROUP HOT/COLD SATURATION CONTROL
    // =========================================================================

    /// <summary>
    /// Reads the current <see cref="GroupActivityState"/> (<c>Hot</c> or <c>Cold</c>) of a group.
    /// Used to prevent connection saturation when a peer belongs to many groups.
    /// </summary>
    public GroupActivityState GetGroupState(GroupId groupId)
        => _meshService?.GetGroupState(groupId) ?? GroupActivityState.Cold;

    /// <summary>
    /// Returns a snapshot of <see cref="GroupActivityState"/> for all registered groups.
    /// Used to prevent connection saturation when a peer belongs to many groups.
    /// </summary>
    public IReadOnlyDictionary<GroupId, GroupActivityState> GetAllGroupStates()
        => _meshService?.GetAllGroupStates() ?? new Dictionary<GroupId, GroupActivityState>();

    /// <summary>
    /// Promotes a group to <see cref="GroupActivityState.Hot"/> (restoring its full adaptive ActiveView
    /// and optionally requesting a bounded DAG catch-up sync across all channels of the group) while
    /// cooling excess groups above the Hot threshold to prevent connection saturation.
    /// </summary>
    public async Task<GroupActivityState> SetGroupHotAsync(
        GroupId groupId,
        IEnumerable<ChatRoomDagState>? channelDags = null,
        CancellationToken ct = default)
    {
        GroupMeshService mesh = RequireMesh();
        mesh.SetGroupHot(groupId);

        if (channelDags is not null &&
            mesh.TryGetConversationState(groupId.Value, out NodeState? nodeState) &&
            nodeState is not null)
        {
            List<ChatRoomDagState> dags = channelDags.ToList();
            foreach (NodeId peer in nodeState.HyParView.ActiveView.Take(3))
            {
                foreach (ChatRoomDagState dag in dags)
                {
                    try
                    {
                        await mesh.SendDagSyncRequestAsync(
                            peer,
                            groupId,
                            dag,
                            ct,
                            new ChannelId(dag.RoomIdHex)).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort catch-up request
                    }
                }
            }
        }

        return mesh.GetGroupState(groupId);
    }

    /// <summary>
    /// Demotes a group to <see cref="GroupActivityState.Cold"/> (retaining 2 active connections)
    /// to prevent connection saturation.
    /// </summary>
    public void SetGroupCold(GroupId groupId)
        => _meshService?.SetGroupCold(groupId);

    // =========================================================================
    // 2. GROUP & CHANNEL FUNCTIONS
    // =========================================================================

    public async Task<IReadOnlyList<GroupGovernanceState>> LoadSavedGroupsAsync(CancellationToken ct = default)
    {
        IReadOnlyList<GroupGovernanceState> groups = await _govService.LoadAllGroupsFromVaultAsync(RequireSession(), ct).ConfigureAwait(false);
        if (Avatars.IsEnabled)
        {
            foreach (GroupGovernanceState g in groups)
            {
                foreach (AuthorId memberId in g.MemberStates.Keys)
                {
                    Avatars.EnsureAvatarInBackground(AvatarKind.Peer, memberId.Value);
                }
            }
        }
        return groups;
    }

    public void LeaveGroupFromVault(GroupId groupId)
    {
        if (_session is not null)
        {
            _govService.RemoveGroupFromVault(_session, groupId);
        }
    }

    public IReadOnlyList<JoinApprovalRequest> GetPendingGroupJoinRequests(GroupId groupId)
        => _govService.GetPendingJoinRequests(groupId);

    public async Task<GroupGovernanceState> CreateGroupAsync(
        string title,
        string? joinPassword = null,
        IReadOnlyList<string>? initialChannels = null,
        CancellationToken ct = default)
    {
        AccountSession session = RequireSession();
        IMeshTransport transport = RequireTransport();
        GroupGovernanceState gov = await _govService.CreateGroupAsync(
            session,
            title,
            joinPassword: joinPassword,
            creatorNodeId: transport.SelfId,
            cancellationToken: ct).ConfigureAwait(false);
        if (initialChannels is not null)
        {
            foreach (string ch in initialChannels)
            {
                if (!string.IsNullOrWhiteSpace(ch) &&
                    !ch.Trim().TrimStart('#').Equals(ChannelId.DefaultGeneralName, StringComparison.OrdinalIgnoreCase))
                {
                    await _govService.CreateChannelAsync(session, gov, ch, ct).ConfigureAwait(false);
                }
            }
        }
        _meshService?.RegisterGroup(gov);
        SubscribeGroupIfDaemon(gov);
        _dmService?.RegisterContactsFromGroup(gov);
        StatusChanged?.Invoke($"Created group '{gov.CurrentManifest.Title}'.");
        return gov;
    }

    public string CreateInviteLink(GroupGovernanceState group, bool preApprove = false, AuthorId? targetAuthorId = null, TimeSpan? preApprovalTtl = null){
        ArgumentNullException.ThrowIfNull(group);
        AccountSession session = RequireSession();
        IMeshTransport transport = RequireTransport();
        return _govService.CreateInvitationLink(session, group, transport.SelfId, preApprove, targetAuthorId, preApprovalTtl);
    }

    public async Task JoinGroupByLinkAsync(string inviteLink, string? joinPassword = null, CancellationToken ct = default)
    {
        AccountSession session = RequireSession();
        IMeshTransport transport = RequireTransport();
        GroupMeshService mesh = RequireMesh();
        GroupInvitationData parsed = GroupGovernanceService.ParseInvitationLink(inviteLink);
        JoinApprovalRequest req = _govService.CreateJoinApprovalRequest(
            session,
            parsed.GroupId,
            transport.SelfId,
            joinPassword,
            parsed.PreApprovalTicket);
        await mesh.SendJoinRequestAsync(parsed.BootstrapNodeId, req, ct).ConfigureAwait(false);
        StatusChanged?.Invoke($"Sent join request for '{parsed.Title}'.");
    }

    public async Task<GroupManifest> UpdateGroupConfigAsync(
        GroupGovernanceState group,
        string? newTitle = null,
        string? newJoinPassword = null,
        IReadOnlyList<GroupChannel>? newChannels = null,
        string? newIconWebpBase64 = null,
        bool clearIcon = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        AccountSession session = RequireSession();
        GroupManifest updated = await _govService.UpdateGroupManifestAsync(
            session,
            group,
            newTitle: newTitle,
            newJoinPassword: newJoinPassword,
            newChannels: newChannels,
            newIconWebpBase64: newIconWebpBase64,
            clearIcon: clearIcon,
            cancellationToken: ct).ConfigureAwait(false);
        if (_meshService is not null){
            _meshService.RegisterGroup(group);
            SubscribeGroupIfDaemon(group);
            await _meshService.BroadcastSyncPayloadAsync(group.GroupId, ct).ConfigureAwait(false);
        }
        StatusChanged?.Invoke($"Updated config for '{updated.Title}' (v{updated.Version}).");
        return updated;
    }

    public async Task<GroupManifest> TerminateGroupAsync(GroupGovernanceState group, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        AccountSession session = RequireSession();
        GroupManifest terminated = await _govService.TerminateGroupAsync(session, group, ct).ConfigureAwait(false);
        if (_meshService is not null)
        {
            await _meshService.BroadcastSyncPayloadAsync(group.GroupId, ct).ConfigureAwait(false);
        }
        StatusChanged?.Invoke($"Terminated group '{terminated.Title}'.");
        return terminated;
    }

    public async Task<ChatEvent> SendChannelMessageAsync(
        GroupGovernanceState group,
        ChannelId channelId,
        ChatRoomDagState channelDag,
        string messageText,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(channelDag);
        AccountSession session = RequireSession();
        GroupMeshService mesh = RequireMesh();

        ChatEvent evt = _chatEventService.CreateSignedEvent(
            session,
            channelId.ToBytes(),
            channelDag.HeadIds.Select(Convert.FromHexString).ToList(),
            channelDag.MaxLogicalClock + 1,
            (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            messageText,
            channelId: channelId.ToBytes());

        if (!_chatEventService.TryIngestEvent(channelDag, evt, out string? dagError))
        {
            throw new InvalidOperationException($"Failed to append ChatEvent to DAG: {dagError}");
        }

        mesh.SetGroupHot(group.GroupId);
        if (_chatHistoryRepo is not null)
        {
            await _chatHistoryRepo.UpsertEventAsync(evt, session.Profile.Username, ct).ConfigureAwait(false);
        }
        await mesh.BroadcastChatEventAsync(group.GroupId, evt, ct).ConfigureAwait(false);
        return evt;
    }

    /// <summary>
    /// Charge l'historique persisté des messages d'un salon depuis SQLite (<c>chat_history.db</c>),
    /// trié dans l'ordre causal (<c>LogicalClock</c>, puis <c>TimestampMs</c>, puis <c>EventId</c>).
    /// </summary>
    public async Task<IReadOnlyList<ChannelMessageItem>> LoadChannelMessagesAsync(
        ChannelId channelId,
        string? rootDirectory = null,
        CancellationToken ct = default)
    {
        SqliteChatHistoryRepository repo = _chatHistoryRepo
            ?? new SqliteChatHistoryRepository(WhispernetPaths.GetChatHistoryDbPath(rootDirectory ?? _dataRootDirectory));

        if (_chatHistoryRepo is null)
        {
            await repo.InitializeAsync(ct).ConfigureAwait(false);
            _chatHistoryRepo = repo;
        }

        IReadOnlyList<(ChatEvent Event, string AuthorName)> all = await repo.LoadAllEventsAsync(ct).ConfigureAwait(false);
        string targetHex = channelId.Value;

        return all
            .Where(entry =>
                entry.Event.EffectiveChannelIdHex.Equals(targetHex, StringComparison.OrdinalIgnoreCase) ||
                entry.Event.RoomIdHex.Equals(targetHex, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static entry => entry.Event.LogicalClock)
            .ThenBy(static entry => entry.Event.TimestampMs)
            .ThenBy(static entry => entry.Event.EventIdHex, StringComparer.Ordinal)
            .Select(entry => ToChannelMessageItem(entry.Event, entry.AuthorName))
            .ToList();
    }

    /// <summary>
    /// Lit et ordonne les messages d'un salon directement depuis un <see cref="ChatRoomDagState"/> en mémoire.
    /// </summary>
    public IReadOnlyList<ChannelMessageItem> GetChannelMessages(
        ChatRoomDagState channelDag,
        IReadOnlyDictionary<string, string>? authorDisplayNames = null)
    {
        ArgumentNullException.ThrowIfNull(channelDag);
        return channelDag.EventsById.Values
            .OrderBy(static evt => evt.LogicalClock)
            .ThenBy(static evt => evt.TimestampMs)
            .ThenBy(static evt => evt.EventIdHex, StringComparer.Ordinal)
            .Select(evt =>
            {
                AuthorId authorId = evt.GetAuthorId();
                string name = authorDisplayNames is not null &&
                              authorDisplayNames.TryGetValue(authorId.Value, out string? resolved) &&
                              !string.IsNullOrWhiteSpace(resolved)
                    ? resolved
                    : authorId.Value[..Math.Min(8, authorId.Value.Length)];
                return ToChannelMessageItem(evt, name);
            })
            .ToList();
    }

    private static ChannelMessageItem ToChannelMessageItem(ChatEvent evt, string authorName)
    {
        AuthorId authorId = evt.GetAuthorId();
        string resolvedName = string.IsNullOrWhiteSpace(authorName)
            ? authorId.Value[..Math.Min(8, authorId.Value.Length)]
            : authorName;
        string content = Encoding.UTF8.GetString(evt.Payload);
        DateTimeOffset ts = DateTimeOffset.FromUnixTimeMilliseconds((long)evt.TimestampMs);
        return new ChannelMessageItem(
            EventIdHex: evt.EventIdHex,
            ChannelId: new ChannelId(evt.EffectiveChannelIdHex),
            AuthorId: authorId,
            AuthorName: resolvedName,
            Content: content,
            LogicalClock: evt.LogicalClock,
            TimestampUtc: ts,
            RawEvent: evt);
    }

    public async Task<ModerationAction> ApproveGroupJoinAsync(GroupGovernanceState group, AuthorId requesterId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        AccountSession session = RequireSession();
        ModerationAction action = _govService.AcceptPendingMember(session, group, requesterId);
        await _govService.SaveGroupToVaultAsync(session, group, cancellationToken: ct).ConfigureAwait(false);
        if (_meshService is not null)
        {
            _meshService.RegisterGroup(group);
            await _meshService.BroadcastSyncPayloadAsync(group.GroupId, ct).ConfigureAwait(false);
        }
        StatusChanged?.Invoke($"Admitted member {requesterId} to '{group.CurrentManifest.Title}'.");
        return action;
    }

    public bool IgnoreGroupJoin(GroupId groupId, AuthorId requesterId)
        => _govService.IgnorePendingMember(groupId, requesterId);

    public IReadOnlyDictionary<AuthorId, string> GetModerators(GroupGovernanceState group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return group.ActiveModerators;
    }

    public bool IsModerator(GroupGovernanceState group, AuthorId authorId)
    {
        ArgumentNullException.ThrowIfNull(group);
        return group.ActiveModerators.ContainsKey(authorId) ||
               group.CurrentManifest.ModeratorPublicKeysSpkiBase64.ContainsKey(authorId);
    }

    public bool IsCurrentUserModerator(GroupGovernanceState group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return _session is not null && IsModerator(group, _session.Profile.AuthorId);
    }

    public async Task<ModerationAction> AddModeratorAsync(
        GroupGovernanceState group,
        AuthorId targetAuthorId,
        string targetPublicKeySpkiBase64,
        string reason = "Promoted to moderator",
        NodeId? targetLastKnownNodeId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        AccountSession session = RequireSession();
        ModerationAction action = await _govService.SetModeratorRoleAsync(
            session,
            group,
            targetAuthorId,
            targetPublicKeySpkiBase64,
            isModerator: true,
            reason: reason,
            targetLastKnownNodeId: targetLastKnownNodeId,
            cancellationToken: ct).ConfigureAwait(false);

        await _govService.SaveGroupToVaultAsync(session, group, cancellationToken: ct).ConfigureAwait(false);
        if (_meshService is not null)
        {
            _meshService.RegisterGroup(group);
            await _meshService.BroadcastSyncPayloadAsync(group.GroupId, ct).ConfigureAwait(false);
        }
        StatusChanged?.Invoke($"Added moderator {targetAuthorId} to '{group.CurrentManifest.Title}'.");
        return action;
    }

    public async Task<ModerationAction> RemoveModeratorAsync(
        GroupGovernanceState group,
        AuthorId targetAuthorId,
        string reason = "Demoted from moderator",
        NodeId? targetLastKnownNodeId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        AccountSession session = RequireSession();
        string spki = group.ActiveModerators.TryGetValue(targetAuthorId, out string? existingSpki)
            ? existingSpki
            : (group.MemberStates.TryGetValue(targetAuthorId, out ModerationAction? act)
                ? act.TargetPublicKeySpkiBase64
                : string.Empty);

        ModerationAction action = await _govService.SetModeratorRoleAsync(
            session,
            group,
            targetAuthorId,
            spki,
            isModerator: false,
            reason: reason,
            targetLastKnownNodeId: targetLastKnownNodeId,
            cancellationToken: ct).ConfigureAwait(false);

        await _govService.SaveGroupToVaultAsync(session, group, cancellationToken: ct).ConfigureAwait(false);
        if (_meshService is not null)
        {
            _meshService.RegisterGroup(group);
            SubscribeGroupIfDaemon(group);
            await _meshService.BroadcastSyncPayloadAsync(group.GroupId, ct).ConfigureAwait(false);
        }
        StatusChanged?.Invoke($"Removed moderator {targetAuthorId} from '{group.CurrentManifest.Title}'.");
        return action;
    }

    private void SubscribeGroupIfDaemon(GroupGovernanceState group)
    {
        if (_transport is DaemonMeshTransport daemonClient)
        {
            _ = daemonClient.SubscribeGroupAsync(
                group.GroupId,
                group.GetRoomMemberEndpoints(daemonClient.SelfId));
        }
    }

    // =========================================================================
    // 3. TRUSTED_PEER & DIRECT MESSAGE FUNCTIONS
    // =========================================================================

    public string CreateTrustedPeerLink()
    {
        AccountSession session = RequireSession();
        IMeshTransport transport = RequireTransport();
        return _trustedPeerService.CreateTrustedPeerLink(session, transport.SelfId);
    }

    public async Task<TrustedPeerEntry> SendTrustedPeerRequestByLinkAsync(string trustedPeerLink, CancellationToken ct = default)
    {
        TrustedPeerInvitationData data = TrustedpeerService.ParseTrustedPeerLink(trustedPeerLink);
        return await _trustedPeerService.SendTrustedPeerRequestAsync(
            data.AuthorId,
            data.PublicKeySpkiBase64,
            data.DisplayName,
            data.BootstrapNodeId,
            ct).ConfigureAwait(false);
    }

    public Task<TrustedPeerEntry> SendTrustedPeerRequestAsync(
        AuthorId recipientAuthorId,
        string recipientPublicKeySpkiBase64,
        string recipientDisplayName,
        NodeId? recipientNodeId = null,
        CancellationToken ct = default)
        => _trustedPeerService.SendTrustedPeerRequestAsync(recipientAuthorId, recipientPublicKeySpkiBase64, recipientDisplayName, recipientNodeId, ct);

    public Task<TrustedPeerEntry> AcceptTrustedPeerRequestAsync(AuthorId peerAuthorId, CancellationToken ct = default)
        => _trustedPeerService.AcceptTrustedPeerRequestAsync(peerAuthorId, ct);

    public Task<TrustedPeerEntry> RejectTrustedPeerRequestAsync(AuthorId peerAuthorId, CancellationToken ct = default)
        => _trustedPeerService.RejectTrustedPeerRequestAsync(peerAuthorId, ct);

    public Task RemoveTrustedPeerAsync(AuthorId peerAuthorId, CancellationToken ct = default)
        => _trustedPeerService.RemoveTrustedPeerAsync(peerAuthorId, ct);

    public Task SetRestrictDmsToTrustedPeersAsync(bool restrictToTrustedPeers, CancellationToken ct = default)
        => _trustedPeerService.SetRestrictDmsToTrustedPeersAsync(restrictToTrustedPeers, ct);

    public async Task<DirectMessageRecord> SendDirectMessageAsync(
        AuthorId recipientAuthorId,
        string content,
        string? recipientSpkiBase64 = null,
        NodeId? recipientNodeId = null,
        CancellationToken ct = default)
    {
        DirectMessagingService dm = RequireDm();
        return await dm.SendDirectMessageAsync(recipientAuthorId, content, recipientSpkiBase64, recipientNodeId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Charge l'historique persisté des messages directs 1-à-1 depuis SQLite (<c>direct_messages.db</c>),
    /// optionnellement filtré sur un pair précis (<paramref name="peerAuthorId"/>).
    /// </summary>
    public async Task<IReadOnlyList<DirectMessageRecord>> LoadDirectMessagesAsync(
        AuthorId? peerAuthorId = null,
        string? rootDirectory = null,
        CancellationToken ct = default)
    {
        AccountSession session = RequireSession();
        SqliteDirectMessageRepository repo = _dmRepo
            ?? new SqliteDirectMessageRepository(
                WhispernetPaths.GetDirectMessagesDbPath(rootDirectory ?? _dataRootDirectory, session.Profile.AuthorId));

        if (_dmRepo is null)
        {
            await repo.InitializeAsync(ct).ConfigureAwait(false);
            _dmRepo = repo;
        }

        IReadOnlyList<DirectMessageRecord> all = await repo.LoadAllMessagesAsync(ct).ConfigureAwait(false);
        if (peerAuthorId is AuthorId pid)
        {
            return all.Where(m => m.PeerAuthorId == pid).ToList();
        }
        return all;
    }

    public Task SendTypingIndicatorAsync(AuthorId recipientAuthorId, bool isTyping, CancellationToken ct = default)
        => _dmService is not null
            ? _dmService.SendTypingIndicatorAsync(recipientAuthorId, isTyping, ct)
            : Task.CompletedTask;

    // =========================================================================
    // 4. NOTIFICATION FUNCTIONS
    // =========================================================================

    public WhispernetNotification NotifyNewMessage(
        string senderName,
        string messagePreview,
        string? groupId = null,
        string? channelId = null,
        AuthorId? dmPeerId = null)
    {
        string trimmed = messagePreview.Length > 120 ? messagePreview[..117] + "..." : messagePreview;
        var notif = new WhispernetNotification(
            Id: Guid.NewGuid(),
            Kind: NotificationKind.NewMessage,
            Title: $"New message from {senderName}",
            Body: trimmed,
            CreatedAtUtc: DateTimeOffset.UtcNow,
            GroupId: groupId,
            ChannelId: channelId,
            PeerAuthorId: dmPeerId);
        NotificationRaised?.Invoke(notif);
        return notif;
    }

    public WhispernetNotification NotifyTrustedPeerRequest(AuthorId senderId, string senderName)
    {
        var notif = new WhispernetNotification(
            Id: Guid.NewGuid(),
            Kind: NotificationKind.TrustedPeerRequest,
            Title: "Incoming TrustedPeer Request",
            Body: $"{senderName} wants to add you as a trusted peer.",
            CreatedAtUtc: DateTimeOffset.UtcNow,
            PeerAuthorId: senderId);
        NotificationRaised?.Invoke(notif);
        return notif;
    }

    public WhispernetNotification NotifyGroupJoinRequest(
        GroupId groupId,
        string groupTitle,
        AuthorId requesterId,
        string requesterName)
    {
        var notif = new WhispernetNotification(
            Id: Guid.NewGuid(),
            Kind: NotificationKind.GroupJoinRequest,
            Title: $"Group Join Request — {groupTitle}",
            Body: $"{requesterName} requested to join '{groupTitle}'.",
            CreatedAtUtc: DateTimeOffset.UtcNow,
            GroupId: groupId.Value,
            PeerAuthorId: requesterId);
        NotificationRaised?.Invoke(notif);
        return notif;
    }

    // =========================================================================
    // 5. ANTI-SPAM HASHCASH & COMPOSER BLOCKING FUNCTIONS
    // =========================================================================

    /// <summary>
    /// Solves a memory-hard Hashcash challenge on a background thread while notifying the UI
    /// to block the chat textarea until the PoW is solved.
    /// </summary>
    public async Task<HashcashStamp> SolveHashcashChallengeAsync(
        string contextBindingHex,
        int requiredBits,
        CancellationToken ct = default)
    {
        if (requiredBits <= 0)
        {
            return new HashcashStamp(0, 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), contextBindingHex);
        }

        _isHashcashBlocked = true;
        _activeHashcashDifficultyBits = requiredBits;
        ComposerBlockChanged?.Invoke(true, requiredBits);
        StatusChanged?.Invoke($"Solving anti-spam Hashcash ({requiredBits}-bit memory-hard PoW)...");

        try
        {
            long issuedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return await Task.Run(
                () => HashcashRateLimiterEngine.Solve(contextBindingHex, requiredBits, issuedAtMs, ct),
                ct).ConfigureAwait(false);
        }
        finally
        {
            _isHashcashBlocked = false;
            _activeHashcashDifficultyBits = null;
            ComposerBlockChanged?.Invoke(IsComposerBlocked, null);
        }
    }

    public IReadOnlyDictionary<(string PeerKey, TrafficClass Class), PeerTrafficWindow> GetPeerTrafficStats()
        => _meshService?.GetTrafficSnapshot()
           ?? new Dictionary<(string PeerKey, TrafficClass Class), PeerTrafficWindow>();

    private AccountSession RequireSession()
        => _session ?? throw new InvalidOperationException("No unlocked account session.");

    private IMeshTransport RequireTransport()
        => _transport ?? throw new InvalidOperationException("Mesh transport is not running.");

    private GroupMeshService RequireMesh()
        => _meshService ?? throw new InvalidOperationException("GroupMeshService is not initialized.");

    private DirectMessagingService RequireDm()
        => _dmService ?? throw new InvalidOperationException("DirectMessagingService is not initialized.");
}
