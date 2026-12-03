using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Linux.Gui;

public sealed partial class WhispernetGuiWindow
{
    // =========================================================================
    // HOME PAGE (Direct Messages & TrustedPeers)
    // =========================================================================

    private void RebuildHomeChannelSidebar(
        AccountSession? session,
        IReadOnlyList<GroupGovernanceState> groups,
        IReadOnlyList<GuiPeerStatus> recentPeers)
    {
        if (_groupChannelsSection is not null)
        {
            _groupChannelsSection.IsVisible = false;
        }
        if (_homeDirectMessagesSection is not null)
        {
            _homeDirectMessagesSection.IsVisible = true;
        }
        if (_feedArticlesSection is not null)
        {
            _feedArticlesSection.IsVisible = false;
        }

        if (_dmPeersListStack is null)
        {
            return;
        }

        _dmPeersListStack.Clear();
        List<(AuthorId Id, string Name, bool IsOnline)> mutualPeers = CollectKnownPeers(session, groups, recentPeers);

        if (mutualPeers.Count == 0)
        {
            _dmPeersListStack.Add(new Label().Text("No direct message chats yet.").FontSize(11).Foreground(ColTextMuted));
            return;
        }

        foreach ((AuthorId pid, string pName, bool _) in mutualPeers)
        {
            AuthorId captured = pid;
            string capturedName = pName;
            bool isDmActive = _activeTab == GuiChannelTab.DirectMessage && _activeDmPeerId == captured;
            _dmPeersListStack.Add(
                new Button()
                    .Content($"@ {capturedName}")
                    .StretchHorizontal()
                    .Background(isDmActive ? ColChannelActive : ColChannelInactive)
                    .Foreground(isDmActive ? ColTextHeader : ColTextMuted)
                    .FontSize(12)
                    .Bold()
                    .CornerRadius(6)
                    .Padding(10, 6)
                    .OnClick(() => OpenDirectMessageChat(captured, capturedName))
            );
        }
    }

    private void RebuildHomeMainArea(AccountSession? session)
    {
        if (_activeTab == GuiChannelTab.DirectMessage && _activeDmPeerId is AuthorId dmPeer)
        {
            string peerName;
            bool isTyping = false;
            List<DirectMessageRecord> dmThread;
            lock (_stateLock)
            {
                peerName = _knownAuthorNames.TryGetValue(dmPeer, out string? n) && !string.IsNullOrWhiteSpace(n)
                    ? n
                    : ShortId(dmPeer.Value);
                dmThread = _dmMessages.Where(m => m.PeerAuthorId == dmPeer).TakeLast(120).ToList();
                if (_dmTypingPeers.TryGetValue(dmPeer, out DateTimeOffset typingUtc) &&
                    (DateTimeOffset.UtcNow - typingUtc) < TimeSpan.FromSeconds(5))
                {
                    isTyping = true;
                }
            }

            _channelTopTitleLabel?.Text($"@ {peerName}");
            _channelTopTopicLabel?.Text(isTyping
                ? $"{peerName} is typing..."
                : "1-on-1 E2EE (ECDH P-256) · ACK Required · 10s PRoPHET DTN Fallback");
            RebuildDirectMessageFeed(peerName, dmThread, isTyping);
            return;
        }

        _channelTopTitleLabel?.Text("Whisper Home");
        _channelTopTopicLabel?.Text("Select a Direct Message or a Group to start chatting");
        RebuildHomeWelcomeFeed(session);
    }

    private void RebuildHomeWelcomeFeed(AccountSession? session)
    {
        if (_feedItemsStack is null)
        {
            return;
        }

        _feedItemsStack.Clear();
        string greeting = session is not null ? $"Welcome to Whisper Home, {session.Profile.Username}" : "Whisper Home";
        _feedItemsStack.Add(
            new Border()
                .Background(ColSidebar)
                .CornerRadius(8)
                .Padding(18)
                .Child(
                    new StackPanel()
                        .Vertical()
                        .Spacing(6)
                        .Children(
                            new Label().Text(greeting).FontSize(16).Bold().Foreground(ColTextHeader),
                            new Label()
                                .Text("Select a Direct Message from the left sidebar, add or accept trusted peers on the right, or click a Group on the left rail.")
                                .FontSize(12)
                                .Foreground(ColTextMuted)
                                .TextWrapping(TextWrapping.Wrap)
                        )
                )
        );
    }

