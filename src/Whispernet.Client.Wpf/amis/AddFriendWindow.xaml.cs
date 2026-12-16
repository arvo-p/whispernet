using System;
using System.Windows;
using Whispernet.App.Messaging;

namespace Whispernet.Client.Wpf.amis;

public partial class AddFriendWindow : Window
{
    private readonly WhispernetClientFacade? _facade;

    public AddFriendWindow(WhispernetClientFacade? facade)
    {
        _facade = facade;
        InitializeComponent();
    }

    private async void OnSendClick(object sender, RoutedEventArgs e)
    {
        var link = LinkBox.Text.Trim();

        if (!link.StartsWith("whispernet://trustedpeer/", StringComparison.OrdinalIgnoreCase))
        {
            FeedbackText.Text = "Lien invalide : il doit commencer par whispernet://trustedpeer/";
            return;
        }

        if (_facade is null)
        {
            FeedbackText.Text = "Session non initialisée.";
            return;
        }

        try
        {
            SendButton.IsEnabled = false;
            await _facade.SendTrustedPeerRequestByLinkAsync(link);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            FeedbackText.Text = $"Erreur : {ex.Message}";
            SendButton.IsEnabled = true;
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}