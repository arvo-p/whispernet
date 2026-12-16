using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Services;

/// <summary>
/// Implémentation de <see cref="IGroupAdminService"/>.
/// La façade expose GetPendingGroupJoinRequests / ApproveGroupJoinAsync / IgnoreGroupJoin, mais rien ne
/// branchait les demandes reçues du réseau (GroupMeshService.JoinRequestReceived) sur la liste d'attente :
/// ce service le fait via GroupGovernanceService.TryProcessJoinApprovalRequest.
/// </summary>
public sealed class FacadeGroupAdminService : IGroupAdminService, IDisposable
{
    private readonly WhispernetClientFacade _facade;
    private readonly GroupGovernanceService _governance;
    private readonly AccountSession _session;
    private readonly SynchronizationContext? _ui;
    private readonly object _gate = new();
    private readonly Dictionary<GroupId, GroupGovernanceState> _tracked = new();
    private GroupMeshService? _mesh;

    public event Action<GroupId>? PendingRequestsChanged;
    public event Action<GroupGovernanceState, JoinApprovalRequest>? JoinRequestReceived;
    public event Action<GroupGovernanceState, JoinApprovalRequest>? MemberAutoAdmitted;

    /// <summary>Erreurs non bloquantes (demande invalide, mauvais mot de passe...) pour le journal.</summary>
    public event Action<string>? LogEmitted;

    public FacadeGroupAdminService(WhispernetClientFacade facade, GroupGovernanceService governance, AccountSession session)
    {
        _facade = facade;
        _governance = governance;
        _session = session;
        _ui = SynchronizationContext.Current;
        _governance.PendingRequestsChanged += OnPendingRequestsChanged;
        AttachToRuntime();
    }

    /// <summary>Se branche sur le GroupMeshService courant. À rappeler si le runtime réseau est redémarré.</summary>
    public void AttachToRuntime()
    {
        GroupMeshService? current = _facade.MeshService;
        if (ReferenceEquals(current, _mesh)) return;

        if (_mesh is not null) _mesh.JoinRequestReceived -= OnJoinRequestReceived;
        _mesh = current;
        if (_mesh is null) return;
        _mesh.JoinRequestReceived += OnJoinRequestReceived;

        lock (_gate)
            foreach (GroupGovernanceState group in _tracked.Values) RegisterOnMesh(group);
    }

    public void TrackGroups(IEnumerable<GroupGovernanceState> groups)
    {
        lock (_gate)
        {
            foreach (GroupGovernanceState group in groups)
            {
                // On garde le premier objet d'état connu : c'est celui que le maillage modifie.
                if (!_tracked.ContainsKey(group.GroupId)) _tracked[group.GroupId] = Resolve(group);
                RegisterOnMesh(group);
            }
        }
    }

    public bool CanModerate(GroupGovernanceState group) => _facade.IsCurrentUserModerator(Resolve(group));

    public IReadOnlyList<JoinApprovalRequest> GetPendingRequests(GroupId groupId) =>
        _facade.GetPendingGroupJoinRequests(groupId);

    public async Task ApproveAsync(GroupGovernanceState group, AuthorId requesterId, CancellationToken ct = default)
    {
        GroupGovernanceState state = Resolve(group);
        JoinApprovalRequest? request = GetPendingRequests(state.GroupId)
            .FirstOrDefault(r => r.RequesterAuthorId == requesterId);

        // Signe l'admission, l'enregistre et la diffuse aux membres connectés du groupe.
        await _facade.ApproveGroupJoinAsync(state, requesterId, ct);

        // Le nouveau membre n'est pas forcément dans la vue active du groupe : on lui envoie
        // directement la synchro complète (manifeste + membres), c'est elle qui ajoute le groupe chez lui.
        if (request is not null && _mesh is { } mesh)
        {
            try
            {
                GroupRosterSyncPayload payload = mesh.BuildSyncPayload(state.GroupId);
                await mesh.SendSyncPayloadAsync(request.RequesterNodeId, payload, ct);
            }
            catch (Exception ex)
            {
                Post(() => LogEmitted?.Invoke(
                    $"Approbation enregistrée, mais {request.RequesterUsername} est injoignable pour l'instant : {ex.Message}"));
            }
        }
    }

    public bool Refuse(GroupId groupId, AuthorId requesterId) => _facade.IgnoreGroupJoin(groupId, requesterId);

    public bool IsOwner(GroupGovernanceState group) =>
        string.Equals(group.CurrentManifest.OwnerPublicKeySpkiBase64, _session.Profile.PublicKeySpkiBase64,
            StringComparison.Ordinal);

