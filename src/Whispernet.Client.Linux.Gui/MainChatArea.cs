using System.Diagnostics;
using System.Text;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Whispernet.App.Messaging;
using Whispernet.Core;
using Whispernet.Daemon.Client;
using Whispernet.Transport.Iroh;

namespace Whispernet.Client.Linux.Gui;

public sealed partial class WhispernetGuiWindow
{
    private Element BuildMainChatColumn()
    {
        _channelTopTitleLabel = new Label()
            .Text("# general-chat")
            .FontSize(16)
            .Bold()
            .Foreground(ColTextHeader)
            .CenterVertical();

        _channelTopTopicLabel = new Label()
            .Text("Causal DAG · Lamport Clock L=0")
            .FontSize(12)
            .Foreground(ColTextMuted)
            .CenterVertical();

        var topChannelBar = new Border()
            .Background(ColChatBg)
            .BorderBrush(ColDivider)
            .BorderThickness(1)
            .Padding(16, 10)
            .Child(
                new DockPanel()
                    .Children(
                        new StackPanel()
                            .Horizontal()
                            .Spacing(8)
                            .Children(
                            )
                            .DockRight(),
                        new StackPanel()
                            .Horizontal()
                            .Spacing(12)
                            .Children(_channelTopTitleLabel, _channelTopTopicLabel)
                    )
            )
            .DockTop();

        _statusBannerLabel = new Label()
            .Text(_statusBanner)
            .FontSize(11)
            .Foreground(ColAmber)
            .TextWrapping(TextWrapping.Wrap);

        var statusStrip = new Border()
            .Background(ColUserBar)
            .Padding(14, 6)
            .Child(_statusBannerLabel)
            .DockTop();

        // Zone de saisie de message (#383A40)
        _chatInputBox = new TextBox()
            .Placeholder("Message #general-chat or type /command (/account, /group, /mod, /mesh)...")
            .OnTextChanged(txt =>
            {
                if (_activeTab == GuiChannelTab.DirectMessage &&
                    _activeDmPeerId is AuthorId dmPeer)
                {
                    _ = _facade.SendTypingIndicatorAsync(dmPeer, isTyping: !string.IsNullOrEmpty(txt));
                }
            })
            .Background(ColInputBg)
            .Foreground(ColTextHeader)
            .FontSize(13)
            .OnKeyDown(e =>
            {
                if (e.Key.ToString().Equals("Enter", StringComparison.OrdinalIgnoreCase) ||
                    e.Key.ToString().Equals("Return", StringComparison.OrdinalIgnoreCase))
                {
                    e.Handled = true;
                    _ = SubmitChatInputAsync();
                }
            });

        _sendBtn = new Button()
            .Content("Send")
            .Background(ColBlurple)
            .Foreground(ColTextHeader)
            .FontSize(13)
            .Bold()
            .CornerRadius(6)
            .Padding(16, 8)
            .DockRight()
            .OnClick(() => _ = SubmitChatInputAsync());

        _bottomComposerBorder = new Border()
            .Background(ColChatBg)
            .Padding(16, 12)
            .Child(
                new Border()
                    .Background(ColInputBg)
                    .CornerRadius(8)
                    .Padding(12, 8)
                    .Child(
                        new DockPanel()
                            .Spacing(8)
                            .Children(_sendBtn, _chatInputBox)
                    )
            )
            .DockBottom();

        _feedItemsStack = new StackPanel()
            .Vertical()
            .StretchHorizontal()
            .Spacing(10)
            .Padding(16, 14);

        _feedScrollViewer = new ScrollViewer()
            .AutoVerticalScroll()
            .NoHorizontalScroll()
            .Content(_feedItemsStack);

        return new Border()
            .Background(ColChatBg)
            .Child(
                new DockPanel()
                    .Children(topChannelBar, statusStrip, _bottomComposerBorder, _feedScrollViewer)
            );
    }

    private async Task SubmitChatInputAsync()
    {
        if (_chatInputBox is null)
        {
            return;
        }

        string text = _chatInputBox.Text?.Trim() ?? string.Empty;
        _chatInputBox.Text(string.Empty);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (text.StartsWith('/'))
        {
            await ExecuteSlashCommandAsync(text[1..]).ConfigureAwait(false);
        }
        else if (_transport is not DaemonMeshTransport)
        {
            SetStatus("whispernetd is not running — start the daemon first.");
            return;
        }
        else if (_activeTab == GuiChannelTab.DirectMessage && _activeDmPeerId is AuthorId dmPeer)
        {
            await EnsureDirectMessagingInitializedAsync().ConfigureAwait(false);
            if (_dmService is null)
            {
                SetStatus("Unlock an account and start the mesh before sending 1-on-1 DMs.");
                return;
            }

            _ = _facade.SendTypingIndicatorAsync(dmPeer, isTyping: false);
            DirectMessageRecord rec = await _facade.SendDirectMessageAsync(dmPeer, text).ConfigureAwait(false);
            lock (_stateLock)
            {
                if (!_dmMessages.Any(m => m.MessageUuid == rec.MessageUuid))
                {
                    _dmMessages.Add(rec);
                }
            }
            _uiDirty = true;
        }
        else
        {
            await SendChatMessageInActiveGroupAsync(text).ConfigureAwait(false);
        }
    }


    private async Task HandleManualDagSyncAsync()
    {
        GroupGovernanceState? gov;
        lock (_stateLock)
        {
            _governedGroups.TryGetValue(_activeGroupId, out gov);
        }

        if (gov is null || _directMesh is null || _transport is null)
        {
            SetStatus("Start mesh and select a governed group to sync its Causal DAG (stream 0x02).");
            return;
        }

        TriggerBackgroundGroupSync(gov);
        SetStatus($"Sent Causal DAG sync request (stream 0x02) to peers in '{gov.CurrentManifest.Title}'.");
        await Task.CompletedTask.ConfigureAwait(false);
    }

    // =========================================================================
    // LOGIQUE MÉTIER & MESH P2P (PARTAGÉE AVEC WHISPERNET.APP.MESSAGING)
    // =========================================================================
}
