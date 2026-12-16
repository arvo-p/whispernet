using Whispernet.Client.Wpf.Services;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Conversations;

/// <summary>Salon de groupe : messages signés dans le DAG causal du salon et diffusés aux membres.</summary>
public sealed class ChannelConversation : IConversation
{
    private readonly GroupGovernanceState _group;
    private readonly GroupChannel _channel;
    private readonly IGroupChatService _chat;
    private readonly AuthorId _selfId;

    public event Action<ChatMessageItem>? MessageAdded;
    public event Action<string, string>? MessageStatusChanged { add { } remove { } }
    public event Action<string?>? TypingTextChanged { add { } remove { } }

    public ChannelConversation(GroupGovernanceState group, GroupChannel channel, IGroupChatService chat, AuthorId selfId)
    {
        _group = group;
        _channel = channel;
        _chat = chat;
        _selfId = selfId;
        _chat.MessagesAdded += OnMessagesAdded;
    }

    public string Title => _channel.DisplayName;
    public string Subtitle => $"{_group.CurrentManifest.Title} · créé le {_channel.CreatedAtUtc.ToLocalTime():d}";

    public bool CanSend => DisabledReason is null;

    public string? DisabledReason
    {
        get
        {
            if (!_chat.IsAvailable) return "Le réseau P2P n'est pas démarré : impossible d'écrire dans ce salon.";
            if (_group.CurrentManifest.IsTerminated) return "Ce groupe a été fermé définitivement.";
            return _group.GetMemberStatus(_selfId) switch
            {
                MemberStatus.Silenced => "Vous avez été réduit au silence dans ce groupe.",
                MemberStatus.Banned => "Vous avez été banni de ce groupe.",
                _ => null,
            };
        }
    }

    public string? PlaceholderText => $"Aucun message dans {_channel.DisplayName} pour l'instant. Lancez la conversation !";

    public async Task<IReadOnlyList<ChatMessageItem>> LoadMessagesAsync(CancellationToken ct = default)
    {
        IReadOnlyList<ChatEvent> history = await _chat.OpenChannelAsync(_group, _channel.ChannelId, ct);
        return history.Select(ToItem).ToList();
    }

    public async Task SendAsync(string text, CancellationToken ct = default)
    {
        ChatEvent evt = await _chat.SendAsync(_group, _channel.ChannelId, text, ct);
        MessageAdded?.Invoke(ToItem(evt));
    }

    // Pas d'indicateur de saisie pour les salons dans la façade.
    public Task NotifyTypingAsync(bool isTyping) => Task.CompletedTask;

    private void OnMessagesAdded(GroupId groupId, ChannelId channelId, IReadOnlyList<ChatEvent> events)
    {
        if (groupId != _group.GroupId || channelId != _channel.ChannelId) return;
        foreach (ChatEvent evt in events) MessageAdded?.Invoke(ToItem(evt));
    }

    private ChatMessageItem ToItem(ChatEvent evt) => new()
    {
        Id = evt.EventIdHex,
        AuthorName = _chat.GetAuthorName(_group, evt),
        Content = FacadeGroupChatService.GetText(evt),
        SentAt = DateTimeOffset.FromUnixTimeMilliseconds((long)evt.TimestampMs),
        IsOutgoing = evt.GetAuthorId() == _selfId,
        AuthorIdValue = evt.GetAuthorId().Value,
        StatusText = string.Empty,
    };

    public void Dispose() => _chat.MessagesAdded -= OnMessagesAdded;
}
