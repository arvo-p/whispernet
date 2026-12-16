using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Whispernet.App.Messaging;

namespace Whispernet.Client.Wpf.amis;

public class FriendItem
{
    public string DisplayName { get; set; } = "";
    public string Status { get; set; } = "";
    public Whispernet.Core.AuthorId AuthorId { get; set; }
}

public partial class FriendsPanel : UserControl
{
    private readonly ObservableCollection<FriendItem> _friends = new();
    private WhispernetClientFacade? _facade;

    public FriendsPanel()
    {
        InitializeComponent();
        FriendsListBox.ItemsSource = _friends;
    }

    public void Initialize(WhispernetClientFacade facade)
    {
        _facade = facade;
        Refresh();
    }

    // Recharge la liste depuis les vrais pairs de confiance (facade.TrustedPeers)
    public void Refresh()
    {
        if (_facade is null) return;

        _friends.Clear();
        // TODO : parcourir facade.TrustedPeers pour ajouter chaque pair accepté
        // dans _friends (DisplayName = nom du pair, Status = "Ami").
        // La méthode exacte de lecture de ITrustedPeerDirectory n'est pas
        // détaillée dans le manuel : à compléter avec l'API de la classe.
    }

    private async void OnAddFriendClick(object sender, RoutedEventArgs e)
    {
        if (_facade is null)
        {
            MessageBox.Show("Session non initialisée.");
            return;
        }

        var win = new AddFriendWindow(_facade) { Owner = Window.GetWindow(this) };
        if (win.ShowDialog() == true)
        {
            Refresh();
        }
    }
}