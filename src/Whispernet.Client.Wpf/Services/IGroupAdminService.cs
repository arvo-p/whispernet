using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Services;

/// <summary>
/// Administration des groupes (manuel, section 3) : demandes d'adhésion en attente, approbation, refus.
/// Les événements sont levés sur le thread de l'interface.
/// </summary>
public interface IGroupAdminService
{
    /// <summary>La liste des demandes en attente d'un groupe a changé.</summary>
    event Action<GroupId>? PendingRequestsChanged;

    /// <summary>Nouvelle demande d'adhésion reçue et mise en attente (pour notifier l'administrateur).</summary>
    event Action<GroupGovernanceState, JoinApprovalRequest>? JoinRequestReceived;

    /// <summary>Un membre a été admis automatiquement grâce à un lien d'invitation pré-approuvé.</summary>
    event Action<GroupGovernanceState, JoinApprovalRequest>? MemberAutoAdmitted;

    /// <summary>
    /// Groupes que l'on administre : ils sont inscrits sur le maillage pour recevoir les demandes.
    /// À rappeler à chaque rechargement de la liste des groupes.
    /// </summary>
    void TrackGroups(IEnumerable<GroupGovernanceState> groups);

    /// <summary>Vrai si l'utilisateur courant est propriétaire ou modérateur du groupe.</summary>
    bool CanModerate(GroupGovernanceState group);

    IReadOnlyList<JoinApprovalRequest> GetPendingRequests(GroupId groupId);

    /// <summary>Admet le demandeur (action de modération signée, enregistrée et diffusée au groupe).</summary>
    Task ApproveAsync(GroupGovernanceState group, AuthorId requesterId, CancellationToken ct = default);

    /// <summary>Refuse (ignore) la demande, localement.</summary>
    bool Refuse(GroupId groupId, AuthorId requesterId);

    /// <summary>Vrai si l'utilisateur courant est le propriétaire du groupe (seul à pouvoir modifier le manifeste).</summary>
    bool IsOwner(GroupGovernanceState group);

    /// <summary>
    /// Objet d'état « vivant » du groupe (celui que le maillage met à jour) ; à utiliser pour toute action
    /// d'administration plutôt qu'une copie rechargée depuis le coffre.
    /// </summary>
    GroupGovernanceState Resolve(GroupGovernanceState group);

    /// <summary>Nomme un membre modérateur (propriétaire uniquement).</summary>
    Task PromoteModeratorAsync(GroupGovernanceState group, AuthorId memberId, string publicKeySpkiBase64,
        NodeId? lastKnownNodeId, CancellationToken ct = default);

    /// <summary>Retire le rôle de modérateur (propriétaire uniquement).</summary>
    Task DemoteModeratorAsync(GroupGovernanceState group, AuthorId memberId, NodeId? lastKnownNodeId,
        CancellationToken ct = default);
}
