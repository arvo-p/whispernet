using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Whispernet.App.Messaging;
using Whispernet.Client.Wpf.Conversations;
using Whispernet.Client.Wpf.Services;
using Whispernet.Core;

namespace Whispernet.Client.Wpf;

/// <summary>
/// Fenêtre principale en 4 colonnes : groupes | salons | chat | membres.
/// Le bouton « Pairs de confiance » (colonne 1) réutilise les mêmes colonnes pour les messages directs :
/// pairs et demandes | conversation directe | participants.
/// Chaque colonne est un UserControl (dossier Views) ; la fenêtre ne fait que les relier.
/// </summary>
public partial class MainWindow : Window
{
    private readonly WhispernetClientFacade _facade;
    private readonly AccountSession _session;
    private readonly FacadeTrustedPeerService _trustedPeers;
    private readonly FacadeDirectMessageService _directMessages;
    private readonly FacadeGroupChatService _groupChat;
    private readonly ObservableCollection<string> _activityLogs = new();
    private readonly HashSet<AuthorId> _knownIncomingRequests = new();
    private readonly DispatcherTimer _presenceTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private AuthorId? _openDirectPeer;
    private (GroupId Group, ChannelId Channel)? _openChannel;

    public MainWindow(WhispernetClientFacade facade, AccountSession session)
    {
        _facade = facade;
        _session = session;

        InitializeComponent();

        Title = $"Whispernet : {session.Profile.Username}";
        WelcomeTitleText.Text = $"Bienvenue, {session.Profile.Username}";

        // Services (interfaces dans le dossier Services)
        _trustedPeers = new FacadeTrustedPeerService(facade);
        _directMessages = new FacadeDirectMessageService(facade, session, WhispernetPaths.GetDataDirectory());
        _groupChat = new FacadeGroupChatService(
            facade, ((App)Application.Current).ChatEvents, session, WhispernetPaths.GetDataDirectory());

        // Initialisation des colonnes
        GroupsColumn.Initialize(facade);
        ChannelsColumn.Initialize(facade, _trustedPeers);
        MembersColumn.Initialize(session, _trustedPeers, _directMessages);
        ChatColumn.SetActivitySource(_activityLogs);
        ChatColumn.SetComposerBlocked(facade.IsComposerBlocked, facade.ActiveHashcashDifficultyBits);

        // Câblage : groupe -> salons + membres ; salon -> chat
        GroupsColumn.GroupSelected += OnGroupSelected;
        ChannelsColumn.ChannelSelected += OnChannelSelected;

        // Câblage : pairs de confiance -> liste des pairs ; pair -> conversation directe + participants
        GroupsColumn.TrustedPeersSelected += OnTrustedPeersSelected;
        ChannelsColumn.TrustedPeerSelected += OnTrustedPeerSelected;

        // Retours utilisateur et journal
        GroupsColumn.FeedbackRequested += SetFeedback;
        GroupsColumn.LogRequested += AddLog;
        ChannelsColumn.FeedbackRequested += SetFeedback;
        ChannelsColumn.LogRequested += AddLog;
        MembersColumn.FeedbackRequested += SetFeedback;
        MembersColumn.LogRequested += AddLog;
        ChatColumn.FeedbackRequested += SetFeedback;

        // Événements réseau
        _facade.StatusChanged += OnFacadeStatusChanged;
        _facade.NotificationRaised += OnFacadeNotificationRaised;
        _facade.ComposerBlockChanged += OnComposerBlockChanged;
        _trustedPeers.Changed += OnTrustedPeersChanged;
        _directMessages.MessageReceived += OnDirectMessageReceived;
        _groupChat.HeadMessageReceived += OnGroupHeadMessageReceived;

        _presenceTimer.Tick += (_, _) => MembersColumn.Refresh();
        _presenceTimer.Start();

        // Demandes déjà en attente à l'ouverture : pastille, sans notification.
        foreach (TrustedPeerEntry request in _trustedPeers.GetIncomingRequests())
            _knownIncomingRequests.Add(request.PeerAuthorId);
        GroupsColumn.SetPendingRequestCount(_knownIncomingRequests.Count);

        AddLog("Session ouverte avec succès.");
        if (!_groupChat.IsAvailable) AddLog("Réseau non démarré : messages de salon et directs indisponibles.");
        Loaded += OnWindowLoaded;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        await GroupsColumn.RefreshAsync();
    }

    // ------------------------------------------------------------------ navigation

    private void OnGroupSelected(GroupGovernanceState? group)
    {
        _openDirectPeer = null;
        if (group is null) _openChannel = null;
        ChannelsColumn.SetGroup(group);
        MembersColumn.SetGroup(group);
    }

    private void OnChannelSelected(GroupGovernanceState? group, GroupChannel? channel)
    {
        if (group is null || channel is null)
        {
            _openChannel = null;
            ChatColumn.SetConversation(null);
            return;
        }

        _openChannel = (group.GroupId, channel.ChannelId);
        ChatColumn.SetConversation(new ChannelConversation(group, channel, _groupChat, _session.Profile.AuthorId));
    }

    private void OnTrustedPeersSelected()
    {
        ChannelsColumn.ShowTrustedPeers();
    }

