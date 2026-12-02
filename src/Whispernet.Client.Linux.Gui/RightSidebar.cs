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
    private Element BuildRightMembersColumn()
    {
        _rightTabMembersBtn = new Button()
            .Content("Members & Peers")
            .Background(ColChannelActive)
            .Foreground(ColTextHeader)
            .FontSize(11)
            .Bold()
            .CornerRadius(5)
            .Padding(8, 5)
            .OnClick(() =>
            {
                _activeRightTab = RightSidebarTab.Members;
                _uiDirty = true;
            });

        _rightTabPendingBtn = new Button()
            .Content("Pending (0)")
            .Background(ColChannelInactive)
            .Foreground(ColTextMuted)
            .FontSize(11)
            .Bold()
            .CornerRadius(5)
            .Padding(8, 5)
            .OnClick(() =>
            {
                _activeRightTab = RightSidebarTab.PendingMod;
                _uiDirty = true;
            });

        _rightHeaderTitleLabel = new Label()
            .Text("MEMBERS & MESH PEERS")
            .FontSize(12)
            .Bold()
            .Foreground(ColTextHeader);

        _rightTabsRow = new StackPanel()
            .Horizontal()
            .Spacing(6)
            .Children(_rightTabMembersBtn, _rightTabPendingBtn);

        var rightHeader = new Border()
            .Background(ColSidebar)
            .BorderBrush(ColDivider)
            .BorderThickness(1)
            .Padding(10, 10)
            .Child(
                new StackPanel()
                    .Vertical()
                    .Spacing(8)
                    .Children(_rightHeaderTitleLabel, _rightTabsRow)
            )
            .DockTop();

        _pendingListStack = new StackPanel().Vertical().Spacing(6);
        _membersListStack = new StackPanel().Vertical().Spacing(6);

        var membersScrollPanel = new Border()
            .Background(ColCardBg)
            .BorderBrush(ColDivider)
            .BorderThickness(1)
            .CornerRadius(6)
            .Padding(8, 8)
            .Child(
                new ScrollViewer()
                    .AutoVerticalScroll()
                    .NoHorizontalScroll()
                    .Content(_membersListStack)
            );

        _preApproveThumb = new Border()
            .Size(16, 16)
            .CornerRadius(8)
            .Background(ColTextHeader)
            .Left()
            .Top()
            .Margin(3, 2, 0, 0);

        _preApproveTrack = new Border()
            .Size(40, 22)
            .CornerRadius(11)
            .Background(ColInputBg)
            .BorderBrush(ColDivider)
            .BorderThickness(1)
            .Child(_preApproveThumb)
            .OnMouseDown(e =>
            {
                _preApproveInvite = !_preApproveInvite;
                _uiDirty = true;
                e.Handled = true;
            });

        _preApproveAnimProgress = _preApproveInvite ? 1.0 : 0.0;
        ApplyPreApproveSwitchVisual(_preApproveAnimProgress);

        _preApproveRow = new Grid()
            .Columns("*,Auto")
            .Children(
                new Label()
                    .Text("Pre-approve")
                    .FontSize(12)
                    .Foreground(ColTextBody)
                    .CenterVertical()
                    .Column(0),
                _preApproveTrack
                    .CenterVertical()
                    .Column(1)
            );
        _preApproveRow.IsVisible = false;

        _rightInviteBtn = new Button()
            .Content("Invite")
            .Background(ColBlurple)
            .Foreground(ColTextHeader)
            .FontSize(12)
            .Bold()
            .CornerRadius(6)
            .Padding(12, 8)
            .HorizontalAlignment(HorizontalAlignment.Stretch)
            .OnClick(() => _ = HandleGuiCopyInviteAsync());

        _rightAddTrustedPeerBtn = new Button()
            .Content("+ Add Trusted Peer")
            .Background(ColBlurple)
            .Foreground(ColTextHeader)
            .FontSize(12)
            .Bold()
            .CornerRadius(6)
            .Padding(12, 8)
            .HorizontalAlignment(HorizontalAlignment.Stretch)
            .OnClick(OpenAddTrustedPeerModal);
        _rightAddTrustedPeerBtn.IsVisible = false;

        _rightDmRestrictBtn = new Button()
            .Content("Trusted-only DMs: OFF")
            .Background(ColButtonGray)
            .Foreground(ColTextBody)
            .FontSize(11)
            .CornerRadius(6)
            .Padding(10, 6)
            .HorizontalAlignment(HorizontalAlignment.Stretch)
            .OnClick(() => _ = _facade.SetRestrictDmsToTrustedPeersAsync(!_facade.TrustedPeers.RestrictDmsToTrustedPeers));
        _rightDmRestrictBtn.IsVisible = false;

        var membersBottomActions = new StackPanel()
            .Vertical()
            .Spacing(8)
            .Margin(0, 10, 0, 0)
            .Children(_preApproveRow, _rightInviteBtn, _rightDmRestrictBtn, _rightAddTrustedPeerBtn)
            .DockBottom();

        _rightMembersSectionTitleLabel = new Label()
            .Text("GROUP MEMBERS")
            .FontSize(11)
            .Bold()
            .Foreground(ColTextMuted)
            .Margin(0, 0, 0, 8)
            .DockTop();

        _rightMembersView = new DockPanel()
            .Padding(12, 12)
            .Children(
                _rightMembersSectionTitleLabel,
                membersBottomActions,
                membersScrollPanel
            );

        _rightPendingSectionTitleLabel = new Label()
            .Text("PENDING JOIN REQUESTS")
            .FontSize(11)
            .Bold()
            .Foreground(ColAmber)
            .Margin(0, 0, 0, 8)
            .DockTop();

        _rightPendingView = new DockPanel()
            .Padding(12, 12)
            .Children(
                _rightPendingSectionTitleLabel,
                new ScrollViewer()
                    .AutoVerticalScroll()
                    .NoHorizontalScroll()
                    .Content(_pendingListStack)
            );
        _rightPendingView.IsVisible = false;

        var rightContentHost = new Grid()
            .Children(_rightMembersView, _rightPendingView);

        return new Border()
            .Background(ColSidebar)
            .Child(
                new DockPanel()
                    .Children(rightHeader, rightContentHost)
            );
    }

    private void ApplyPreApproveSwitchVisual(double progress)
    {
        double t = Math.Clamp(progress, 0.0, 1.0);
        if (_preApproveTrack is not null)
        {
            byte r = (byte)Math.Round(ColInputBg.R + (ColBlurple.R - ColInputBg.R) * t);
            byte g = (byte)Math.Round(ColInputBg.G + (ColBlurple.G - ColInputBg.G) * t);
            byte b = (byte)Math.Round(ColInputBg.B + (ColBlurple.B - ColInputBg.B) * t);
            _preApproveTrack.Background(Color.FromRgb(r, g, b));
        }

        if (_preApproveThumb is not null)
        {
            double left = 3.0 + (18.0 * t);
            _preApproveThumb.Margin(left, 2, 0, 0);
        }
    }

    // =========================================================================
    // RAFRAÎCHISSEMENT DYNAMIQUE DE L'ESPACE PRINCIPAL
    // =========================================================================

    private void RebuildRightSidebar(
        GuiWorkspacePage page,
        GroupGovernanceState? activeGov,
        AccountSession? session,
        IReadOnlyList<GuiPeerStatus> recentPeers)
    {
        if (page == GuiWorkspacePage.Feed)
        {
            RebuildFeedRightSidebar();
        }
        else if (page == GuiWorkspacePage.Group && activeGov is not null)
        {
            RebuildGroupRightSidebar(activeGov, session, recentPeers);
        }
        else
        {
            RebuildHomeRightSidebar(recentPeers);
        }
    }
}
