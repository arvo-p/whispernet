using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Whispernet.App.Messaging;
using Whispernet.Client.Wpf.Services;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Views;

/// <summary>
/// Colonne 2.
/// Mode groupe : salons du groupe sélectionné, lus depuis le manifeste signé.
/// Mode pairs de confiance : demandes reçues / envoyées, conversations directes, lien de confiance,
/// ajout par lien et restriction des DM.
/// </summary>
public partial class ChannelsColumn : UserControl
{
    private WhispernetClientFacade? _facade;
    private ITrustedPeerService? _trustedPeers;
    private GroupGovernanceState? _group;
    private bool _isPeersMode;
    private bool _suppressPeerSelection;

    public GroupChannel? SelectedChannel => ChannelsList.SelectedItem as GroupChannel;
    public TrustedPeerEntry? SelectedPeer => PeersList.SelectedItem as TrustedPeerEntry;

    /// <summary>Salon sélectionné (le groupe et/ou le salon peuvent être null).</summary>
    public event Action<GroupGovernanceState?, GroupChannel?>? ChannelSelected;

    /// <summary>Pair de confiance sélectionné pour une conversation directe (null si aucun).</summary>
    public event Action<TrustedPeerEntry?>? TrustedPeerSelected;

    public event Action<string, bool>? FeedbackRequested;
    public event Action<string>? LogRequested;

    public ChannelsColumn()
    {
        InitializeComponent();
    }

    public void Initialize(WhispernetClientFacade facade, ITrustedPeerService trustedPeers)
    {
        _facade = facade;
        _trustedPeers = trustedPeers;
        _trustedPeers.Changed += OnTrustedPeersChanged;
    }

    // ------------------------------------------------------------------ mode groupe

    public void SetGroup(GroupGovernanceState? group) => SetGroup(group, null);

    private void SetGroup(GroupGovernanceState? group, ChannelId? selectChannel)
    {
        ShowPeersMode(false);

        ChannelId? previous = selectChannel ?? (group is not null && _group?.GroupId == group.GroupId
            ? SelectedChannel?.ChannelId
            : null);
        _group = group;

        if (group is null)
        {
            GroupTitleText.Text = "Aucun groupe sélectionné";
            GroupSubtitleText.Text = "Choisissez ou créez un groupe à gauche.";
            CopyInviteButton.IsEnabled = false;
            NewChannelBox.IsEnabled = CreateChannelButton.IsEnabled = false;
            ChannelsList.ItemsSource = null;
            ChannelSelected?.Invoke(null, null);
            return;
        }

        IReadOnlyList<GroupChannel> channels = group.CurrentManifest.GetEffectiveChannels();
        GroupTitleText.Text = group.CurrentManifest.Title;
        GroupSubtitleText.Text = channels.Count == 1 ? "1 salon" : $"{channels.Count} salons";
        CopyInviteButton.IsEnabled = true;
        NewChannelBox.IsEnabled = CreateChannelButton.IsEnabled = !group.CurrentManifest.IsTerminated;
        NewChannelBox.ToolTip = "Nom du salon (seul le propriétaire du groupe peut en créer)";

        ChannelsList.ItemsSource = channels;
        var target = channels.FirstOrDefault(c => c.ChannelId == previous) ?? channels.FirstOrDefault();
        ChannelsList.SelectedItem = target; // déclenche OnChannelsSelectionChanged
        if (target is null) ChannelSelected?.Invoke(group, null);
    }

