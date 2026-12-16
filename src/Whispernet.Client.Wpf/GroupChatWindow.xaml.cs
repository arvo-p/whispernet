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
    private bool _forceScrollToBottom = true;

    public GroupChatWindow(GroupChatStore store, GroupGovernanceState group, AuthorId self)
    {
        _store = store;
        _group = group;
        _self = self;
        InitializeComponent();

        Title = GroupTitle.Text = group.CurrentManifest.Title;
        SendButton.IsEnabled = !_facade.IsComposerBlocked;

        _facade.ComposerBlockChanged += OnComposerBlockChanged;
        _store.Changed += OnStoreChanged;

        ChannelBox.ItemsSource = group.CurrentManifest.GetEffectiveChannels();
        ChannelBox.SelectedIndex = 0;
    }

    private void OnStoreChanged() => Dispatcher.BeginInvoke(() =>
    {
        _forceScrollToBottom = IsNearBottom();
        Refresh();
    });

    private void OnChannelChanged(object sender, SelectionChangedEventArgs e)
    {
        _forceScrollToBottom = true;
        Refresh();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void OnMembersClick(object sender, RoutedEventArgs e)
    {
        string selfName = _group.KnownAuthorNames.TryGetValue(_self, out var myName) && !string.IsNullOrWhiteSpace(myName)
            ? myName
            : "Moi";

        var lines = new List<string> { $"• {selfName} (Moi)" };

        foreach (var kvp in _group.KnownAuthorNames)
        {
            if (kvp.Key.Equals(_self)) continue;

            string label = string.IsNullOrWhiteSpace(kvp.Value) ? "(sans nom)" : kvp.Value.Trim();
            lines.Add($"• {label}");
        }

        MessageBox.Show(
            this,
            string.Join(Environment.NewLine, lines),
            $"Membres connus — {_group.CurrentManifest.Title}",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private bool IsNearBottom()
    {
        if (Scroller.ScrollableHeight <= 0) return true;
        return Scroller.ScrollableHeight - Scroller.VerticalOffset <= 48;
    }

    private void Refresh()
    {
        if (ChannelBox.SelectedItem is not GroupChannel channel) return;

        string query = SearchBox?.Text?.Trim() ?? string.Empty;
        var lines = _store.History(channel.ChannelId)
            .Select(ToLine)
            .Where(line => string.IsNullOrEmpty(query) ||
                           line.Text.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                           line.Header.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        MessagesList.ItemsSource = lines;
        EmptyStateText.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_forceScrollToBottom)
        {
            Scroller.ScrollToEnd();
            _forceScrollToBottom = false;
        }
    }

    private ChatLine ToLine(ChatEvent evt)
    {
        AuthorId author = evt.GetAuthorId();
        bool mine = author.Equals(_self);
        string name = mine ? "Moi"
            : _group.KnownAuthorNames.TryGetValue(author, out var n) && !string.IsNullOrWhiteSpace(n) ? n
            : author.ToString();
        var time = DateTimeOffset.FromUnixTimeMilliseconds((long)evt.TimestampMs).ToLocalTime();
        string body = evt.Payload is { Length: > 0 } ? Encoding.UTF8.GetString(evt.Payload) : string.Empty;
        return new ChatLine($"{name} · {time:dd/MM HH:mm}", body, mine);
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
            _forceScrollToBottom = true;
            Refresh();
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