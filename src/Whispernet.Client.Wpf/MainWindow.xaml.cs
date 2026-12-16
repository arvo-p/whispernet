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
    private readonly FacadeGroupAdminService _groupAdmin;
    private readonly MeshRuntimeWiring _wiring;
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

        // Câblage réseau manquant dans la façade : réception des paquets, synchro des groupes, pairs de confiance.
        var app = (App)Application.Current;
        _wiring = new MeshRuntimeWiring(facade, app.Accounts, app.Governance, app.TrustedPeerService, session);
        _wiring.LogEmitted += AddLog;
        _wiring.GroupUpdated += OnGroupUpdatedFromNetwork;

        // Services (interfaces dans le dossier Services)
        _trustedPeers = new FacadeTrustedPeerService(facade);
        _directMessages = new FacadeDirectMessageService(facade, session, WhispernetPaths.GetDataDirectory());
        _groupAdmin = new FacadeGroupAdminService(facade, ((App)Application.Current).Governance, session);
        _groupChat = new FacadeGroupChatService(
            facade, ((App)Application.Current).ChatEvents, session, WhispernetPaths.GetDataDirectory());

        // Initialisation des colonnes
        GroupsColumn.Initialize(facade, session, _groupAdmin, _wiring);
        ChannelsColumn.Initialize(facade, _trustedPeers);
        MembersColumn.Initialize(session, _trustedPeers, _directMessages, _groupAdmin);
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

        // Administration des groupes : suivi des groupes, demandes d'adhésion, changements de membres
        GroupsColumn.GroupsLoaded += _groupAdmin.TrackGroups;
        MembersColumn.MembershipChanged += OnMembershipChanged;
        _groupAdmin.JoinRequestReceived += OnJoinRequestReceived;
        _groupAdmin.MemberAutoAdmitted += OnMemberAutoAdmitted;
        _groupAdmin.LogEmitted += AddLog;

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
        _wiring.AttachToRuntime();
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
            : new DirectConversation(peer, _directMessages, _session.Profile.Username, _session.Profile.AuthorId));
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

    private async void OnGroupUpdatedFromNetwork(GroupId groupId, bool joined)
    {
        if (joined)
        {
            // On vient d'être admis : le groupe apparaît et s'ouvre.
            await GroupsColumn.RefreshAsync(groupId);
            GroupGovernanceState? group = GroupsColumn.SelectedGroup;
            if (group is not null)
                SetFeedback($"Vous avez été admis dans « {group.CurrentManifest.Title} ».", isError: false);
        }
        else if (GroupsColumn.SelectedGroup?.GroupId == groupId)
        {
            await GroupsColumn.RefreshAsync(groupId); // membres / salons mis à jour
        }
    }

    private async void OnMembershipChanged(GroupId groupId)
    {
        // Les membres ont changé (admission, modérateur) : on recharge depuis le coffre.
        if (GroupsColumn.SelectedGroup?.GroupId == groupId) await GroupsColumn.RefreshAsync(groupId);
    }

    private void OnJoinRequestReceived(GroupGovernanceState group, JoinApprovalRequest request)
    {
        _facade.NotifyGroupJoinRequest(group.GroupId, group.CurrentManifest.Title,
            request.RequesterAuthorId, request.RequesterUsername);
    }

    private async void OnMemberAutoAdmitted(GroupGovernanceState group, JoinApprovalRequest request)
    {
        AddLog($"{request.RequesterUsername} a rejoint « {group.CurrentManifest.Title} » (invitation pré-approuvée).");
        if (GroupsColumn.SelectedGroup?.GroupId == group.GroupId) await GroupsColumn.RefreshAsync(group.GroupId);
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
            _wiring.AttachToRuntime();
            _groupAdmin.AttachToRuntime();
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
        _groupAdmin.JoinRequestReceived -= OnJoinRequestReceived;
        _groupAdmin.MemberAutoAdmitted -= OnMemberAutoAdmitted;
        _groupAdmin.LogEmitted -= AddLog;

        ChatColumn.SetConversation(null);
        _directMessages.Dispose();
        _groupChat.Dispose();
        _groupAdmin.Dispose();
        _wiring.GroupUpdated -= OnGroupUpdatedFromNetwork;
        _wiring.LogEmitted -= AddLog;
        _wiring.Dispose();
        _trustedPeers.Dispose();

        // On arrête le réseau et on verrouille le compte en quittant.
        _facade.StopMeshRuntime();
        _facade.LockAccount();
        _session.Dispose();
        base.OnClosed(e);
    }
}
