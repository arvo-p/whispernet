using Whispernet.Core;

namespace Whispernet.Client.Wpf.Services;

/// <summary>
/// Messages directs chiffrés E2EE entre pairs (manuel, sections 4 et 10).
/// Les événements sont levés sur le thread de l'interface.
/// </summary>
public interface IDirectMessageService
{
    /// <summary>Faux tant que le runtime réseau (DirectMessagingService) n'est pas démarré.</summary>
    bool IsAvailable { get; }

    event Action<DirectMessageRecord>? MessageReceived;
    event Action<DirectMessageRecord>? MessageQueued;
    event Action<Guid, DirectMessageStatus, DateTimeOffset?>? MessageStatusChanged;

    /// <summary>(auteur, est en train d'écrire)</summary>
    event Action<AuthorId, bool>? TypingChanged;

    /// <summary>Historique local de la conversation avec ce pair, du plus ancien au plus récent.</summary>
    Task<IReadOnlyList<DirectMessageRecord>> LoadThreadAsync(AuthorId peerAuthorId, CancellationToken ct = default);

    /// <summary>Envoie un DM (ou le met en file DTN si le pair est hors ligne).</summary>
    Task<DirectMessageRecord> SendAsync(TrustedPeerEntry peer, string content, CancellationToken ct = default);

    Task SendTypingAsync(AuthorId peerAuthorId, bool isTyping, CancellationToken ct = default);

    /// <summary>Dernière activité observée pour ce pair sur le réseau (null si jamais vu).</summary>
    DateTimeOffset? GetLastSeen(AuthorId peerAuthorId);
}
