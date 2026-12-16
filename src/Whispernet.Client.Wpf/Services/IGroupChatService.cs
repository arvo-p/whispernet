using Whispernet.Core;

namespace Whispernet.Client.Wpf.Services;

/// <summary>
/// Messages de salon de groupe (manuel, section 3 : SendChannelMessageAsync + DAG causal).
/// Garde un ChatRoomDagState par salon, l'historique dans SQLite et se synchronise avec les pairs.
/// Les événements sont levés sur le thread de l'interface.
/// </summary>
public interface IGroupChatService
{
    /// <summary>Faux tant que le runtime réseau (GroupMeshService) n'est pas démarré.</summary>
    bool IsAvailable { get; }

    /// <summary>Nouveaux messages ajoutés à un salon (reçus du réseau).</summary>
    event Action<GroupId, ChannelId, IReadOnlyList<ChatEvent>>? MessagesAdded;

    /// <summary>
    /// Un nouveau message d'un autre membre est arrivé en tête de l'historique
    /// (NotificationEvaluator.IsHeadMessageInsertion) : à notifier.
    /// </summary>
    event Action<GroupId, ChannelId, ChatEvent>? HeadMessageReceived;

    /// <summary>Ouvre un salon : charge l'historique local et demande les messages manquants aux pairs.</summary>
    Task<IReadOnlyList<ChatEvent>> OpenChannelAsync(GroupGovernanceState group, ChannelId channelId, CancellationToken ct = default);

    /// <summary>Signe, ajoute au DAG, diffuse et enregistre un message.</summary>
    Task<ChatEvent> SendAsync(GroupGovernanceState group, ChannelId channelId, string text, CancellationToken ct = default);

    /// <summary>Nom affiché de l'auteur d'un message (nom connu dans le groupe, sinon id raccourci).</summary>
    string GetAuthorName(GroupGovernanceState group, ChatEvent evt);
}