    private void RebuildDirectMessageFeed(string peerName, IReadOnlyList<DirectMessageRecord> messages, bool isTyping)
    {
        if (_feedItemsStack is null)
        {
            return;
        }

        _feedItemsStack.Clear();
        if (messages.Count == 0)
        {
            _feedItemsStack.Add(
                new Border()
                    .Background(ColSidebar)
                    .CornerRadius(8)
                    .Padding(16)
                    .Child(
                        new StackPanel()
                            .Vertical()
                            .Spacing(4)
                            .Children(
                                new Label().Text($"Direct 1-on-1 thread with @{peerName}").FontSize(16).Bold().Foreground(ColTextHeader),
                                new Label().Text("Live QUIC stream (0x03) with immediate ACK & typing indicators. Automatic 10s fallback to blind-tagged PRoPHET DTN relay.").FontSize(12).Foreground(ColTextMuted).TextWrapping(TextWrapping.Wrap)
                            )
                    )
            );
        }

        double dmWrapWidth = _feedScrollViewer is { Bounds.Width: > 160 } sv ? sv.Bounds.Width - 110 : 590;
        string selfName = _activeSession?.Profile.Username ?? "Me";
        string? selfId = _activeSession?.Profile.AuthorId.Value;
        string? peerId = _activeDmPeerId?.Value;
        foreach (DirectMessageRecord msg in messages)
        {
            string author = msg.IsOutgoing ? selfName : peerName;
            string? authorId = msg.IsOutgoing ? selfId : peerId;
            IImageSource? peerAvatar = !string.IsNullOrEmpty(authorId)
                ? TryGetAvatarImage(AvatarKind.Peer, authorId)
                : null;
            Element avatarBadge = peerAvatar is not null
                ? new Border()
                    .Size(38, 38)
                    .CornerRadius(19)
                    .Background(ColServerRail)
                    .BorderBrush(ColDivider)
                    .BorderThickness(1)
                    .ClipToBounds(true)
                    .Child(new Image().Source(peerAvatar).Size(36, 36).Center())
                    .Top()
                    .DockLeft()
                : new Border()
                    .Size(38, 38)
                    .CornerRadius(19)
                    .Background(PickAvatarColor(author))
                    .Child(
                        new Label()
                            .Text(BuildAcronym(author))
                            .FontSize(13)
                            .Bold()
                            .Foreground(ColTextHeader)
                            .Center()
                    )
                    .Top()
                    .DockLeft();

            string timeText = msg.SentAtUtc.ToLocalTime().ToString("HH:mm:ss");
            (string statusText, Color statusColor) = msg.Status switch
            {
                DirectMessageStatus.Delivered => ("Delivered ✓", ColGreen),
                DirectMessageStatus.QueuedViaRelay => ("✉ Queued via relay", ColAmber),
                DirectMessageStatus.WaitingForPeer => ("⏳ Waiting for peer", ColAmber),
                DirectMessageStatus.Sending => ("✉ Delivering...", ColTextMuted),
                _ => ("Failed", ColRed)
            };

            var card = new Border()
                .Background(ColChatBg)
                .CornerRadius(6)
                .Padding(8, 6)
                .StretchHorizontal()
                .Child(
                    new DockPanel()
                        .Spacing(12)
                        .Children(
                            avatarBadge,
                            new StackPanel()
                                .Vertical()
                                .StretchHorizontal()
                                .Spacing(3)
                                .Children(
                                    new StackPanel()
                                        .Horizontal()
                                        .Spacing(8)
                                        .Children(
                                            new Label().Text(author).FontSize(14).Bold().Foreground(ColTextHeader),
                                            new Label().Text(timeText).FontSize(11).Foreground(ColTextMuted),
                                            new Label().Text(msg.IsOutgoing ? statusText : "Verified E2EE").FontSize(11).Foreground(msg.IsOutgoing ? statusColor : ColBlurple)
                                        ),
                                    new Label()
                                        .Text(msg.Content)
                                        .FontSize(13)
                                        .Foreground(ColTextBody)
                                        .TextWrapping(TextWrapping.Wrap)
                                        .MaxWidth(dmWrapWidth)
                                )
                        )
                );
            _feedItemsStack.Add(card);
        }

        if (isTyping)
        {
            _feedItemsStack.Add(
                new Label()
                    .Text($"  ● {peerName} is typing...")
                    .FontSize(12)
                    .Foreground(ColTextMuted)
            );
        }
    }

