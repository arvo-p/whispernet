using System.Text;
using System.Windows;
using System.Windows.Controls;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf;

public sealed record ChatLine(string Header, string Text, bool IsMine);

public partial class GroupChatWindow : Window
{
    private readonly WhispernetClientFacade _facade = ((App)Application.Current).Facade;
    private readonly GroupChatStore _store;
    private readonly GroupGovernanceState _group;
    private readonly AuthorId _self;

    public GroupChatWindow(GroupChatStore store, GroupGovernanceState group, AuthorId self)
    {
        _store = store;
        _group = group;
        _self = self;
        InitializeComponent();

        Title = GroupTitle.Text = group.CurrentManifest.Title;
        _facade.ComposerBlockChanged += OnComposerBlockChanged;
        _store.Changed += OnStoreChanged;
        ChannelBox.ItemsSource = group.CurrentManifest.GetEffectiveChannels();
        ChannelBox.SelectedIndex = 0;
    }

    private void OnStoreChanged() => Dispatcher.BeginInvoke(Refresh);

    private void OnChannelChanged(object sender, SelectionChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (ChannelBox.SelectedItem is not GroupChannel channel) return;

        MessagesList.ItemsSource = _store.History(channel.ChannelId).Select(ToLine).ToList();
        Scroller.ScrollToEnd();
    }

    private ChatLine ToLine(ChatEvent evt)
    {
        AuthorId author = evt.GetAuthorId();
        bool mine = author.Equals(_self);
        string name = mine ? "Moi"
            : _group.KnownAuthorNames.TryGetValue(author, out var n) ? n
            : author.ToString();
        var time = DateTimeOffset.FromUnixTimeMilliseconds((long)evt.TimestampMs).ToLocalTime();
        return new ChatLine($"{name} · {time:dd/MM HH:mm}", Encoding.UTF8.GetString(evt.Payload), mine);
    }

    private void OnInviteClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_facade.CreateInviteLink(_group));
            InfoText.Text = "Lien d’invitation copié.";
        }
        catch (Exception ex)
        {
            InfoText.Text = $"Invitation impossible : {ex.Message}";
        }
    }

    // Anti-spam : la saisie est bloquée pendant le calcul Hashcash.
    private void OnComposerBlockChanged(bool blocked, int? bits) => Dispatcher.BeginInvoke(() =>
    {
        SendButton.IsEnabled = !blocked;
        InfoText.Text = blocked ? $"Calcul anti-spam ({bits} bits)…" : "";
    });

    private async void OnSendClick(object sender, RoutedEventArgs e)
    {
        string text = MessageBoxInput.Text.Trim();
        if (!SendButton.IsEnabled || text.Length == 0 || ChannelBox.SelectedItem is not GroupChannel channel) return;

        SendButton.IsEnabled = false;
        InfoText.Text = "";
        try
        {
            await _store.SendAsync(_group, channel.ChannelId, text);
            MessageBoxInput.Clear();
        }
        catch (Exception ex)
        {
            InfoText.Text = $"Envoi impossible : {ex.Message}";
        }
        finally
        {
            SendButton.IsEnabled = !_facade.IsComposerBlocked;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _store.Changed -= OnStoreChanged;
        _facade.ComposerBlockChanged -= OnComposerBlockChanged;
        base.OnClosed(e);
    }
}
