using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf;

public partial class MainWindow : Window
{
    private readonly WhispernetClientFacade _facade;
    private readonly AccountSession _session;

    // État externe des groupes (GroupGovernanceState) conservé au niveau de la fenêtre
    // pour toutes les vérifications (modération, invitations, manifeste, état Hot/Cold).
    private readonly List<GroupGovernanceState> _groups = new();
    private GroupGovernanceState? _selectedGroup;

    private readonly ObservableCollection<GroupListItem> _groupItems = new();
    private readonly ObservableCollection<string> _activityLogs = new();
    private readonly Dictionary<GroupId, string> _knownTitles = new();

    private readonly GroupChatStore _chat;

    public MainWindow(WhispernetClientFacade facade, AccountSession session)
    {
        _facade = facade;
        _session = session;

        InitializeComponent();

        var app = (App)Application.Current;
        _chat = new GroupChatStore(facade, app.ChatEvents);

        Title = $"Whispernet : {session.Profile.Username}";
        WelcomeTitleText.Text = $"Bienvenue, {session.Profile.Username}";
        SavedGroupsListBox.ItemsSource = _groupItems;
        ActivityLogListBox.ItemsSource = _activityLogs;

        _facade.StatusChanged += OnFacadeStatusChanged;
        _facade.NotificationRaised += OnFacadeNotificationRaised;
        _facade.ComposerBlockChanged += OnComposerBlockChanged;
        _facade.GroupStateChanged += OnGroupStateChanged;

        UpdateRuntimeIndicator();
        AddLog("Session déverrouillée avec succès.");
        Loaded += OnWindowLoaded;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _chat.InitializeAsync();
        }
        catch (Exception ex)
        {
            SetFeedback($"Historique indisponible : {ex.Message}", isError: true);
        }
        await RefreshGroupsAsync();
    }

