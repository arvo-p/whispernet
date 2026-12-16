using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Views;

/// <summary>
/// Colonne 1 : pastilles des groupes enregistrés dans le coffre local,
/// et bouton « + » pour créer un groupe ou en rejoindre un via un lien d'invitation.
/// </summary>
public partial class GroupsColumn : UserControl
{
    private WhispernetClientFacade? _facade;
    private bool _isRefreshing;
    private bool _isTrustedPeersMode;

    public ObservableCollection<GroupItem> Groups { get; } = new();

    /// <summary>Groupe sélectionné (null si aucun groupe).</summary>
    public GroupGovernanceState? SelectedGroup => (GroupsList.SelectedItem as GroupItem)?.State;

    public event Action<GroupGovernanceState?>? GroupSelected;

    /// <summary>L'utilisateur a cliqué sur le bouton « Pairs de confiance ».</summary>
    public event Action? TrustedPeersSelected;
    public event Action<string, bool>? FeedbackRequested;
    public event Action<string>? LogRequested;

    public GroupsColumn()
    {
        InitializeComponent();
        GroupsList.ItemsSource = Groups;
        SetTrustedPeersHighlight(false);
    }

    /// <summary>Affiche le nombre de demandes de confiance reçues sur le bouton.</summary>
    public void SetPendingRequestCount(int count)
    {
        RequestsBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RequestsBadgeText.Text = count > 99 ? "99+" : count.ToString();
    }

    /// <summary>Passe en mode « pairs de confiance » (aucun groupe sélectionné).</summary>
    public void SelectTrustedPeers()
    {
        _isTrustedPeersMode = true;
        SetTrustedPeersHighlight(true);
        _isRefreshing = true;
        GroupsList.SelectedItem = null;
        _isRefreshing = false;
        TrustedPeersSelected?.Invoke();
    }

    private void OnTrustedPeersClick(object sender, RoutedEventArgs e) => SelectTrustedPeers();

    private void SetTrustedPeersHighlight(bool on) =>
        TrustedPeersButton.Tag = on ? FindResource("AccentBrush") : Brushes.Transparent;

    public void Initialize(WhispernetClientFacade facade) => _facade = facade;

    /// <summary>Recharge les groupes depuis le coffre local et conserve (ou force) la sélection.</summary>
    public async Task RefreshAsync(GroupId? selectGroupId = null)
    {
        if (_facade is null) return;

        GroupId? wanted = selectGroupId ?? SelectedGroup?.GroupId;
        _isRefreshing = true;
        try
        {
            IReadOnlyList<GroupGovernanceState> groups = await _facade.LoadSavedGroupsAsync();

            Groups.Clear();
            foreach (GroupGovernanceState group in groups
                         .Where(g => !g.CurrentManifest.IsTerminated)
                         .OrderBy(g => g.CurrentManifest.Title, StringComparer.CurrentCultureIgnoreCase))
            {
                Groups.Add(GroupItem.From(group));
            }

            EmptyHint.Visibility = Groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (selectGroupId is not null) _isTrustedPeersMode = false;
            GroupsList.SelectedItem = _isTrustedPeersMode
                ? null
                : Groups.FirstOrDefault(i => i.State.GroupId == wanted) ?? Groups.FirstOrDefault();
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Impossible de charger les groupes : {ex.Message}", true);
        }
        finally
        {
            _isRefreshing = false;
        }

        // Les objets d'état sont rechargés : on notifie toujours, même si le même groupe reste sélectionné.
        if (_isTrustedPeersMode) TrustedPeersSelected?.Invoke();
        else
        {
            SetTrustedPeersHighlight(false);
            GroupSelected?.Invoke(SelectedGroup);
        }
    }

