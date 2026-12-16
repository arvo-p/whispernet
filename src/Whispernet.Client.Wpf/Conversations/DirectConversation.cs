using Whispernet.Client.Wpf.Services;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Conversations;

/// <summary>Conversation directe (DM chiffré E2EE) avec un pair de confiance.</summary>
public sealed class DirectConversation : IConversation
{
    private readonly TrustedPeerEntry _peer;
    private readonly IDirectMessageService _dm;
    private readonly string _selfName;
    private readonly AuthorId _selfId;

    public event Action<ChatMessageItem>? MessageAdded;
    public event Action<string, string>? MessageStatusChanged;
    public event Action<string?>? TypingTextChanged;

    public DirectConversation(TrustedPeerEntry peer, IDirectMessageService dm, string selfName, AuthorId selfId)
    {
        _selfId = selfId;
        _peer = peer;
        _dm = dm;
        _selfName = selfName;

        _dm.MessageReceived += OnMessageReceived;
        _dm.MessageQueued += OnMessageQueued;
        _dm.MessageStatusChanged += OnMessageStatusChanged;
        _dm.TypingChanged += OnTypingChanged;
    }

    public AuthorId PeerAuthorId => _peer.PeerAuthorId;
    public string Title => _peer.DisplayName;
    public string Subtitle => "Message direct chiffré de bout en bout";
    public bool CanSend => _dm.IsAvailable;
    public string? DisabledReason => _dm.IsAvailable
        ? null
        : "Le réseau P2P n'est pas démarré : les messages directs sont indisponibles.";
    public string? PlaceholderText => $"Aucun message avec {_peer.DisplayName} pour l'instant. Dites bonjour !";

    public async Task<IReadOnlyList<ChatMessageItem>> LoadMessagesAsync(CancellationToken ct = default)
    {
        IReadOnlyList<DirectMessageRecord> thread = await _dm.LoadThreadAsync(_peer.PeerAuthorId, ct);
        return thread.Select(ToItem).ToList();
    }

    public async Task SendAsync(string text, CancellationToken ct = default)
    {
        DirectMessageRecord sent = await _dm.SendAsync(_peer, text, ct);
        // MessageQueued peut déjà l'avoir ajouté : la colonne ignore les doublons par Id.
        MessageAdded?.Invoke(ToItem(sent));
    }

    public Task NotifyTypingAsync(bool isTyping) => _dm.SendTypingAsync(_peer.PeerAuthorId, isTyping);

    private void OnMessageReceived(DirectMessageRecord record)
    {
        if (record.PeerAuthorId != _peer.PeerAuthorId) return;
        TypingTextChanged?.Invoke(null);
        MessageAdded?.Invoke(ToItem(record));
    }

    private void OnMessageQueued(DirectMessageRecord record)
    {
        if (record.PeerAuthorId == _peer.PeerAuthorId) MessageAdded?.Invoke(ToItem(record));
    }

    private void OnMessageStatusChanged(Guid id, DirectMessageStatus status, DateTimeOffset? deliveredAt) =>
        MessageStatusChanged?.Invoke(id.ToString(), StatusText(status));

    private void OnTypingChanged(AuthorId author, bool isTyping)
    {
        if (author != _peer.PeerAuthorId) return;
        TypingTextChanged?.Invoke(isTyping ? $"{_peer.DisplayName} est en train d'écrire…" : null);
    }

    private ChatMessageItem ToItem(DirectMessageRecord m) => new()
    {
        Id = m.MessageUuid.ToString(),
        AuthorName = m.IsOutgoing ? _selfName : _peer.DisplayName,
        Content = m.Content,
        SentAt = m.SentAtUtc,
        IsOutgoing = m.IsOutgoing,
        AuthorIdValue = (m.IsOutgoing ? _selfId : m.PeerAuthorId).Value,
        StatusText = m.IsOutgoing ? StatusText(m.Status) : string.Empty,
    };

    public static string StatusText(DirectMessageStatus status) => status switch
    {
        DirectMessageStatus.Sending => "Envoi…",
        DirectMessageStatus.Delivered => "Distribué",
        DirectMessageStatus.QueuedViaRelay => "En file via relais",
        DirectMessageStatus.WaitingForPeer => "En attente du destinataire",
        DirectMessageStatus.Failed => "Échec de l'envoi",
        _ => status.ToString(),
    };

    public void Dispose()
    {
        _dm.MessageReceived -= OnMessageReceived;
        _dm.MessageQueued -= OnMessageQueued;
        _dm.MessageStatusChanged -= OnMessageStatusChanged;
        _dm.TypingChanged -= OnTypingChanged;
    }
}
