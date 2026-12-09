using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Whispernet.App.Messaging;
using Whispernet.Client.Linux.Gui.Feed;
using Whispernet.Core;

namespace Whispernet.Client.Linux.Gui;

public sealed partial class WhispernetGuiWindow
{
    // =========================================================================
    // FEED PAGE (GFM Markdown & Inline LaTeX Reader + Editor)
    // =========================================================================

    private readonly List<FeedArticleModel> _feedArticles = new()
    {
        new FeedArticleModel(
            Id: "welcome-whispernet-feed",
            Title: "Whispernet Protocol & Math Notes",
            Author: "Whispernet",
            BodyMarkdown: """
# Decentralized Feed (GFM + Inline LaTeX)

Whispernet uses **GitHub Flavored Markdown** with inline LaTeX such as $\lceil \ln(N) \rceil + 2$ for Plumtree active peers and $O(\log N)$ dissemination.

## Anti-Spam & Cryptography

- [x] Memory-hard Hashcash with $8\text{ KiB}$ RAM scratchpad
- [x] Exponential PoW scaling: $W = 2^{b + 2k}$
- [ ] Decentralized feed replication over `OrganicAppPacket`

| Layer | Protocol | Complexity |
| :--- | :---: | ---: |
| Overlay | HyParView | $O(\ln N)$ |
| Broadcast | Plumtree | $O(N)$ |
| Anti-spam | Hashcash | $\ge 2^{4}$ |

```csharp
// Example: inline math & code coexist cleanly
double work = Math.Pow(2, baseBits + 2 * excess);
```

$$
\sum_{i=1}^{n} i = \frac{n(n+1)}{2}, \qquad c = \sqrt{a^2 + b^2}
$$

> **Tip:** Click **+ New Article** or **Edit**, and use `Ctrl+M` (inline LaTeX), `Ctrl+Shift+M` (display block), or `Ctrl+1/2/3` (headings on selection).
""",
            PublishedAtUtc: DateTimeOffset.UtcNow)
    };

