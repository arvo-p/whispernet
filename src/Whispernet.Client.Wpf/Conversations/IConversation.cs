namespace Whispernet.Client.Wpf.Conversations;

/// <summary>
/// Ce que la colonne de chat affiche : un salon de groupe ou une conversation directe avec un pair.
/// La même ChatColumn sert pour les deux.
/// </summary>
public interface IConversation : IDisposable
{
    string Title { get; }
    string Subtitle { get; }

    /// <summary>Faux si l'envoi n'est pas possible (réseau arrêté, membre réduit au silence...).</summary>
    bool CanSend { get; }

    /// <summary>Pourquoi l'envoi est impossible (affiché sous la zone de saisie), null si CanSend.</summary>
    string? DisabledReason { get; }

    /// <summary>Message affiché quand le fil est vide.</summary>
    string? PlaceholderText { get; }

    /// <summary>Nouveau message (reçu ou envoyé) à ajouter en bas du fil.</summary>
    event Action<ChatMessageItem>? MessageAdded;

    /// <summary>Le statut de livraison d'un message a changé.</summary>
    event Action<string, string>? MessageStatusChanged;

    /// <summary>Texte « X est en train d'écrire… », ou null.</summary>
    event Action<string?>? TypingTextChanged;

    Task<IReadOnlyList<ChatMessageItem>> LoadMessagesAsync(CancellationToken ct = default);
    Task SendAsync(string text, CancellationToken ct = default);
    Task NotifyTypingAsync(bool isTyping);
}