    private void RebuildHomeRightSidebar(IReadOnlyList<GuiPeerStatus> recentPeers)
    {
        _rightHeaderTitleLabel?.Text("TRUSTED PEERS");
        if (_rightTabsRow is not null)
        {
            _rightTabsRow.IsVisible = true;
        }
        _rightMembersSectionTitleLabel?.Text("TRUSTED PEERS");
        _rightPendingSectionTitleLabel?.Text("PENDING TRUST REQUESTS");

        IReadOnlyList<TrustedPeerEntry> incomingTrustedPeers = _facade.TrustedPeers.GetIncomingRequests();
        IReadOnlyList<TrustedPeerEntry> outgoingTrustedPeers = _facade.TrustedPeers.GetOutgoingRequests();
        int pendingCount = incomingTrustedPeers.Count;

        if (_rightTabPendingBtn is not null)
        {
            _rightTabPendingBtn.IsVisible = true;
            _rightTabPendingBtn
                .Content($"Pending ({pendingCount})")
                .Background(_activeRightTab == RightSidebarTab.PendingMod ? ColChannelActive : ColChannelInactive)
                .Foreground(_activeRightTab == RightSidebarTab.PendingMod
                    ? ColTextHeader
                    : (pendingCount > 0 ? ColAmber : ColTextMuted));
        }

        _rightTabMembersBtn?
            .Content("Contacts")
            .Background(_activeRightTab == RightSidebarTab.Members ? ColChannelActive : ColChannelInactive)
            .Foreground(_activeRightTab == RightSidebarTab.Members ? ColTextHeader : ColTextMuted);

        if (_rightMembersView is not null)
        {
            _rightMembersView.IsVisible = _activeRightTab == RightSidebarTab.Members;
        }
        if (_preApproveRow is not null)
        {
            _preApproveRow.IsVisible = false;
        }
        if (_rightInviteBtn is not null)
        {
            _rightInviteBtn.IsVisible = false;
        }
        if (_rightAddTrustedPeerBtn is not null)
        {
            _rightAddTrustedPeerBtn.IsVisible = true;
        }
        if (_rightDmRestrictBtn is not null)
        {
            bool restrict = _facade.TrustedPeers.RestrictDmsToTrustedPeers;
            _rightDmRestrictBtn.IsVisible = true;
            _rightDmRestrictBtn
                .Content(restrict ? "Trusted-only DMs: ON" : "Trusted-only DMs: OFF")
                .Background(restrict ? ColGreen : ColButtonGray);
        }
        if (_rightPendingView is not null)
        {
            _rightPendingView.IsVisible = _activeRightTab == RightSidebarTab.PendingMod;
        }

        if (_pendingListStack is not null)
        {
            _pendingListStack.Clear();
            if (incomingTrustedPeers.Count == 0)
            {
                _pendingListStack.Add(new Label().Text("No incoming trust requests.").FontSize(12).Foreground(ColTextMuted));
            }
            else
            {
                foreach (TrustedPeerEntry req in incomingTrustedPeers)
                {
                    AuthorId reqId = req.PeerAuthorId;
                    string reqName = req.DisplayName;
                    _pendingListStack.Add(
                        new Border()
                            .Background(ColCardBg)
                            .CornerRadius(6)
                            .Padding(8, 6)
                            .Child(
                                new StackPanel()
                                    .Vertical()
                                    .Spacing(6)
                                    .Children(
                                        new Label().Text(reqName).FontSize(12).Bold().Foreground(ColTextHeader),
                                        new StackPanel()
                                            .Horizontal()
                                            .Spacing(6)
                                            .Children(
                                                new Button()
                                                    .Content("Accept")
                                                    .Background(ColGreen)
                                                    .Foreground(ColTextHeader)
                                                    .FontSize(11)
                                                    .Bold()
                                                    .CornerRadius(4)
                                                    .Padding(8, 3)
                                                    .OnClick(() => _ = _facade.AcceptTrustedPeerRequestAsync(reqId)),
                                                new Button()
                                                    .Content("Reject")
                                                    .Background(ColRed)
                                                    .Foreground(ColTextHeader)
                                                    .FontSize(11)
                                                    .CornerRadius(4)
                                                    .Padding(8, 3)
                                                    .OnClick(() => _ = _facade.RejectTrustedPeerRequestAsync(reqId))
                                            )
                                    )
                            )
                    );
                }
            }
        }

        if (_membersListStack is not null)
        {
            _membersListStack.Clear();
            IReadOnlyList<TrustedPeerEntry> accepted = _facade.TrustedPeers.GetAcceptedTrustedPeers();
            if (outgoingTrustedPeers.Count > 0)
            {
                _membersListStack.Add(new Label().Text($"PENDING SENT ({outgoingTrustedPeers.Count})").FontSize(10).Bold().Foreground(ColTextMuted));
                foreach (TrustedPeerEntry outReq in outgoingTrustedPeers)
                {
                    _membersListStack.Add(
                        new Label()
                            .Text($"⏳ {outReq.DisplayName}")
                            .FontSize(11)
                            .Foreground(ColTextMuted)
                    );
                }
            }

            if (accepted.Count == 0 && outgoingTrustedPeers.Count == 0)
            {
                _membersListStack.Add(new Label().Text("No trusted peers yet. Click '+ Add Trusted Peer' below.").FontSize(12).Foreground(ColTextMuted).TextWrapping(TextWrapping.Wrap));
            }
            else if (accepted.Count > 0)
            {
                if (outgoingTrustedPeers.Count > 0)
                {
                    _membersListStack.Add(new Label().Text($"TRUSTED PEERS ({accepted.Count})").FontSize(10).Bold().Foreground(ColTextMuted));
                }
                foreach (TrustedPeerEntry trustedPeer in accepted)
                {
                    AuthorId capturedId = trustedPeer.PeerAuthorId;
                    string capturedName = trustedPeer.DisplayName;
                    bool isOnline = trustedPeer.LastKnownNodeId is NodeId nid && recentPeers.Any(p => p.NodeId == nid);
                    string statusDot = isOnline ? "● " : "○ ";

                    _membersListStack.Add(
                        new Grid()
                            .Columns("*,Auto")
                            .Spacing(4)
                            .Children(
                                new Button()
                                    .Content(BuildPeerButtonContent(capturedId, $"{statusDot}{capturedName}", isOnline ? ColGreen : ColTextMuted))
                                    .StretchHorizontal()
                                    .Background(ColCardBg)
                                    .Foreground(isOnline ? ColGreen : ColTextMuted)
                                    .FontSize(12)
                                    .Bold()
                                    .CornerRadius(6)
                                    .Padding(10, 7)
                                    .ToolTip($"Open direct message with @{capturedName}")
                                    .OnClick(() => OpenDirectMessageChat(capturedId, capturedName))
                                    .Column(0),
                                new Button()
                                    .Content("✕")
                                    .Background(ColButtonGray)
                                    .Foreground(ColTextHeader)
                                    .FontSize(11)
                                    .CornerRadius(6)
                                    .Padding(7, 6)
                                    .ToolTip($"Remove {capturedName} from trusted peers")
                                    .OnClick(() => OpenConfirmModal(
                                        "Remove Trusted Peer?",
                                        $"Are you sure you want to remove '{capturedName}' from your trusted peers list?",
                                        "Remove",
                                        ColRed,
                                        () =>
                                        {
                                            CloseGroupModal();
                                            _ = _facade.RemoveTrustedPeerAsync(capturedId);
                                        }))
                                    .Column(1)
                            )
                    );
                }
            }
        }
    }
}