    private string? _activeFeedArticleId = "welcome-whispernet-feed";
    private bool _isEditingFeedArticle;
    private FeedArticleModel? _editingFeedTarget;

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
            _isEditingFeedArticle = false;
            _editingFeedTarget = null;
        }
        _uiDirty = true;
    }

    private void StartNewFeedArticle()
    {
        lock (_stateLock)
        {
            _isEditingFeedArticle = true;
            _editingFeedTarget = null;
        }
        _uiDirty = true;
    }

    private void StartEditFeedArticle(FeedArticleModel article)
    {
        lock (_stateLock)
        {
            _isEditingFeedArticle = true;
            _editingFeedTarget = article;
        }
        _uiDirty = true;
    }

    private void PublishFeedArticle(string? existingId, string title, string bodyMarkdown, string authorName)
    {
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(existingId))
            {
                int idx = _feedArticles.FindIndex(a => a.Id.Equals(existingId, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    FeedArticleModel updated = _feedArticles[idx] with
                    {
                        Title = title,
                        BodyMarkdown = bodyMarkdown,
                        PublishedAtUtc = DateTimeOffset.UtcNow
                    };
                    _feedArticles[idx] = updated;
                    _activeFeedArticleId = updated.Id;
                }
            }
            else
            {
                string id = Guid.NewGuid().ToString("N");
                var created = new FeedArticleModel(id, title, authorName, bodyMarkdown, DateTimeOffset.UtcNow);
                _feedArticles.Insert(0, created);
                _activeFeedArticleId = id;
            }
            _isEditingFeedArticle = false;
            _editingFeedTarget = null;
        }
        SetStatus($"Published feed article '{title}'.");
        _uiDirty = true;
    }

    private void OpenFeedInSeparateWindow(string title, FrameworkElement content)
    {
        var win = new Window()
            .Title($"Whispernet Feed — {title}")
            .Resizable(980, 720)
            .Background(ColServerRail)
            .Content(new Border().Padding(10).Child(content));
        win.Show();
    }

    private double GetFeedFullHeight()
        => _feedScrollViewer is { Bounds.Height: > 200 } sv
            ? Math.Max(360, sv.Bounds.Height - 28)
            : 680;

    private void OpenFeedInFloatingModal(FrameworkElement content)
    {
        if (_groupModalCardHost is null || _groupModalOverlay is null)
        {
            return;
        }
        double modalW = _feedScrollViewer is { Bounds.Width: > 300 } svW ? Math.Max(680, svW.Bounds.Width + 160) : 920;
        double modalH = _feedScrollViewer is { Bounds.Height: > 240 } svH ? Math.Max(460, svH.Bounds.Height - 40) : 640;
        var wrapper = new Grid()
            .Rows("*,Auto")
            .Spacing(8)
            .Width(modalW)
            .Height(modalH)
            .Children(
                content.Row(0),
                new Button()
                    .Content("Close Floating View")
                    .Background(ColButtonGray)
                    .Foreground(ColTextHeader)
                    .FontSize(11)
                    .CornerRadius(5)
                    .Padding(10, 5)
                    .OnClick(CloseGroupModal)
                    .Row(1)
            );
        _groupModalMode = GroupModalMode.Choice;
        _groupModalOverlay.IsVisible = true;
        _groupModalCardHost.Content(wrapper);
    }

    private void RebuildFeedChannelSidebar()
    {
        if (_groupChannelsSection is not null) _groupChannelsSection.IsVisible = false;
        if (_homeDirectMessagesSection is not null) _homeDirectMessagesSection.IsVisible = false;
        if (_feedArticlesSection is not null) _feedArticlesSection.IsVisible = true;

        if (_feedArticlesListStack is null) return;
        _feedArticlesListStack.Clear();

        _feedArticlesListStack.Add(
            new Button()
                .Content("+ New Article")
                .StretchHorizontal()
                .Background(ColGreen)
                .Foreground(ColTextHeader)
                .FontSize(12)
                .Bold()
                .CornerRadius(6)
                .Padding(10, 6)
                .OnClick(StartNewFeedArticle)
        );

        List<FeedArticleModel> articles;
        string? selectedId;
        lock (_stateLock)
        {
            articles = _feedArticles.ToList();
            selectedId = _activeFeedArticleId;
        }

        foreach (FeedArticleModel article in articles)
        {
            string capturedId = article.Id;
            bool isSelected = !_isEditingFeedArticle && capturedId.Equals(selectedId, StringComparison.Ordinal);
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
        if (_feedItemsStack is null) return;

        string authorName = session?.Profile.Username ?? "Local User";
        bool isEditing;
        FeedArticleModel? editTarget;
        FeedArticleModel? selectedArticle;
        lock (_stateLock)
        {
            isEditing = _isEditingFeedArticle;
            editTarget = _editingFeedTarget;
            selectedArticle = _activeFeedArticleId is not null
                ? _feedArticles.FirstOrDefault(a => a.Id.Equals(_activeFeedArticleId, StringComparison.Ordinal))
                : _feedArticles.FirstOrDefault();
        }

        _feedItemsStack.Clear();

        if (isEditing)
        {
            _channelTopTitleLabel?.Text(editTarget is not null ? $"Editing: {editTarget.Title}" : "New Feed Article");
            _channelTopTopicLabel?.Text("GFM Markdown + Inline LaTeX ($...$ / $$...$$) · Shortcuts: Ctrl+M, Ctrl+1/2/3, Ctrl+B/I");

            FeedViewHostCallbacks MakeEditorCallbacks(bool isFloating) => new()
            {
                OnPublish = (id, title, body) =>
                {
                    PublishFeedArticle(id, title, body, authorName);
                    if (isFloating) CloseGroupModal();
                },
                OnCancel = () =>
                {
                    if (isFloating) CloseGroupModal();
                    else
                    {
                        lock (_stateLock)
                        {
                            _isEditingFeedArticle = false;
                            _editingFeedTarget = null;
                        }
                        _uiDirty = true;
                    }
                },
                OnPopOutWindow = () => OpenFeedInSeparateWindow(
                    editTarget?.Title ?? "Editor",
                    FeedViews.BuildFeedEditorView(editTarget, authorName, new FeedViewHostCallbacks
                    {
                        OnPublish = (id, title, body) => PublishFeedArticle(id, title, body, authorName)
                    }, isPoppedOut: true)),
                OnPopOutFloating = () => OpenFeedInFloatingModal(
                    FeedViews.BuildFeedEditorView(editTarget, authorName, MakeEditorCallbacks(isFloating: true), isPoppedOut: true))
            };

            _feedItemsStack.Add(
                new Border()
                    .Height(GetFeedFullHeight())
                    .StretchHorizontal()
                    .Child(FeedViews.BuildFeedEditorView(editTarget, authorName, MakeEditorCallbacks(isFloating: false)))
            );
            return;
        }

        if (selectedArticle is not null)
        {
            _channelTopTitleLabel?.Text(selectedArticle.Title);
            _channelTopTopicLabel?.Text($"By {selectedArticle.Author} · {selectedArticle.PublishedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}");

            var readerCallbacks = new FeedViewHostCallbacks
            {
                OnEditRequested = StartEditFeedArticle,
                OnPopOutWindow = () => OpenFeedInSeparateWindow(
                    selectedArticle.Title,
                    FeedViews.BuildFeedReaderView(selectedArticle, new FeedViewHostCallbacks
                    {
                        OnEditRequested = StartEditFeedArticle
                    }, isPoppedOut: true)),
                OnPopOutFloating = () => OpenFeedInFloatingModal(
                    FeedViews.BuildFeedReaderView(selectedArticle, new FeedViewHostCallbacks
                    {
                        OnEditRequested = a => { CloseGroupModal(); StartEditFeedArticle(a); }
                    }, isPoppedOut: true))
            };

            _feedItemsStack.Add(
                new Border()
                    .Height(GetFeedFullHeight())
                    .StretchHorizontal()
                    .Child(FeedViews.BuildFeedReaderView(selectedArticle, readerCallbacks))
            );
            return;
        }

        _channelTopTitleLabel?.Text("Feed");
        _channelTopTopicLabel?.Text("GFM Markdown + Inline LaTeX");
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
                            new Label().Text("Whispernet Feed").FontSize(16).Bold().Foreground(ColTextHeader),
                            new Label().Text("Click '+ New Article' in the sidebar to compose an article with GFM Markdown and inline LaTeX.").FontSize(12).Foreground(ColTextMuted).TextWrapping(TextWrapping.Wrap)
                        )
                )
        );
    }

    private void RebuildFeedRightSidebar()
    {
        _rightHeaderTitleLabel?.Text("FEED");
        if (_rightTabsRow is not null) _rightTabsRow.IsVisible = false;
        _rightMembersSectionTitleLabel?.Text("SHORTCUTS");
        if (_rightMembersView is not null) _rightMembersView.IsVisible = true;
        if (_rightPendingView is not null) _rightPendingView.IsVisible = false;
        if (_preApproveRow is not null) _preApproveRow.IsVisible = false;
        if (_rightInviteBtn is not null) _rightInviteBtn.IsVisible = false;
        if (_rightAddTrustedPeerBtn is not null) _rightAddTrustedPeerBtn.IsVisible = false;
        if (_rightDmRestrictBtn is not null) _rightDmRestrictBtn.IsVisible = false;

        if (_membersListStack is not null)
        {
            _membersListStack.Clear();
            string[] shortcuts =
            {
                "Ctrl+M : Inline LaTeX ($...$)",
                "Ctrl+Shift+M : Math Block ($$...$$)",
                "Ctrl+1/2/3 : Heading # / ## / ###",
                "Ctrl+B / Ctrl+I : Bold / Italic",
                "Ctrl+Shift+S : Strikethrough (~~)",
                "Ctrl+E : Inline / Block Code",
                "Ctrl+K : Markdown Link",
                "Ctrl+Shift+T : Task Item (- [ ])",
                "Ctrl+Enter : Publish Article"
            };
            foreach (string s in shortcuts)
            {
                _membersListStack.Add(
                    new Label()
                        .Text(s)
                        .FontSize(11)
                        .Foreground(ColTextMuted)
                        .TextWrapping(TextWrapping.Wrap)
                );
            }
        }
    }
}
