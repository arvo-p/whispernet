using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Views;

/// <summary>
/// Fenêtre « Modifier le groupe » (propriétaire uniquement) : nom, icône, mot de passe d'adhésion,
/// suppression de salons et fermeture définitive. Tout passe par UpdateGroupConfigAsync / TerminateGroupAsync.
/// </summary>
public partial class GroupSettingsWindow : Window
{
    private readonly WhispernetClientFacade _facade;
    private readonly GroupGovernanceState _group;
    private readonly ObservableCollection<GroupChannel> _channels;
    private string? _newIconWebpBase64;
    private bool _clearIcon;
    private bool _channelsChanged;

    public GroupSettingsWindow(WhispernetClientFacade facade, GroupGovernanceState group)
    {
        InitializeComponent();
        _facade = facade;
        _group = group;

        GroupManifest manifest = group.CurrentManifest;
        Title = $"Modifier « {manifest.Title} »";
        TitleBox.Text = manifest.Title;

        GroupItem preview = GroupItem.From(group, isOwner: true, isModerator: true);
        BadgeBorder.Background = preview.BadgeBrush;
        BadgeText.Text = preview.Initials;
        IconBrush.ImageSource = preview.Icon;
        RemoveIconButton.Visibility = preview.Icon is null ? Visibility.Collapsed : Visibility.Visible;

        // La façade permet de définir / changer le mot de passe, pas de le supprimer (clearJoinPassword non exposé).
        PasswordHint.Text = manifest.IsPasswordProtected
            ? "Le groupe est protégé par mot de passe. Laissez vide pour le garder. (La suppression du mot de passe n'est pas encore proposée par la façade.)"
            : "Laissez vide pour que le groupe reste sans mot de passe.";

        _channels = new ObservableCollection<GroupChannel>(manifest.GetEffectiveChannels());
        ChannelsList.ItemsSource = _channels;
    }

    private void OnChooseIconClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choisir l'icône du groupe",
            Filter = "Images|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp;*.tif;*.tiff;*.ico|Tous les fichiers|*.*",
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            byte[] webp = GroupIconCodec.ConvertTo64x64Webp(File.ReadAllBytes(dialog.FileName));
            _newIconWebpBase64 = Convert.ToBase64String(webp);
            _clearIcon = false;

            // Aperçu (même rendu que chez les autres membres : WebP -> JPEG)
            byte[] jpeg = GroupIconCodec.ConvertWebpToJpeg(webp);
            var image = new BitmapImage();
            using var stream = new MemoryStream(jpeg);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            IconBrush.ImageSource = image;
            RemoveIconButton.Visibility = Visibility.Visible;
            HideError();
        }
        catch (Exception ex)
        {
            ShowError($"Image refusée : {ex.Message}");
        }
    }

    private void OnRemoveIconClick(object sender, RoutedEventArgs e)
    {
        _newIconWebpBase64 = null;
        _clearIcon = _group.CurrentManifest.IconWebpBase64 is not null;
        IconBrush.ImageSource = null;
        RemoveIconButton.Visibility = Visibility.Collapsed;
    }

    private void OnRemoveChannelClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GroupChannel channel) return;
        if (_channels.Count <= 1)
        {
            ShowError("Un groupe doit garder au moins un salon.");
            return;
        }
        _channels.Remove(channel);
        _channelsChanged = true;
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string title = TitleBox.Text.Trim();
        if (title.Length == 0)
        {
            ShowError("Le nom du groupe ne peut pas être vide.");
            return;
        }

        string? newTitle = title != _group.CurrentManifest.Title ? title : null;
        string? newPassword = JoinPasswordBox.Password.Length > 0 ? JoinPasswordBox.Password : null;
        bool nothingChanged = newTitle is null && newPassword is null && !_channelsChanged
                              && _newIconWebpBase64 is null && !_clearIcon;
        if (nothingChanged)
        {
            DialogResult = false;
            return;
        }

        SetBusy(true);
        try
        {
            await _facade.UpdateGroupConfigAsync(
                _group,
                newTitle: newTitle,
                newJoinPassword: newPassword,
                newChannels: _channelsChanged ? _channels.ToList() : null,
                newIconWebpBase64: _newIconWebpBase64,
                clearIcon: _clearIcon);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ShowError($"Modification impossible : {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnTerminateClick(object sender, RoutedEventArgs e)
    {
        MessageBoxResult answer = MessageBox.Show(this,
            $"Fermer définitivement « {_group.CurrentManifest.Title} » ?\n\nCette action est irréversible.",
            "Fermer le groupe", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        SetBusy(true);
        try
        {
            await _facade.TerminateGroupAsync(_group);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ShowError($"Fermeture impossible : {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        SaveButton.IsEnabled = TerminateButton.IsEnabled = !busy;
        SaveButton.Content = busy ? "Enregistrement…" : "Enregistrer";
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void HideError() => ErrorText.Visibility = Visibility.Collapsed;
}
