using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Linux.Gui;

public sealed partial class WhispernetGuiWindow
{
    // =========================================================================
    // GROUP PAGE (Channels, Causal Chat DAG, Governance & Transaction Logs)
    // =========================================================================

    private void RebuildGroupChannelSidebar(GroupGovernanceState activeGov, string activeChId)
    {
        if (_groupChannelsSection is not null)
        {
            _groupChannelsSection.IsVisible = true;
        }
        if (_homeDirectMessagesSection is not null)
        {
            _homeDirectMessagesSection.IsVisible = false;
        }
        if (_feedArticlesSection is not null)
        {
            _feedArticlesSection.IsVisible = false;
        }

        if (_textChannelsListStack is not null)
        {
            _textChannelsListStack.Clear();
            IReadOnlyList<GroupChannel> channels = activeGov.CurrentManifest.GetEffectiveChannels();
            foreach (GroupChannel ch in channels)
            {
                string chIdVal = ch.ChannelId.Value;
                string chNameVal = ch.Name;
                bool isChSelected = _activeTab == GuiChannelTab.GeneralChat &&
                    chIdVal.Equals(activeChId, StringComparison.OrdinalIgnoreCase);

                var chBtn = new Button()
                    .Content($"# {chNameVal}")
                    .StretchHorizontal()
                    .Background(isChSelected ? ColChannelActive : ColChannelInactive)
                    .Foreground(isChSelected ? ColTextHeader : ColTextMuted)
                    .FontSize(13)
                    .Bold()
                    .CornerRadius(6)
                    .Padding(10, 6)
                    .ToolTip($"#{chNameVal} (id={chIdVal})")
                    .OnClick(() => SwitchActiveChannel(chIdVal, chNameVal));

                _textChannelsListStack.Add(chBtn);
            }
        }

        _tabGovLogBtn?.Background(_activeTab == GuiChannelTab.GovernanceLog ? ColChannelActive : ColChannelInactive)
            .Foreground(_activeTab == GuiChannelTab.GovernanceLog ? ColTextHeader : ColTextMuted);
        _tabTxLogsBtn?.Background(_activeTab == GuiChannelTab.TransactionLogs ? ColChannelActive : ColChannelInactive)
            .Foreground(_activeTab == GuiChannelTab.TransactionLogs ? ColTextHeader : ColTextMuted);
    }

    private void RebuildGroupMainArea(
        GroupGovernanceState activeGov,
        string activeGid,
        string activeChId,
        string activeChName,
        ulong maxClock,
        int headCount,
        IReadOnlyList<GuiChatMessage> roomMessages,
        IReadOnlyList<GuiLogEntry> filteredLogs)
    {
        if (_activeTab == GuiChannelTab.GovernanceLog)
        {
            _channelTopTitleLabel?.Text("# governance-log");
            _channelTopTopicLabel?.Text($"Entries={activeGov.GovernanceLog.Count} · MaxLamport={activeGov.MaxLamportClock} · Checkpoint={activeGov.CurrentManifest.CheckpointLamportClock}");
            RebuildGovernanceLogFeed(activeGov);
        }
        else if (_activeTab == GuiChannelTab.TransactionLogs)
        {
            _channelTopTitleLabel?.Text("# transaction-logs");
            _channelTopTopicLabel?.Text($"Theme Filter: {_logFilter} ({filteredLogs.Count} entries)");
            RebuildTransactionLogsFeed(filteredLogs);
        }
        else
        {
            _channelTopTitleLabel?.Text($"# {activeChName}");
            _channelTopTopicLabel?.Text($"GroupId: {ShortId(activeGid)} · ChannelId: {ShortId(activeChId)} · Lamport L={maxClock} · Heads={headCount}");
            RebuildChatFeed(roomMessages);
        }
    }

