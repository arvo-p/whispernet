using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf;

public partial class MainWindow : Window
{
    private readonly WhispernetClientFacade _facade;
    private readonly AccountSession _session;
    private readonly ObservableCollection<string> _activityLogs = new();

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
        ActivityLogListBox.ItemsSource = _activityLogs;

        _facade.StatusChanged += OnFacadeStatusChanged;
        _facade.NotificationRaised += OnFacadeNotificationRaised;

        AddLog("Session ouverte avec succès.");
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

    private void OnGroupDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (GroupsList.SelectedItem is GroupGovernanceState group)
        {
            _facade.MeshService?.RegisterGroup(group);
            new GroupChatWindow(_chat, group, _session.Profile.AuthorId) { Owner = this }.Show();
        }
    }

    private async Task RefreshGroupsAsync()
    {
        try
        {
            var groups = await _facade.LoadSavedGroupsAsync();
            GroupsList.ItemsSource = groups;
            GroupsCountText.Text = groups.Count == 0
                ? "Aucun groupe enregistré dans votre coffre local."
                : $"{groups.Count} groupe(s) enregistré(s) dans votre coffre local.";
        }
        catch (Exception ex)
        {
            SetFeedback($"Impossible de charger les groupes : {ex.Message}", isError: true);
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

        try
        {
            await _facade.CreateGroupAsync(title);
            NewGroupTitleBox.Clear();
            AddLog($"Groupe « {title} » créé et signé.");
            SetFeedback($"Groupe « {title} » créé avec succès.", isError: false);
            await RefreshGroupsAsync();
        }
        catch (Exception ex)
        {
            SetFeedback($"Erreur lors de la création du groupe : {ex.Message}", isError: true);
        }
    }

    private async void OnJoinGroupClick(object sender, RoutedEventArgs e)
    {
        var link = InviteLinkBox.Text.Trim();
        if (!link.StartsWith("whispernet://invite/", StringComparison.OrdinalIgnoreCase))
        {
            SetFeedback("Collez un lien valide commençant par whispernet://invite/", isError: true);
            return;
        }

        try
        {
            await _facade.JoinGroupByLinkAsync(link);
            AddLog("Demande d'adhésion au groupe envoyée.");
            SetFeedback("Demande d'adhésion envoyée au pair bootstrap.", isError: false);
            InviteLinkBox.Clear();
            await RefreshGroupsAsync();
        }
        catch (Exception ex)
        {
            SetFeedback($"Erreur lors de la demande d'adhésion : {ex.Message}", isError: true);
        }
    }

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
        Dispatcher.Invoke(() =>
        {
            StatusText.Text = status;
            AddLog(status);
        });
    }

    private void OnFacadeNotificationRaised(WhispernetNotification notification)
    {
        Dispatcher.Invoke(() => AddLog("Nouvelle notification réseau reçue."));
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

        // On arrête le réseau et on verrouille le compte en quittant.
        _chat.Dispose();
        _facade.StopMeshRuntime();
        _facade.LockAccount();
        _session.Dispose();
        base.OnClosed(e);
    }
}