    private void OnTrustedPeerSelected(TrustedPeerEntry? peer)
    {
        _openDirectPeer = peer?.PeerAuthorId;
        _openChannel = null;
        ChatColumn.SetConversation(peer is null
            ? null
            : new DirectConversation(peer, _directMessages, _session.Profile.Username));
        MembersColumn.SetDirectPeer(peer);
    }

    // ------------------------------------------------------------------ notifications (manuel, section 5)

    private void OnTrustedPeersChanged()
    {
        IReadOnlyList<TrustedPeerEntry> incoming = _trustedPeers.GetIncomingRequests();
        foreach (TrustedPeerEntry request in incoming)
        {
            if (_knownIncomingRequests.Add(request.PeerAuthorId))
                _facade.NotifyTrustedPeerRequest(request.PeerAuthorId, request.DisplayName);
        }
        _knownIncomingRequests.IntersectWith(incoming.Select(r => r.PeerAuthorId));
        GroupsColumn.SetPendingRequestCount(incoming.Count);
    }

    private async void OnDirectMessageReceived(DirectMessageRecord message)
    {
        if (message.IsOutgoing) return;

        // Pas de notification si la conversation est ouverte et la fenêtre au premier plan.
        if (_openDirectPeer == message.PeerAuthorId && IsActive) return;

        try
        {
            // On ignore l'ancien historique qui arrive lors d'une resynchronisation.
            IReadOnlyList<DirectMessageRecord> thread = await _directMessages.LoadThreadAsync(message.PeerAuthorId);
            var before = thread.Where(m => m.MessageUuid != message.MessageUuid).ToList();
            if (!NotificationEvaluator.IsHeadDirectMessage(before, message)) return;

            string sender = _trustedPeers.GetAcceptedPeers()
                .FirstOrDefault(p => p.PeerAuthorId == message.PeerAuthorId)?.DisplayName
                ?? $"{message.PeerAuthorId.Value[..Math.Min(10, message.PeerAuthorId.Value.Length)]}…";
            string preview = message.Content.Length > 80 ? message.Content[..80] + "…" : message.Content;
            _facade.NotifyNewMessage(sender, preview, dmPeerId: message.PeerAuthorId);
        }
        catch (Exception ex)
        {
            AddLog($"Notification de message impossible : {ex.Message}");
        }
    }

    private void OnGroupHeadMessageReceived(GroupId groupId, ChannelId channelId, ChatEvent evt)
    {
        // Pas de notification si le salon est ouvert et la fenêtre au premier plan.
        if (_openChannel == (groupId, channelId) && IsActive) return;

        GroupGovernanceState? group = GroupsColumn.Groups.FirstOrDefault(g => g.State.GroupId == groupId)?.State;
        string sender = group is null ? "Nouveau message" : _groupChat.GetAuthorName(group, evt);
        string text = FacadeGroupChatService.GetText(evt);
        string preview = text.Length > 80 ? text[..80] + "…" : text;
        _facade.NotifyNewMessage(sender, preview, groupId: groupId.Value, channelId: channelId.Value);
    }

    private void OnFacadeNotificationRaised(WhispernetNotification notification)
    {
        Dispatcher.BeginInvoke(() =>
        {
            AddLog($"🔔 {notification.Title} : {notification.Body}");
            SetFeedback($"{notification.Title} : {notification.Body}", isError: false);
        });
    }

    // ------------------------------------------------------------------ Hashcash (manuel, section 6)

    private void OnComposerBlockChanged(bool blocked, int? difficultyBits)
    {
        Dispatcher.BeginInvoke(() => ChatColumn.SetComposerBlocked(blocked, difficultyBits));
    }

    // ------------------------------------------------------------------ barre du haut

    private void OnCopyAuthorIdClick(object sender, RoutedEventArgs e)
    {
        var authorId = _session.Profile.AuthorId.ToString();
        Clipboard.SetText(authorId);
        AddLog("Identifiant public copié dans le presse-papiers.");
        SetFeedback($"Identifiant copié : {authorId}", isError: false);
    }

    private void OnLockAndCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnFacadeStatusChanged(string status)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = status;
            AddLog(status);
            // Si le runtime a été (re)démarré, on se rebranche sur le nouveau service de DM.
            _directMessages.AttachToRuntime();
            _groupChat.AttachToRuntime();
        });
    }

    private void AddLog(string message)
    {
        _activityLogs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {message}");
    }

    private void SetFeedback(string message, bool isError)
    {
        FeedbackText.Foreground = isError
            ? (Brush)FindResource("ErrorBrush")
            : new SolidColorBrush(Color.FromRgb(43, 138, 62));
        FeedbackText.Text = message;
    }

    protected override void OnClosed(EventArgs e)
    {
        _presenceTimer.Stop();
        _facade.StatusChanged -= OnFacadeStatusChanged;
        _facade.NotificationRaised -= OnFacadeNotificationRaised;
        _facade.ComposerBlockChanged -= OnComposerBlockChanged;
        _trustedPeers.Changed -= OnTrustedPeersChanged;
        _directMessages.MessageReceived -= OnDirectMessageReceived;
        _groupChat.HeadMessageReceived -= OnGroupHeadMessageReceived;

        ChatColumn.SetConversation(null);
        _directMessages.Dispose();
        _groupChat.Dispose();
        _trustedPeers.Dispose();

        // On arrête le réseau et on verrouille le compte en quittant.
        _facade.StopMeshRuntime();
        _facade.LockAccount();
        _session.Dispose();
        base.OnClosed(e);
    }
}