    private void RebuildChatFeed(IReadOnlyList<GuiChatMessage> messages)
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
                                new Label()
                                    .Text($"Welcome to #{Slugify(_activeGroupTitle)}!")
                                    .FontSize(18)
                                    .Bold()
                                    .Foreground(ColTextHeader),
                                new Label()
                                    .Text("This is the start of the cryptographically signed Causal DAG history for this room.")
                                    .FontSize(13)
                                    .Foreground(ColTextMuted)
                                    .TextWrapping(TextWrapping.Wrap)
                            )
                    )
            );
            return;
        }

        double chatWrapWidth = _feedScrollViewer is { Bounds.Width: > 160 } sv ? sv.Bounds.Width - 110 : 590;
        foreach (GuiChatMessage msg in messages)
        {
            Color avatarColor = PickAvatarColor(msg.AuthorName);
            string initials = BuildAcronym(msg.AuthorName);
            string timeText = msg.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");

            IImageSource? peerAvatar = (!msg.IsSystem && !string.IsNullOrEmpty(msg.AuthorId))
                ? TryGetAvatarImage(AvatarKind.Peer, msg.AuthorId)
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
                    .Background(msg.IsSystem ? ColButtonGray : avatarColor)
                    .Child(
                        new Label()
                            .Text(initials)
                            .FontSize(13)
                            .Bold()
                            .Foreground(ColTextHeader)
                            .Center()
                    )
                    .Top()
                    .DockLeft();

            var msgCard = new Border()
                .Background(msg.IsSystem ? ColSidebar : ColChatBg)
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
                                            new Label()
                                                .Text(msg.AuthorName)
                                                .FontSize(14)
                                                .Bold()
                                                .Foreground(msg.IsSystem ? ColAmber : ColTextHeader),
                                            new Label()
                                                .Text(timeText)
                                                .FontSize(11)
                                                .Foreground(ColTextMuted)
                                                .CenterVertical(),
                                            new Label()
                                                .Text(msg.DagBadge)
                                                .FontSize(11)
                                                .Foreground(ColBlurple)
                                                .CenterVertical()
                                        ),
                                    new Label()
                                        .Text(msg.Content)
                                        .FontSize(13)
                                        .Foreground(ColTextBody)
                                        .TextWrapping(TextWrapping.Wrap)
                                        .MaxWidth(chatWrapWidth)
                                )
                        )
                );

            _feedItemsStack.Add(msgCard);
        }
    }

    private void RebuildGovernanceLogFeed(GroupGovernanceState? govState)
    {
        if (_feedItemsStack is null)
        {
            return;
        }

        _feedItemsStack.Clear();

        if (govState is null)
        {
            _feedItemsStack.Add(
                new Label()
                    .Text("Active room is not a governed group. Create or select a governed group from the left rail.")
                    .FontSize(13)
                    .Foreground(ColTextMuted)
            );
            return;
        }

        List<ModerationAction> entries = govState.GovernanceLog.Values
            .OrderBy(static a => a.LamportClock)
            .ThenBy(static a => a.IssuedAtUtc)
            .ThenBy(static a => a.ComputeActionId(), StringComparer.Ordinal)
            .ToList();

        foreach (ModerationAction act in entries)
        {
            string actId = ShortId(act.ComputeActionId());
            string target = ShortId(act.TargetAuthorId.Value);
            string signer = ShortId(act.SignerAuthorId.Value);
            int parents = act.Parents?.Count ?? 0;

            Color badgeCol = act.NewStatus switch
            {
                MemberStatus.Admitted => ColGreen,
                MemberStatus.Silenced => ColAmber,
                MemberStatus.Banned => ColRed,
                _ => ColBlurple
            };

            var card = new Border()
                .Background(ColSidebar)
                .CornerRadius(8)
                .Padding(12, 8)
                .Child(
                    new StackPanel()
                        .Vertical()
                        .Spacing(4)
                        .Children(
                            new StackPanel()
                                .Horizontal()
                                .Spacing(8)
                                .Children(
                                    new Label().Text($"[L={act.LamportClock}]").FontSize(12).Bold().Foreground(ColBlurple),
                                    new Label().Text($"{act.Kind} → {act.NewStatus}").FontSize(13).Bold().Foreground(badgeCol),
                                    new Label().Text($"id={actId} · parents={parents}").FontSize(11).Foreground(ColTextMuted)
                                ),
                            new Label()
                                .Text($"Target: @{target} | Signer: @{signer} | Reason: \"{act.Reason}\"")
                                .FontSize(12)
                                .Foreground(ColTextBody)
                                .TextWrapping(TextWrapping.Wrap)
                        )
                );

            _feedItemsStack.Add(card);
        }
    }

    private void RebuildTransactionLogsFeed(IReadOnlyList<GuiLogEntry> logs)
    {
        if (_feedItemsStack is null)
        {
            return;
        }

        _feedItemsStack.Clear();

        var filterBar = new StackPanel().Horizontal().Spacing(6);
        foreach (GuiLogTheme theme in Enum.GetValues<GuiLogTheme>())
        {
            GuiLogTheme captured = theme;
            bool active = _logFilter == captured;
            filterBar.Add(
                new Button()
                    .Content(captured.ToString().ToUpperInvariant())
                    .Background(active ? ColBlurple : ColSidebar)
                    .Foreground(ColTextHeader)
                    .FontSize(11)
                    .Bold()
                    .CornerRadius(5)
                    .Padding(8, 4)
                    .OnClick(() =>
                    {
                        _logFilter = captured;
                        _uiDirty = true;
                    })
            );
        }
        _feedItemsStack.Add(filterBar);

        foreach (GuiLogEntry entry in logs)
        {
            string time = entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
            _feedItemsStack.Add(
                new Border()
                    .Background(ColSidebar)
                    .CornerRadius(5)
                    .Padding(8, 5)
                    .Child(
                        new Label()
                            .Text($"[{time}] [{entry.Theme}] {entry.Message}")
                            .FontSize(12)
                            .Foreground(ColTextBody)
                            .TextWrapping(TextWrapping.Wrap)
                    )
            );
        }
    }

    private void RebuildGroupRightSidebar(
        GroupGovernanceState activeGov,
        AccountSession? session,
        IReadOnlyList<GuiPeerStatus> recentPeers)
    {
        bool isModerator = _facade.IsCurrentUserModerator(activeGov);
        if (!isModerator && _activeRightTab == RightSidebarTab.PendingMod)
        {
            _activeRightTab = RightSidebarTab.Members;
        }

        _rightHeaderTitleLabel?.Text("GROUP MEMBERS");
        if (_rightTabsRow is not null)
        {
            _rightTabsRow.IsVisible = true;
        }
        _rightMembersSectionTitleLabel?.Text("GROUP MEMBERS & MESH PEERS");
        _rightPendingSectionTitleLabel?.Text("PENDING JOIN REQUESTS");

        int pendingCount = _facade.GetPendingGroupJoinRequests(activeGov.GroupId).Count;

        if (_rightTabPendingBtn is not null)
        {
            _rightTabPendingBtn.IsVisible = isModerator;
            _rightTabPendingBtn
                .Content($"Pending ({pendingCount})")
                .Background(_activeRightTab == RightSidebarTab.PendingMod ? ColChannelActive : ColChannelInactive)
                .Foreground(_activeRightTab == RightSidebarTab.PendingMod
                    ? ColTextHeader
                    : (pendingCount > 0 ? ColAmber : ColTextMuted));
        }

        _rightTabMembersBtn?
            .Content("MEMBERS")
            .Background(_activeRightTab == RightSidebarTab.Members ? ColChannelActive : ColChannelInactive)
            .Foreground(_activeRightTab == RightSidebarTab.Members ? ColTextHeader : ColTextMuted);

        if (_rightMembersView is not null)
        {
            _rightMembersView.IsVisible = _activeRightTab == RightSidebarTab.Members;
        }
        if (_preApproveRow is not null)
        {
            _preApproveRow.IsVisible = isModerator;
        }
        if (_rightInviteBtn is not null)
        {
            _rightInviteBtn.IsVisible = true;
            _rightInviteBtn
                .IsEnabled(true)
                .Background(ColBlurple);
        }
        if (_rightAddTrustedPeerBtn is not null)
        {
            _rightAddTrustedPeerBtn.IsVisible = false;
        }
        if (_rightDmRestrictBtn is not null)
        {
            _rightDmRestrictBtn.IsVisible = false;
        }
        if (_rightPendingView is not null)
        {
            _rightPendingView.IsVisible = isModerator && _activeRightTab == RightSidebarTab.PendingMod;
        }

        if (_pendingListStack is not null)
        {
            _pendingListStack.Clear();
            IReadOnlyList<JoinApprovalRequest> pending = _facade.GetPendingGroupJoinRequests(activeGov.GroupId);
            if (pending.Count == 0)
            {
                _pendingListStack.Add(new Label().Text("No pending requests.").FontSize(12).Foreground(ColTextMuted));
            }
            else
            {
                foreach (JoinApprovalRequest req in pending)
                {
                    AuthorId reqAuthor = req.RequesterAuthorId;
                    _pendingListStack.Add(
                        new Border()
                            .Background(ColCardBg)
                            .CornerRadius(6)
                            .Padding(8)
                            .Child(
                                new StackPanel()
                                    .Vertical()
                                    .Spacing(4)
                                    .Children(
                                        new Label()
                                            .Text($"{req.RequesterUsername} (@{ShortId(reqAuthor.Value)})")
                                            .FontSize(12)
                                            .Bold()
                                            .Foreground(ColTextHeader),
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
                                                    .OnClick(() => _ = ExecuteSlashCommandAsync($"mod accept {reqAuthor.Value}")),
                                                new Button()
                                                    .Content("Ignore")
                                                    .Background(ColButtonGray)
                                                    .Foreground(ColTextHeader)
                                                    .FontSize(11)
                                                    .CornerRadius(4)
                                                    .Padding(8, 3)
                                                    .OnClick(() => _ = ExecuteSlashCommandAsync($"mod ignore {reqAuthor.Value}"))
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
            bool canModerate = _facade.IsCurrentUserModerator(activeGov);

            var sortedMembers = activeGov.MemberStates
                .Select(kv =>
                {
                    AuthorId mId = kv.Key;
                    ModerationAction act = kv.Value;
                    MemberStatus status = activeGov.GetMemberStatus(mId);
                    string name;
                    lock (_stateLock)
                    {
                        name = _knownAuthorNames.TryGetValue(mId, out string? n) && !string.IsNullOrWhiteSpace(n)
                            ? n
                            : $"@{ShortId(mId.Value)}";
                    }
                    bool isSelfOnline = session is not null && session.Profile.AuthorId == mId && _transport is not null;
                    bool seenOnline = isSelfOnline ||
                        (act.TargetLastKnownNodeId is NodeId nid && recentPeers.Any(p => p.NodeId == nid));
                    return (MemberId: mId, Status: status, DisplayName: name, IsOnline: seenOnline, NodeId: act.TargetLastKnownNodeId);
                })
                .OrderByDescending(static m => m.IsOnline)
                .ThenBy(static m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var entry in sortedMembers)
            {
                AuthorId memberId = entry.MemberId;
                MemberStatus st = entry.Status;
                string displayName = entry.DisplayName;
                bool isOnline = entry.IsOnline;
                NodeId? memberNodeId = entry.NodeId;
                bool isSelf = session is not null && session.Profile.AuthorId == memberId;
                bool isMod = _facade.GetModerators(activeGov).ContainsKey(memberId);
                string statusDot = isOnline ? "● " : "○ ";
                string modTag = isMod ? " [MOD]" : string.Empty;

                _membersListStack.Add(
                    new Button()
                        .Content(BuildPeerButtonContent(
                            memberId,
                            $"{statusDot}{displayName}{modTag}{(st == MemberStatus.Admitted ? string.Empty : $"  [{st}]")}",
                            isOnline ? ColGreen : ColTextMuted))
                        .StretchHorizontal()
                        .Background(ColCardBg)
                        .Foreground(isOnline ? ColGreen : ColTextMuted)
                        .FontSize(12)
                        .Bold()
                        .CornerRadius(6)
                        .Padding(10, 7)
                        .ToolTip("Click to view AuthorId, Iroh ticket, and moderation options")
                        .OnClick(() => OpenMemberProfileModal(memberId, displayName, st, isOnline, memberNodeId, canModerate, isSelf))
                );
            }
        }
    }
}