    private void OnGroupsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshing || SelectedGroup is null) return;
        _isTrustedPeersMode = false;
        SetTrustedPeersHighlight(false);
        GroupSelected?.Invoke(SelectedGroup);
    }

    private void OnAddGroupClick(object sender, RoutedEventArgs e)
    {
        AddGroupPopup.IsOpen = !AddGroupPopup.IsOpen;
        if (AddGroupPopup.IsOpen) NewGroupTitleBox.Focus();
    }

    private async void OnCreateGroupClick(object sender, RoutedEventArgs e)
    {
        if (_facade is null) return;

        string title = NewGroupTitleBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            FeedbackRequested?.Invoke("Saisissez un nom de groupe avant de valider.", true);
            return;
        }

        CreateGroupButton.IsEnabled = false;
        try
        {
            GroupGovernanceState created = await _facade.CreateGroupAsync(title);
            NewGroupTitleBox.Clear();
            AddGroupPopup.IsOpen = false;
            LogRequested?.Invoke($"Groupe « {title} » créé et signé.");
            FeedbackRequested?.Invoke($"Groupe « {title} » créé avec succès.", false);
            await RefreshAsync(created.GroupId);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Erreur lors de la création du groupe : {ex.Message}", true);
        }
        finally
        {
            CreateGroupButton.IsEnabled = true;
        }
    }

    private async void OnJoinGroupClick(object sender, RoutedEventArgs e)
    {
        if (_facade is null) return;

        string link = InviteLinkBox.Text.Trim();
        if (!link.StartsWith("whispernet://invite/", StringComparison.OrdinalIgnoreCase))
        {
            FeedbackRequested?.Invoke("Collez un lien valide commençant par whispernet://invite/", true);
            return;
        }

        JoinGroupButton.IsEnabled = false;
        try
        {
            await _facade.JoinGroupByLinkAsync(link);
            InviteLinkBox.Clear();
            AddGroupPopup.IsOpen = false;
            LogRequested?.Invoke("Demande d'adhésion au groupe envoyée.");
            FeedbackRequested?.Invoke("Demande d'adhésion envoyée au pair bootstrap.", false);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Erreur lors de la demande d'adhésion : {ex.Message}", true);
        }
        finally
        {
            JoinGroupButton.IsEnabled = true;
        }
    }
}

/// <summary>Élément affiché dans la colonne des groupes : pastille colorée avec initiales, ou icône du groupe.</summary>
public sealed class GroupItem
{
    private static readonly Color[] BadgePalette =
    {
        Color.FromRgb(0x3B, 0x5B, 0xDB), Color.FromRgb(0x2B, 0x8A, 0x3E), Color.FromRgb(0xE6, 0x77, 0x00),
        Color.FromRgb(0xAE, 0x3E, 0xC9), Color.FromRgb(0x0C, 0x85, 0x99), Color.FromRgb(0xC9, 0x2A, 0x2A),
        Color.FromRgb(0x5F, 0x3D, 0xC4), Color.FromRgb(0x86, 0x8E, 0x96),
    };

    public required GroupGovernanceState State { get; init; }
    public required string Title { get; init; }
    public required string Initials { get; init; }
    public required Brush BadgeBrush { get; init; }
    public ImageSource? Icon { get; init; }

    public static GroupItem From(GroupGovernanceState state)
    {
        GroupManifest manifest = state.CurrentManifest;
        string title = string.IsNullOrWhiteSpace(manifest.Title) ? "Groupe" : manifest.Title.Trim();

        var brush = new SolidColorBrush(BadgePalette[StableHash(state.GroupId.Value) % BadgePalette.Length]);
        brush.Freeze();

        return new GroupItem
        {
            State = state,
            Title = title,
            Initials = MakeInitials(title),
            BadgeBrush = brush,
            Icon = TryDecodeIcon(manifest.IconWebpBase64),
        };
    }

    private static string MakeInitials(string title)
    {
        string[] words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string initials = words.Length >= 2
            ? $"{words[0][0]}{words[1][0]}"
            : title[..Math.Min(2, title.Length)];
        return initials.ToUpperInvariant();
    }

    // Hash déterministe (string.GetHashCode change à chaque lancement).
    private static int StableHash(string value)
    {
        unchecked
        {
            int hash = 17;
            foreach (char c in value ?? string.Empty) hash = hash * 31 + c;
            return hash & 0x7FFFFFFF;
        }
    }

    private static ImageSource? TryDecodeIcon(string? iconWebpBase64)
    {
        if (string.IsNullOrWhiteSpace(iconWebpBase64)) return null;
        try
        {
            byte[] jpeg = GroupIconCodec.ConvertWebpToJpeg(Convert.FromBase64String(iconWebpBase64));
            var image = new BitmapImage();
            using var stream = new MemoryStream(jpeg);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null; // Icône illisible : on garde la pastille avec initiales.
        }
    }
}
