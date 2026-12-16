using Whispernet.Core;

namespace Whispernet.Client.Wpf.Services;

/// <summary>Adhésion envoyée, en attente d'approbation par un administrateur du groupe.</summary>
public sealed record PendingGroupJoin(string InviteLink, string GroupIdValue, string Title, DateTimeOffset RequestedAtUtc);

/// <summary>
/// Synchronisation des groupes reçue du réseau : groupes rejoints après approbation, mises à jour des membres,
/// adhésions en attente (enregistrées sur disque et renvoyées à chaque ouverture).
/// Les événements sont levés sur le thread de l'interface.
/// </summary>
public interface IGroupSyncService
{
    /// <summary>Un groupe a été mis à jour depuis le réseau. <c>joined</c> : on vient d'y être admis.</summary>
    event Action<GroupId, bool>? GroupUpdated;

    /// <summary>La liste des adhésions en attente a changé.</summary>
    event Action? PendingJoinsChanged;

    IReadOnlyList<PendingGroupJoin> PendingJoins { get; }

    /// <summary>Envoie la demande d'adhésion et la garde en attente jusqu'à l'approbation.</summary>
    Task JoinByLinkAsync(string inviteLink, string? joinPassword = null, CancellationToken ct = default);

    /// <summary>Abandonne une adhésion en attente.</summary>
    void CancelPendingJoin(string groupIdValue);
}