    public Task PromoteModeratorAsync(GroupGovernanceState group, AuthorId memberId, string publicKeySpkiBase64,
        NodeId? lastKnownNodeId, CancellationToken ct = default) =>
        _facade.AddModeratorAsync(Resolve(group), memberId, publicKeySpkiBase64, "Nommé modérateur", lastKnownNodeId, ct);

    public Task DemoteModeratorAsync(GroupGovernanceState group, AuthorId memberId, NodeId? lastKnownNodeId,
        CancellationToken ct = default) =>
        _facade.RemoveModeratorAsync(Resolve(group), memberId, "Rôle de modérateur retiré", lastKnownNodeId, ct);

    // ------------------------------------------------------------------ réception réseau (thread réseau)

    private async void OnJoinRequestReceived(JoinApprovalRequest request)
    {
        GroupGovernanceState? state;
        lock (_gate)
        {
            state = _mesh is not null && _mesh.TryGetGroupGovernanceState(request.GroupId, out GroupGovernanceState? meshState)
                    && meshState is not null
                ? meshState
                : _tracked.GetValueOrDefault(request.GroupId);
        }
        if (state is null)
        {
            // La demande peut arriver avant que la liste des groupes soit chargée : on regarde dans le coffre.
            try
            {
                state = await _governance.LoadGroupFromVaultAsync(_session, request.GroupId);
                lock (_gate) _tracked.TryAdd(state.GroupId, state);
                RegisterOnMesh(state);
            }
            catch
            {
                return; // groupe inconnu ici
            }
        }

        // Seuls les administrateurs (propriétaire / modérateurs) traitent les demandes.
        if (!_facade.IsModerator(state, _session.Profile.AuthorId)) return;

        try
        {
            if (!_governance.TryProcessJoinApprovalRequest(state, request, out string? error, out ModerationAction? autoAdmitted, _session))
            {
                Post(() => LogEmitted?.Invoke(
                    $"Demande d'adhésion de {request.RequesterUsername} refusée automatiquement : {error}"));
                return;
            }

            if (autoAdmitted is not null)
            {
                // Lien pré-approuvé : membre admis tout de suite. On enregistre et on diffuse comme ApproveGroupJoinAsync.
                await _governance.SaveGroupToVaultAsync(_session, state);
                if (_mesh is { } mesh)
                {
                    mesh.RegisterGroup(state);
                    await mesh.BroadcastSyncPayloadAsync(state.GroupId);
                    await mesh.SendSyncPayloadAsync(request.RequesterNodeId, mesh.BuildSyncPayload(state.GroupId));
                }
                Post(() => MemberAutoAdmitted?.Invoke(state, request));
                return;
            }

            if (GetPendingRequests(state.GroupId).Any(r => r.RequesterAuthorId == request.RequesterAuthorId))
            {
                Post(() => JoinRequestReceived?.Invoke(state, request));
            }
            else if (state.GetMemberStatus(request.RequesterAuthorId) is MemberStatus.Admitted or MemberStatus.Silenced
                     && _mesh is { } meshForMember)
            {
                // Déjà admis (approuvé pendant qu'il était hors ligne) : on lui renvoie le groupe.
                await meshForMember.SendSyncPayloadAsync(request.RequesterNodeId, meshForMember.BuildSyncPayload(state.GroupId));
            }
        }
        catch (Exception ex)
        {
            Post(() => LogEmitted?.Invoke($"Erreur sur une demande d'adhésion : {ex.Message}"));
        }
    }

    private void OnPendingRequestsChanged(GroupId groupId) => Post(() => PendingRequestsChanged?.Invoke(groupId));

    // ------------------------------------------------------------------ helpers

    public GroupGovernanceState Resolve(GroupGovernanceState group)
    {
        if (_mesh is not null && _mesh.TryGetGroupGovernanceState(group.GroupId, out GroupGovernanceState? meshState)
            && meshState is not null)
            return meshState;
        lock (_gate) return _tracked.GetValueOrDefault(group.GroupId) ?? group;
    }

    private void RegisterOnMesh(GroupGovernanceState group)
    {
        if (_mesh is null || group.CurrentManifest.IsTerminated) return;
        if (!_mesh.TryGetGroupGovernanceState(group.GroupId, out _))
            _mesh.RegisterGroup(_tracked.GetValueOrDefault(group.GroupId) ?? group);
    }

    private void Post(Action action)
    {
        if (_ui is null) action();
        else _ui.Post(_ => action(), null);
    }

    public void Dispose()
    {
        _governance.PendingRequestsChanged -= OnPendingRequestsChanged;
        if (_mesh is not null) _mesh.JoinRequestReceived -= OnJoinRequestReceived;
        _mesh = null;
    }
}
