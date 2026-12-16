using System.IO;
using System.Text.Json;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Services;

/// <summary>
/// Le « câblage » réseau que WhispernetClientFacade.StartMeshRuntimeAsync ne fait pas :
/// <list type="bullet">
/// <item>démarre la boucle de réception du transport (sans elle, AUCUN paquet entrant n'est traité :
///   demandes d'adhésion, synchros de groupe, messages, DM, pairs de confiance) ;</item>
/// <item>branche TrustedpeerService sur le transport et lui transmet ses paquets ;</item>
/// <item>applique les RosterSync et actions de modération reçues, puis enregistre le groupe dans le coffre
///   (c'est ce qui fait apparaître un groupe chez le membre qui vient d'être approuvé) ;</item>
/// <item>garde sur disque les adhésions en attente et les renvoie à chaque ouverture.</item>
/// </list>
/// </summary>
public sealed class MeshRuntimeWiring : IGroupSyncService, IDisposable
{
    private const string PendingJoinsFileName = "pending_group_joins.json";

    private readonly WhispernetClientFacade _facade;
    private readonly AccountService _accounts;
    private readonly GroupGovernanceService _governance;
    private readonly TrustedpeerService _trustedPeers;
    private readonly AccountSession _session;
    private readonly SynchronizationContext? _ui;
    private readonly string _pendingJoinsPath;
    private readonly object _gate = new();
    private readonly List<PendingGroupJoin> _pendingJoins = new();

    private IMeshTransport? _transport;
    private GroupMeshService? _mesh;
    private CancellationTokenSource? _acceptLoopCts;

    public event Action<GroupId, bool>? GroupUpdated;
    public event Action? PendingJoinsChanged;

    /// <summary>Messages pour le journal d'activité.</summary>
    public event Action<string>? LogEmitted;

    public MeshRuntimeWiring(WhispernetClientFacade facade, AccountService accounts, GroupGovernanceService governance,
        TrustedpeerService trustedPeers, AccountSession session)
    {
        _facade = facade;
        _accounts = accounts;
        _governance = governance;
        _trustedPeers = trustedPeers;
        _session = session;
        _ui = SynchronizationContext.Current;
        _pendingJoinsPath = Path.Combine(session.AccountDirectory, PendingJoinsFileName);
        LoadPendingJoins();
    }

    public IReadOnlyList<PendingGroupJoin> PendingJoins
    {
        get { lock (_gate) return _pendingJoins.ToList(); }
    }

    /// <summary>
    /// Se branche sur le runtime courant de la façade (transport, maillage, DM). Sans effet si déjà branché.
    /// À rappeler après chaque (re)démarrage du runtime.
    /// </summary>
    public void AttachToRuntime()
    {
        IMeshTransport? transport = _facade.CurrentTransport;
        GroupMeshService? mesh = _facade.MeshService;
        if (ReferenceEquals(transport, _transport) && ReferenceEquals(mesh, _mesh)) return;

        Detach();
        _transport = transport;
        _mesh = mesh;
        if (transport is null || mesh is null) return;

        mesh.RosterSyncReceived += OnRosterSyncReceived;
        mesh.ModerationActionReceived += OnModerationActionReceived;
        mesh.TrustedPeerRequestReceived += OnTrustedPeerRequest;
        mesh.TrustedPeerResponseReceived += OnTrustedPeerResponse;
        mesh.TrustedPeerRemoveReceived += OnTrustedPeerRemove;
        mesh.TrustedPeerPacketAckReceived += OnTrustedPeerAck;
        mesh.MutualTrustedPeerSyncReceived += OnMutualTrustedPeerSync;

        // 1) Pairs de confiance : transport + maillage + DM (sinon les demandes restent en file pour toujours).
        _trustedPeers.AttachMesh(transport, mesh, _facade.DmService);

        // 2) Boucle de réception : chaque paquet reçu passe par GroupMeshService.HandleIncomingPayload.
        _acceptLoopCts = new CancellationTokenSource();
        transport.StartAcceptLoop(payload =>
        {
            try { mesh.HandleIncomingPayload(payload); }
            catch (Exception ex) { Log($"Paquet réseau ignoré : {ex.Message}"); }
        }, _acceptLoopCts.Token);

        Log("Réception réseau démarrée.");

        // 3) Adhésions en attente : on renvoie les demandes (l'administrateur ne les garde qu'en mémoire).
        _ = ResendPendingJoinsAsync();
    }

