using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Whispernet.Client.Wpf.Conversations;

/// <summary>Message affiché dans la colonne de chat.</summary>
public sealed class ChatMessageItem : INotifyPropertyChanged
{
    private string _statusText = string.Empty;

    /// <summary>Identifiant unique (UUID du DM ou id hex de l'événement de salon).</summary>
    public required string Id { get; init; }
    public required string AuthorName { get; init; }
    public required string Content { get; init; }
    public required DateTimeOffset SentAt { get; init; }
    public required bool IsOutgoing { get; init; }

    /// <summary>AuthorId de l'auteur (sert à générer son avatar Jdenticon).</summary>
    public string AuthorIdValue { get; init; } = string.Empty;

    public System.Windows.Media.ImageSource? Avatar => Views.AvatarImages.ForUser(AuthorIdValue);

    public string TimeText => SentAt.ToLocalTime().ToString("dd/MM HH:mm");

    public string StatusText
    {
        get => _statusText;
        set { if (_statusText != value) { _statusText = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