    private void OnChannelsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isPeersMode && SelectedChannel is not null) ChannelSelected?.Invoke(_group, SelectedChannel);
    }

    private void OnCopyInviteClick(object sender, RoutedEventArgs e)
    {
        if (_facade is null || _group is null) return;

        try
        {
            string link = _facade.CreateInviteLink(_group);
            Clipboard.SetText(link);
            LogRequested?.Invoke($"Lien d'invitation du groupe « {_group.CurrentManifest.Title} » copié.");
            FeedbackRequested?.Invoke("Lien d'invitation copié dans le presse-papiers.", false);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Impossible de créer le lien d'invitation : {ex.Message}", true);
        }
    }

    private void OnNewChannelKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnCreateChannelClick(sender, e);
        }
    }

    private async void OnCreateChannelClick(object sender, RoutedEventArgs e)
    {
        if (_facade is null || _group is null) return;
        GroupGovernanceState group = _group;

        string name = NewChannelBox.Text.Trim().TrimStart('#').Trim();
        if (name.Length == 0)
        {
            FeedbackRequested?.Invoke("Saisissez un nom de salon.", true);
            return;
        }
        if (group.CurrentManifest.FindChannel(name) is not null)
        {
            FeedbackRequested?.Invoke($"Le salon #{name} existe déjà.", true);
            return;
        }

        CreateChannelButton.IsEnabled = false;
        try
        {
            string normalized = ChannelId.NormalizeName(name);
            var newChannel = new GroupChannel(ChannelId.FromGroupAndName(group.GroupId, normalized), normalized, DateTimeOffset.UtcNow);
            var channels = group.CurrentManifest.GetEffectiveChannels().Append(newChannel).ToList();

            GroupManifest updated = await _facade.UpdateGroupConfigAsync(group, newChannels: channels);
            NewChannelBox.Clear();
            LogRequested?.Invoke($"Salon {newChannel.DisplayName} créé dans « {updated.Title} ».");
            FeedbackRequested?.Invoke($"Salon {newChannel.DisplayName} créé.", false);

            if (ReferenceEquals(_group, group)) SetGroup(group, newChannel.ChannelId);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke(
                $"Impossible de créer le salon (seul le propriétaire du groupe le peut) : {ex.Message}", true);
        }
        finally
        {
            CreateChannelButton.IsEnabled = _group is not null;
        }
    }

    // ------------------------------------------------------------------ mode pairs de confiance

    /// <summary>Affiche les pairs de confiance ; sélectionne <paramref name="selectPeer"/> si donné.</summary>
    public void ShowTrustedPeers(AuthorId? selectPeer = null)
    {
        ShowPeersMode(true);
        RefreshPeers(selectPeer ?? SelectedPeer?.PeerAuthorId);
        TrustedPeerSelected?.Invoke(SelectedPeer);
    }

    private void ShowPeersMode(bool peers)
    {
        _isPeersMode = peers;
        GroupPanel.Visibility = peers ? Visibility.Collapsed : Visibility.Visible;
        PeersPanel.Visibility = peers ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnTrustedPeersChanged()
    {
        if (!_isPeersMode) return;
        AuthorId? before = SelectedPeer?.PeerAuthorId;
        RefreshPeers(before);
        // Le pair ouvert a été retiré : on vide la conversation.
        if (before is not null && SelectedPeer is null) TrustedPeerSelected?.Invoke(null);
    }

    private void RefreshPeers(AuthorId? selectPeer)
    {
        if (_trustedPeers is null) return;

        IReadOnlyList<TrustedPeerEntry> incoming = _trustedPeers.GetIncomingRequests();
        IReadOnlyList<TrustedPeerEntry> outgoing = _trustedPeers.GetOutgoingRequests();
        List<TrustedPeerEntry> accepted = _trustedPeers.GetAcceptedPeers()
            .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        IncomingList.ItemsSource = incoming;
        IncomingSection.Visibility = incoming.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        IncomingTitle.Text = $"DEMANDES REÇUES ({incoming.Count})";
        OutgoingList.ItemsSource = outgoing;
        OutgoingSection.Visibility = outgoing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _suppressPeerSelection = true;
        PeersList.ItemsSource = accepted;
        PeersList.SelectedItem = accepted.FirstOrDefault(p => p.PeerAuthorId == selectPeer);
        _suppressPeerSelection = false;

        NoPeersHint.Visibility = accepted.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PeersSubtitleText.Text = accepted.Count switch
        {
            0 => "Messages directs chiffrés de bout en bout.",
            1 => "1 pair de confiance",
            _ => $"{accepted.Count} pairs de confiance",
        };
        RestrictDmsCheck.IsChecked = _trustedPeers.RestrictDmsToTrustedPeers;
    }

    private void OnPeersSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isPeersMode && !_suppressPeerSelection) TrustedPeerSelected?.Invoke(SelectedPeer);
    }

    private void OnCopyTrustLinkClick(object sender, RoutedEventArgs e)
    {
        if (_trustedPeers is null) return;
        try
        {
            string link = _trustedPeers.CreateTrustedPeerLink();
            Clipboard.SetText(link);
            LogRequested?.Invoke("Lien de confiance copié dans le presse-papiers.");
            FeedbackRequested?.Invoke("Votre lien de confiance est copié : envoyez-le à la personne à ajouter.", false);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Impossible de créer le lien de confiance : {ex.Message}", true);
        }
    }

    private async void OnSendRequestByLinkClick(object sender, RoutedEventArgs e)
    {
        if (_trustedPeers is null) return;

        string link = TrustLinkBox.Text.Trim();
        if (!link.StartsWith("whispernet://trustedpeer/", StringComparison.OrdinalIgnoreCase))
        {
            FeedbackRequested?.Invoke("Collez un lien valide commençant par whispernet://trustedpeer/", true);
            return;
        }

        SendRequestButton.IsEnabled = false;
        try
        {
            TrustedPeerEntry entry = await _trustedPeers.SendRequestByLinkAsync(link);
            TrustLinkBox.Clear();
            LogRequested?.Invoke($"Demande de confiance envoyée à {entry.DisplayName}.");
            FeedbackRequested?.Invoke($"Demande envoyée à {entry.DisplayName}.", false);
            RefreshPeers(SelectedPeer?.PeerAuthorId);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Erreur lors de l'envoi de la demande : {ex.Message}", true);
        }
        finally
        {
            SendRequestButton.IsEnabled = true;
        }
    }

    private async void OnAcceptRequestClick(object sender, RoutedEventArgs e)
    {
        if (_trustedPeers is null || (sender as FrameworkElement)?.DataContext is not TrustedPeerEntry request) return;
        try
        {
            TrustedPeerEntry accepted = await _trustedPeers.AcceptRequestAsync(request.PeerAuthorId);
            LogRequested?.Invoke($"{accepted.DisplayName} est maintenant un pair de confiance.");
            FeedbackRequested?.Invoke($"Demande de {accepted.DisplayName} acceptée.", false);
            ShowTrustedPeers(accepted.PeerAuthorId); // ouvre directement la conversation
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Impossible d'accepter la demande : {ex.Message}", true);
        }
    }

    private async void OnRejectRequestClick(object sender, RoutedEventArgs e)
    {
        if (_trustedPeers is null || (sender as FrameworkElement)?.DataContext is not TrustedPeerEntry request) return;
        try
        {
            await _trustedPeers.RejectRequestAsync(request.PeerAuthorId);
            LogRequested?.Invoke($"Demande de {request.DisplayName} refusée.");
            FeedbackRequested?.Invoke($"Demande de {request.DisplayName} refusée.", false);
            RefreshPeers(SelectedPeer?.PeerAuthorId);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Impossible de refuser la demande : {ex.Message}", true);
        }
    }

    private async void OnRemovePeerClick(object sender, RoutedEventArgs e)
    {
        if (_trustedPeers is null || (sender as FrameworkElement)?.DataContext is not TrustedPeerEntry peer) return;

        MessageBoxResult answer = MessageBox.Show(
            Window.GetWindow(this)!,
            $"Retirer {peer.DisplayName} de vos pairs de confiance ?",
            "Whispernet", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            bool wasOpen = SelectedPeer?.PeerAuthorId == peer.PeerAuthorId;
            await _trustedPeers.RemoveAsync(peer.PeerAuthorId);
            LogRequested?.Invoke($"{peer.DisplayName} retiré des pairs de confiance.");
            FeedbackRequested?.Invoke($"{peer.DisplayName} a été retiré de vos pairs de confiance.", false);
            RefreshPeers(wasOpen ? null : SelectedPeer?.PeerAuthorId);
            if (wasOpen) TrustedPeerSelected?.Invoke(null);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Impossible de retirer ce pair : {ex.Message}", true);
        }
    }

    private async void OnRestrictDmsClick(object sender, RoutedEventArgs e)
    {
        if (_trustedPeers is null) return;
        bool restrict = RestrictDmsCheck.IsChecked == true;
        try
        {
            await _trustedPeers.SetRestrictDmsToTrustedPeersAsync(restrict);
            LogRequested?.Invoke(restrict
                ? "Messages directs limités aux pairs de confiance."
                : "Messages directs ouverts à tous les membres des groupes.");
        }
        catch (Exception ex)
        {
            RestrictDmsCheck.IsChecked = !restrict;
            FeedbackRequested?.Invoke($"Impossible de changer ce réglage : {ex.Message}", true);
        }
    }
}