    // ------------------------------------------------------------------ adhésions

    public async Task JoinByLinkAsync(string inviteLink, string? joinPassword = null, CancellationToken ct = default)
    {
        GroupInvitationData invitation = GroupGovernanceService.ParseInvitationLink(inviteLink);
        await _facade.JoinGroupByLinkAsync(inviteLink, joinPassword, ct);

        lock (_gate)
        {
            _pendingJoins.RemoveAll(p => p.GroupIdValue == invitation.GroupId.Value);
            _pendingJoins.Add(new PendingGroupJoin(inviteLink, invitation.GroupId.Value, invitation.Title, DateTimeOffset.UtcNow));
        }
        SavePendingJoins();
        Post(() => PendingJoinsChanged?.Invoke());
    }

    public void CancelPendingJoin(string groupIdValue)
    {
        bool removed;
        lock (_gate) removed = _pendingJoins.RemoveAll(p => p.GroupIdValue == groupIdValue) > 0;
        if (!removed) return;
        SavePendingJoins();
        Post(() => PendingJoinsChanged?.Invoke());
    }

    private async Task ResendPendingJoinsAsync()
    {
        foreach (PendingGroupJoin pending in PendingJoins)
        {
            try
            {
                await _facade.JoinGroupByLinkAsync(pending.InviteLink);
                Log($"Demande d'adhésion à « {pending.Title} » renvoyée.");
            }
            catch (Exception ex)
            {
                Log($"Impossible de renvoyer la demande pour « {pending.Title} » : {ex.Message}");
            }
        }
    }

    private bool IsPendingJoin(GroupId groupId)
    {
        lock (_gate) return _pendingJoins.Any(p => p.GroupIdValue == groupId.Value);
    }

    // ------------------------------------------------------------------ synchro des groupes (thread réseau)

    private async void OnRosterSyncReceived(GroupRosterSyncPayload payload)
    {
        GroupMeshService? mesh = _mesh;
        if (mesh is null) return;

        GroupId groupId = payload.Manifest.GroupId;
        bool known = mesh.TryGetGroupGovernanceState(groupId, out GroupGovernanceState? before) && before is not null;
        bool pending = IsPendingJoin(groupId);

        // On n'accepte un groupe inconnu que si on a demandé à le rejoindre.
        if (!known && !pending) return;

        MemberStatus statusBefore = known ? before!.GetMemberStatus(_session.Profile.AuthorId) : MemberStatus.Unknown;

        try
        {
            if (!mesh.ApplySyncPayload(payload, _accounts.VerifySignature, out string? error))
            {
                Log($"Synchro du groupe ignorée : {error}");
                return;
            }
            if (!mesh.TryGetGroupGovernanceState(groupId, out GroupGovernanceState? state) || state is null) return;

            MemberStatus statusNow = state.GetMemberStatus(_session.Profile.AuthorId);
            bool isMember = statusNow is MemberStatus.Admitted or MemberStatus.Silenced
                            || _facade.IsCurrentUserModerator(state);
            if (!isMember) return; // pas encore approuvé : on attend

            await _governance.SaveGroupToVaultAsync(_session, state);

            bool justJoined = pending || (statusBefore != statusNow && statusNow == MemberStatus.Admitted);
            if (pending) CancelPendingJoin(groupId.Value);
            if (justJoined) Log($"Vous avez été admis dans « {state.CurrentManifest.Title} ».");

            Post(() => GroupUpdated?.Invoke(groupId, justJoined));
        }
        catch (Exception ex)
        {
            Log($"Erreur de synchro du groupe : {ex.Message}");
        }
    }

