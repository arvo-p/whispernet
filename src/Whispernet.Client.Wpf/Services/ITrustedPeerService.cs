using Whispernet.Core;

namespace Whispernet.Client.Wpf.Services;

/// <summary>
/// Pairs de confiance (manuel, section 4) : lien de confiance, demandes, acceptation / rejet,
/// suppression et restriction des DM. Les événements sont levés sur le thread de l'interface.
/// </summary>
public interface ITrustedPeerService
{
    /// <summary>Vrai si seuls les pairs de confiance peuvent nous envoyer des DM.</summary>
    bool RestrictDmsToTrustedPeers { get; }

    /// <summary>La liste des pairs ou des demandes a changé.</summary>
    event Action? Changed;

    IReadOnlyList<TrustedPeerEntry> GetAcceptedPeers();
    IReadOnlyList<TrustedPeerEntry> GetIncomingRequests();
    IReadOnlyList<TrustedPeerEntry> GetOutgoingRequests();
    TrustedPeerStatus GetStatus(AuthorId peerAuthorId);

    /// <summary>Génère notre lien partageable whispernet://trustedpeer/...</summary>
    string CreateTrustedPeerLink();

    Task<TrustedPeerEntry> SendRequestByLinkAsync(string trustedPeerLink, CancellationToken ct = default);

    Task<TrustedPeerEntry> SendRequestAsync(AuthorId recipientAuthorId, string recipientPublicKeySpkiBase64,
        string recipientDisplayName, NodeId? recipientNodeId = null, CancellationToken ct = default);

    Task<TrustedPeerEntry> AcceptRequestAsync(AuthorId peerAuthorId, CancellationToken ct = default);
    Task<TrustedPeerEntry> RejectRequestAsync(AuthorId peerAuthorId, CancellationToken ct = default);
    Task RemoveAsync(AuthorId peerAuthorId, CancellationToken ct = default);
    Task SetRestrictDmsToTrustedPeersAsync(bool restrictToTrustedPeers, CancellationToken ct = default);
}
