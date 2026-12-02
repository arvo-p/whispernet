using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Linux.Gui;

public sealed partial class WhispernetGuiWindow
{
    // =========================================================================
    // FEED PAGE (Articles & Subscriptions Placeholder)
    // =========================================================================

    private sealed record FeedArticleItem(
        string Id,
        string Title,
        string Author,
        string Summary,
        DateTimeOffset PublishedAtUtc);

    private readonly List<FeedArticleItem> _feedArticles = new();
    private string? _activeFeedArticleId;

    private void OpenFeedPage()
    {
        lock (_stateLock)
        {
            _activePage = GuiWorkspacePage.Feed;
            _activeGroupTitle = "Feed";
            _activeDmPeerId = null;
        }
        SetStatus("Switched to Feed.");
        _uiDirty = true;
    }

    private void SelectFeedArticle(string articleId)
    {
        lock (_stateLock)
        {
            _activeFeedArticleId = articleId;
        }
        _uiDirty = true;
    }

    private void RebuildFeedChannelSidebar()
    {
        if (_groupChannelsSection is not null)
        {
            _groupChannelsSection.IsVisible = false;
        }
        if (_homeDirectMessagesSection is not null)
        {
            _homeDirectMessagesSection.IsVisible = false;
        }
        if (_feedArticlesSection is not null)
        {
            _feedArticlesSection.IsVisible = true;
        }

        if (_feedArticlesListStack is null)
        {
            return;
        }

        _feedArticlesListStack.Clear();

        List<FeedArticleItem> articles;
        string? selectedId;
        lock (_stateLock)
        {
            articles = _feedArticles.ToList();
            selectedId = _activeFeedArticleId;
        }

        if (articles.Count == 0)
        {
            _feedArticlesListStack.Add(
                new Label()
                    .Text("No articles available yet — feeds are not implemented yet.")
                    .FontSize(11)
                    .Foreground(ColTextMuted)
                    .TextWrapping(TextWrapping.Wrap)
            );
            return;
        }

        foreach (FeedArticleItem article in articles)
        {
            string capturedId = article.Id;
            bool isSelected = capturedId.Equals(selectedId, StringComparison.Ordinal);
            _feedArticlesListStack.Add(
                new Button()
                    .Content(article.Title)
                    .StretchHorizontal()
                    .Background(isSelected ? ColChannelActive : ColChannelInactive)
                    .Foreground(isSelected ? ColTextHeader : ColTextMuted)
                    .FontSize(12)
                    .Bold()
                    .CornerRadius(6)
                    .Padding(10, 6)
                    .ToolTip($"{article.Title} — by {article.Author}")
                    .OnClick(() => SelectFeedArticle(capturedId))
            );
        }
    }

    private void RebuildFeedMainArea(AccountSession? session)
    {
        if (_feedItemsStack is null)
        {
            return;
        }

        FeedArticleItem? selectedArticle;
        lock (_stateLock)
        {
            selectedArticle = _activeFeedArticleId is not null
                ? _feedArticles.FirstOrDefault(a => a.Id.Equals(_activeFeedArticleId, StringComparison.Ordinal))
                : null;
        }

        _feedItemsStack.Clear();

        if (selectedArticle is not null)
        {
            _channelTopTitleLabel?.Text(selectedArticle.Title);
            _channelTopTopicLabel?.Text($"By {selectedArticle.Author} · {selectedArticle.PublishedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
            _feedItemsStack.Add(
                new Border()
                    .Background(ColSidebar)
                    .CornerRadius(8)
                    .Padding(18)
                    .Child(
                        new StackPanel()
                            .Vertical()
                            .Spacing(8)
                            .Children(
                                new Label().Text(selectedArticle.Title).FontSize(18).Bold().Foreground(ColTextHeader),
                                new Label().Text($"Author: {selectedArticle.Author}").FontSize(12).Foreground(ColTextMuted),
                                new Label().Text(selectedArticle.Summary).FontSize(13).Foreground(ColTextBody).TextWrapping(TextWrapping.Wrap)
                            )
                    )
            );
            return;
        }

        _channelTopTitleLabel?.Text("Feed");
        _channelTopTopicLabel?.Text("Available Articles · Coming Soon");

        string subtitle = session is not null
            ? $"Signed in as {session.Profile.Username}. Decentralized feeds are not implemented yet — available articles will appear in the channel sidebar on the left."
            : "Decentralized feeds are not implemented yet — available articles will appear in the channel sidebar on the left.";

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
                            new Label().Text("Whispernet Feed").FontSize(16).Bold().Foreground(ColTextHeader),
                            new Label()
                                .Text(subtitle)
                                .FontSize(12)
                                .Foreground(ColTextMuted)
                                .TextWrapping(TextWrapping.Wrap)
                        )
                )
        );
    }

    private void RebuildFeedRightSidebar()
    {
        _rightHeaderTitleLabel?.Text("FEED");
        if (_rightTabsRow is not null)
        {
            _rightTabsRow.IsVisible = false;
        }
        _rightMembersSectionTitleLabel?.Text("FEED SOURCES");
        if (_rightMembersView is not null)
        {
            _rightMembersView.IsVisible = true;
        }
        if (_rightPendingView is not null)
        {
            _rightPendingView.IsVisible = false;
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
            _rightAddTrustedPeerBtn.IsVisible = false;
        }
        if (_rightDmRestrictBtn is not null)
        {
            _rightDmRestrictBtn.IsVisible = false;
        }

        if (_membersListStack is not null)
        {
            _membersListStack.Clear();
            _membersListStack.Add(
                new Label()
                    .Text("Feed subscriptions & sources will appear here once feeds are implemented.")
                    .FontSize(12)
                    .Foreground(ColTextMuted)
                    .TextWrapping(TextWrapping.Wrap)
            );
        }
    }
}