<<<<<<< HEAD
    private void OnGroupDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (GroupsList.SelectedItem is GroupGovernanceState group)
        {
            _facade.MeshService?.RegisterGroup(group);
            new GroupChatWindow(_chat, group, _session.Profile.AuthorId) { Owner = this }.Show();
=======
    private async void OnRefreshGroupsClick(object sender, RoutedEventArgs e)
    {
        await RefreshGroupsAsync();
        SetFeedback("Liste des groupes actualisée depuis le coffre.", isError: false);
    }

    private void UpdateRuntimeIndicator()
    {
        if (_facade.IsMeshOnline)
        {
            RuntimeDot.Fill = new SolidColorBrush(Color.FromRgb(43, 138, 62));
            StatusText.Text = _facade.IsDaemonConnected
                ? "En ligne — connecté via le démon whispernetd"
                : "En ligne — mode Iroh autonome";
        }
        else
        {
            RuntimeDot.Fill = new SolidColorBrush(Color.FromRgb(217, 119, 6));
            StatusText.Text = "Hors-ligne — coffre local actif";
>>>>>>> 7ad5353601507498a42bca75c292fd20c28d08dc
        }
    }

    private async Task RefreshGroupsAsync()
    {
        try
        {
<<<<<<< HEAD
            var groups = await _facade.LoadSavedGroupsAsync();
            GroupsList.ItemsSource = groups;
            GroupsCountText.Text = groups.Count == 0
=======
            var savedGroups = await _facade.LoadSavedGroupsAsync();
            _groups.Clear();
            _groups.AddRange(savedGroups);

            _groupItems.Clear();
            foreach (GroupGovernanceState gov in _groups)
            {
                var label = _knownTitles.TryGetValue(gov.GroupId, out var title)
                    ? title
                    : $"Groupe {gov.GroupId}";

                // Vérifications via l'objet gov (Section 3 & Section 7 du manuel)
                bool isModerator = _facade.IsCurrentUserModerator(gov);
                int channelsCount = gov.CurrentManifest.GetEffectiveChannels().Count;
                GroupActivityState activity = _facade.GetGroupState(gov.GroupId);

                var roleLabel = isModerator ? "Modérateur" : "Membre";
                _groupItems.Add(new GroupListItem(
                    gov,
                    $"{label}  •  {channelsCount} salon(s)  •  {roleLabel}  [{activity}]"));
            }

            GroupsCountText.Text = _groups.Count == 0
>>>>>>> 7ad5353601507498a42bca75c292fd20c28d08dc
                ? "Aucun groupe enregistré dans votre coffre local."
                : $"{_groups.Count} groupe(s) enregistré(s) dans votre coffre local.";

            if (_selectedGroup is not null)
            {
                var match = _groupItems.FirstOrDefault(i => i.Gov.GroupId.Equals(_selectedGroup.GroupId));
                SavedGroupsListBox.SelectedItem = match;
            }

            CopyGroupInviteButton.IsEnabled = _selectedGroup is not null;
        }
        catch (Exception ex)
        {
            SetFeedback($"Impossible de charger les groupes : {ex.Message}", isError: true);
        }
    }

    private async void OnSelectedGroupChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SavedGroupsListBox.SelectedItem is not GroupListItem selected)
        {
            _selectedGroup = null;
            CopyGroupInviteButton.IsEnabled = false;
            return;
        }

        _selectedGroup = selected.Gov;
        CopyGroupInviteButton.IsEnabled = true;

        try
        {
            await _facade.SetGroupHotAsync(_selectedGroup.GroupId);
        }
        catch (Exception ex)
        {
            AddLog($"Activation Hot ignorée : {ex.Message}");
        }
    }

    private async void OnCreateGroupClick(object sender, RoutedEventArgs e)
    {
        var title = NewGroupTitleBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            SetFeedback("Saisissez un nom de groupe avant de valider.", isError: true);
            return;
        }

        var password = NewGroupPasswordBox.Password;

        try
        {
            // gov est conservé dans _groups et _selectedGroup (champ de classe)
            GroupGovernanceState gov = await _facade.CreateGroupAsync(
                title,
                joinPassword: string.IsNullOrWhiteSpace(password) ? null : password,
                initialChannels: new[] { "general" });

            _knownTitles[gov.GroupId] = title;
            _groups.Add(gov);
            _selectedGroup = gov;

            NewGroupTitleBox.Clear();
            NewGroupPasswordBox.Clear();

            bool isMod = _facade.IsCurrentUserModerator(gov);
            AddLog($"Groupe « {title} » créé (Modérateur : {isMod}).");
            SetFeedback($"Groupe « {title} » créé et enregistré.", isError: false);
            await RefreshGroupsAsync();
        }
        catch (Exception ex)
        {
            SetFeedback($"Erreur lors de la création du groupe : {ex.Message}", isError: true);
        }
    }

    private void OnCopySelectedGroupInviteClick(object sender, RoutedEventArgs e)
    {
        if (_selectedGroup is null)
        {
            SetFeedback("Sélectionnez un groupe dans la liste.", isError: true);
            return;
        }

        try
        {
            // Vérification et génération du lien à partir du champ _selectedGroup (gov)
            bool canPreApprove = _facade.IsCurrentUserModerator(_selectedGroup);
            string inviteLink = _facade.CreateInviteLink(_selectedGroup, preApprove: canPreApprove);

            Clipboard.SetText(inviteLink);
            AddLog($"Lien d'invitation copié (pré-approuvé : {canPreApprove}).");
            SetFeedback("Lien d'invitation du groupe copié dans le presse-papiers.", isError: false);
        }
        catch (Exception ex)
        {
            SetFeedback($"Impossible de générer le lien d'invitation : {ex.Message}", isError: true);
        }
    }

    private async void OnJoinGroupClick(object sender, RoutedEventArgs e)
    {
        var inviteLink = JoinInviteLinkBox.Text.Trim();
        if (!inviteLink.StartsWith("whispernet://invite/", StringComparison.OrdinalIgnoreCase))
        {
            SetFeedback("Collez un lien valide commençant par whispernet://invite/", isError: true);
            return;
        }

        var joinPassword = JoinGroupPasswordBox.Password;

        try
        {
            // Rejoindre un groupe via JoinGroupByLinkAsync (Section 3 du manuel)
            await _facade.JoinGroupByLinkAsync(
                inviteLink,
                joinPassword: string.IsNullOrWhiteSpace(joinPassword) ? null : joinPassword);

            AddLog("Demande d'adhésion envoyée au pair bootstrap.");
            SetFeedback("Demande d'adhésion envoyée. Cliquez sur Actualiser une fois accepté.", isError: false);
            JoinInviteLinkBox.Clear();
            JoinGroupPasswordBox.Clear();
            await RefreshGroupsAsync();
        }
        catch (Exception ex)
        {
            SetFeedback($"Erreur lors de la demande d'adhésion : {ex.Message}", isError: true);
        }
    }

    private async void OnAddTrustedPeerClick(object sender, RoutedEventArgs e)
    {
        var link = TrustedPeerLinkBox.Text.Trim();
        if (!link.StartsWith("whispernet://trustedpeer/", StringComparison.OrdinalIgnoreCase))
        {
            SetFeedback("Collez un lien commençant par whispernet://trustedpeer/", isError: true);
            return;
        }

        try
        {
            await _facade.SendTrustedPeerRequestByLinkAsync(link);
            AddLog("Demande de pair de confiance envoyée.");
            SetFeedback("Demande de confiance signée envoyée.", isError: false);
            TrustedPeerLinkBox.Clear();
        }
        catch (Exception ex)
        {
            SetFeedback($"Erreur lors de l'ajout du pair : {ex.Message}", isError: true);
        }
    }

    private void OnCopyTrustedPeerLinkClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var trustLink = _facade.CreateTrustedPeerLink();
            Clipboard.SetText(trustLink);
            AddLog("Lien whispernet://trustedpeer/... copié.");
            SetFeedback("Votre lien de confiance a été copié.", isError: false);
        }
        catch (Exception ex)
        {
            SetFeedback($"Impossible de générer le lien de confiance : {ex.Message}", isError: true);
        }
    }

    private void OnLockAndCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnFacadeStatusChanged(string status)
    {
        Dispatcher.Invoke(() =>
        {
            UpdateRuntimeIndicator();
            AddLog(status);
        });
    }

    private void OnFacadeNotificationRaised(WhispernetNotification notification)
    {
        Dispatcher.Invoke(() => AddLog($"{notification.Title} : {notification.Body}"));
    }

    private void OnComposerBlockChanged(bool isBlocked, int? difficultyBits)
    {
        Dispatcher.Invoke(() =>
        {
            if (isBlocked)
            {
                AddLog($"Anti-spam Hashcash actif ({difficultyBits} bits)...");
            }
        });
    }

    private void OnGroupStateChanged(GroupId groupId, GroupActivityState state)
    {
        Dispatcher.Invoke(async () =>
        {
            AddLog($"Groupe {groupId} passé en mode {state}.");
            await RefreshGroupsAsync();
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
        _facade.StatusChanged -= OnFacadeStatusChanged;
        _facade.NotificationRaised -= OnFacadeNotificationRaised;
        _facade.ComposerBlockChanged -= OnComposerBlockChanged;
        _facade.GroupStateChanged -= OnGroupStateChanged;

<<<<<<< HEAD
        // On arrête le réseau et on verrouille le compte en quittant.
        _chat.Dispose();
=======
>>>>>>> 7ad5353601507498a42bca75c292fd20c28d08dc
        _facade.StopMeshRuntime();
        _facade.LockAccount();
        _session.Dispose();
        base.OnClosed(e);
    }

    private sealed record GroupListItem(GroupGovernanceState Gov, string Summary);
}