    private async void OnModerationActionReceived(ModerationAction action)
    {
        GroupMeshService? mesh = _mesh;
        if (mesh is null || !mesh.TryGetGroupGovernanceState(action.GroupId, out GroupGovernanceState? state) || state is null)
            return;

        try
        {
            if (!GroupGovernanceEngine.TryApplyModerationAction(state, action, _accounts.VerifySignature, out _, out string? error))
            {
                Log($"Action de modération ignorée : {error}");
                return;
            }
            mesh.RegisterGroup(state);
            await _governance.SaveGroupToVaultAsync(_session, state);
            Post(() => GroupUpdated?.Invoke(action.GroupId, false));
        }
        catch (Exception ex)
        {
            Log($"Erreur sur une action de modération : {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ pairs de confiance (thread réseau)

    private void OnTrustedPeerRequest(TrustedPeerRequestPacket p) => Run(() => _trustedPeers.HandleIncomingTrustedPeerRequestAsync(p));
    private void OnTrustedPeerResponse(TrustedPeerResponsePacket p) => Run(() => _trustedPeers.HandleIncomingTrustedPeerResponseAsync(p));
    private void OnTrustedPeerRemove(TrustedPeerRemovePacket p) => Run(() => _trustedPeers.HandleIncomingTrustedPeerRemoveAsync(p));
    private void OnTrustedPeerAck(TrustedPeerPacketAck p) => Run(() => _trustedPeers.HandleIncomingTrustedPeerPacketAckAsync(p));
    private void OnMutualTrustedPeerSync(MutualTrustedPeerSyncPacket p) => Run(() => _trustedPeers.HandleIncomingMutualTrustedPeerSyncAsync(p));

    private async void Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { Log($"Paquet de pair de confiance ignoré : {ex.Message}"); }
    }

    // ------------------------------------------------------------------ persistance des adhésions en attente

    private void LoadPendingJoins()
    {
        try
        {
            if (!File.Exists(_pendingJoinsPath)) return;
            var items = JsonSerializer.Deserialize<List<PendingGroupJoin>>(File.ReadAllText(_pendingJoinsPath));
            if (items is null) return;
            lock (_gate)
            {
                // Une demande vieille de plus de 7 jours est abandonnée.
                _pendingJoins.AddRange(items.Where(i => DateTimeOffset.UtcNow - i.RequestedAtUtc < TimeSpan.FromDays(7)));
            }
        }
        catch
        {
            // Fichier illisible : on repart d'une liste vide.
        }
    }

    private void SavePendingJoins()
    {
        try
        {
            List<PendingGroupJoin> snapshot;
            lock (_gate) snapshot = _pendingJoins.ToList();
            File.WriteAllText(_pendingJoinsPath, JsonSerializer.Serialize(snapshot));
        }
        catch (Exception ex)
        {
            Log($"Impossible d'enregistrer les adhésions en attente : {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ helpers

    private void Log(string message) => Post(() => LogEmitted?.Invoke(message));

    private void Post(Action action)
    {
        if (_ui is null) action();
        else _ui.Post(_ => action(), null);
    }

    private void Detach()
    {
        _acceptLoopCts?.Cancel();
        _acceptLoopCts?.Dispose();
        _acceptLoopCts = null;

        if (_mesh is not null)
        {
            _mesh.RosterSyncReceived -= OnRosterSyncReceived;
            _mesh.ModerationActionReceived -= OnModerationActionReceived;
            _mesh.TrustedPeerRequestReceived -= OnTrustedPeerRequest;
            _mesh.TrustedPeerResponseReceived -= OnTrustedPeerResponse;
            _mesh.TrustedPeerRemoveReceived -= OnTrustedPeerRemove;
            _mesh.TrustedPeerPacketAckReceived -= OnTrustedPeerAck;
            _mesh.MutualTrustedPeerSyncReceived -= OnMutualTrustedPeerSync;
        }
        _mesh = null;
        _transport = null;
    }

    public void Dispose()
    {
        Detach();
        _trustedPeers.AttachMesh(null, null, null);
    }
}
