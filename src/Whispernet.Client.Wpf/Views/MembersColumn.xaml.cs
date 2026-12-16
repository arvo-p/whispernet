using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Whispernet.App.Messaging;
using Whispernet.Client.Wpf.Services;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Views;

/// <summary>
/// Colonne 4.
/// Mode groupe : membres du groupe sélectionné (clic droit : « Ajouter comme pair de confiance »).
/// Mode DM : les deux participants de la conversation directe.
/// La présence est estimée d'après la dernière activité réseau observée par le service de DM.
/// </summary>
public partial class MembersColumn : UserControl
{
    private static readonly TimeSpan OnlineWindow = TimeSpan.FromMinutes(5);
    private static readonly Brush OnlineBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2B, 0x8A, 0x3E)));
    private static readonly Brush UnknownBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xAD, 0xB5, 0xBD)));

    private AccountSession? _session;
    private ITrustedPeerService? _trustedPeers;
    private IDirectMessageService? _dm;
    private IGroupAdminService? _admin;

    // Dernier affichage, pour pouvoir rafraîchir quand les pairs de confiance changent.
    private GroupGovernanceState? _group;
    private TrustedPeerEntry? _directPeer;
    private bool _isDirectMode;

    public event Action<string, bool>? FeedbackRequested;
    public event Action<string>? LogRequested;

    /// <summary>Un membre a été admis : la liste des groupes doit être rechargée.</summary>
    public event Action<GroupId>? MembershipChanged;

    public MembersColumn()
    {
        InitializeComponent();
    }

    public void Initialize(AccountSession session, ITrustedPeerService trustedPeers, IDirectMessageService dm,
        IGroupAdminService admin)
    {
        _session = session;
        _trustedPeers = trustedPeers;
        _dm = dm;
        _admin = admin;
        _trustedPeers.Changed += Refresh;
        _admin.PendingRequestsChanged += groupId =>
        {
            if (!_isDirectMode && _group?.GroupId == groupId) RefreshJoinRequests();
        };
    }

    /// <summary>Rafraîchit l'affichage courant (statuts de confiance, présence).</summary>
    public void Refresh()
    {
        if (_isDirectMode) SetDirectPeer(_directPeer);
        else SetGroup(_group);
    }

    // ------------------------------------------------------------------ mode groupe

    public void SetGroup(GroupGovernanceState? group)
    {
        _isDirectMode = false;
        _group = group;
        HeaderText.Text = "Membres";
        RefreshJoinRequests();

        if (group is null)
        {
            CountText.Text = "—";
            MembersList.ItemsSource = null;
            return;
        }

        AuthorId? selfId = _session?.Profile.AuthorId;

        // Tous les auteurs connus du groupe, sauf les bannis.
        var authorIds = new HashSet<AuthorId>();
        authorIds.UnionWith(group.MemberStates.Keys);
        authorIds.UnionWith(group.KnownAuthorNames.Keys);
        authorIds.UnionWith(group.ActiveModerators.Keys);
        if (selfId is { } self) authorIds.Add(self);

        var members = authorIds
            .Where(id => group.GetMemberStatus(id) != MemberStatus.Banned)
            .Select(id => BuildGroupMember(group, id, isSelf: id == selfId))
            .OrderByDescending(m => m.IsSelf)
            .ThenByDescending(m => m.IsOnline)
            .ThenBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        int online = members.Count(m => m.IsOnline);
        CountText.Text = (members.Count == 1 ? "1 membre" : $"{members.Count} membres") + $" · {online} actif(s)";
        MembersList.ItemsSource = members;
    }

    private MemberItem BuildGroupMember(GroupGovernanceState group, AuthorId id, bool isSelf)
    {
        string name = isSelf && _session is not null
            ? _session.Profile.Username
            : group.KnownAuthorNames.TryGetValue(id, out string? known) && !string.IsNullOrWhiteSpace(known)
                ? known
                : ShortId(id);

        // Clé publique et nœud connus : nécessaires pour envoyer une demande de confiance.
        string? spki = group.MemberStates.TryGetValue(id, out ModerationAction? action)
            ? action.TargetPublicKeySpkiBase64
            : null;
        if (string.IsNullOrWhiteSpace(spki) && group.ActiveModerators.TryGetValue(id, out string? modSpki))
            spki = modSpki;
        NodeId? node = group.KnownAuthorNodes.TryGetValue(id, out NodeId n) ? n : action?.TargetLastKnownNodeId;

        bool isOwnerView = _admin?.IsOwner(group) == true;
        bool isMod = group.ActiveModerators.ContainsKey(id);
        bool isGroupOwner = !string.IsNullOrWhiteSpace(spki) && spki == group.CurrentManifest.OwnerPublicKeySpkiBase64;

        TrustedPeerStatus trust = isSelf || _trustedPeers is null ? TrustedPeerStatus.None : _trustedPeers.GetStatus(id);
        (bool online, string presence) = Presence(id, isSelf);

        var tags = new List<string> { presence };
        if (isSelf) tags.Insert(0, "Vous");
        if (trust == TrustedPeerStatus.Accepted) tags.Add("Pair de confiance");
        else if (trust == TrustedPeerStatus.PendingOutgoing) tags.Add("Demande envoyée");
        else if (trust == TrustedPeerStatus.PendingIncoming) tags.Add("Vous a envoyé une demande");
        if (isGroupOwner) tags.Add("Propriétaire");
        else if (isMod) tags.Add("Modérateur");
        if (group.GetMemberStatus(id) == MemberStatus.Silenced) tags.Add("Réduit au silence");

        return new MemberItem
        {
            AuthorId = id,
            DisplayName = name,
            Subtitle = string.Join(" · ", tags),
            AuthorIdText = id.Value,
            IsSelf = isSelf,
            IsOnline = online,
            PresenceBrush = online ? OnlineBrush : UnknownBrush,
            Avatar = GetAvatar(id),
            PublicKeySpkiBase64 = spki,
            LastKnownNodeId = node,
            CanPromote = isOwnerView && !isSelf && !isMod && !string.IsNullOrWhiteSpace(spki)
                         && group.GetMemberStatus(id) == MemberStatus.Admitted,
            CanDemote = isOwnerView && !isSelf && isMod && !isGroupOwner,
            CanSendTrustRequest = !isSelf && !string.IsNullOrWhiteSpace(spki)
                                  && trust is TrustedPeerStatus.None or TrustedPeerStatus.Rejected or TrustedPeerStatus.Removed,
        };
    }

    // ------------------------------------------------------------------ mode DM

    /// <summary>Affiche les participants d'une conversation directe (null : aucune conversation ouverte).</summary>
    public void SetDirectPeer(TrustedPeerEntry? peer)
    {
        _isDirectMode = true;
        _directPeer = peer;
        HeaderText.Text = "Participants";
        JoinRequestsSection.Visibility = Visibility.Collapsed;

        if (peer is null || _session is null)
        {
            CountText.Text = "Aucune conversation ouverte";
            MembersList.ItemsSource = null;
            return;
        }

        AuthorId selfId = _session.Profile.AuthorId;
        (bool peerOnline, string peerPresence) = Presence(peer.PeerAuthorId, isSelf: false);
        (_, string selfPresence) = Presence(selfId, isSelf: true);

        var items = new List<MemberItem>
        {
            new()
            {
                AuthorId = selfId,
                DisplayName = _session.Profile.Username,
                Subtitle = $"Vous · {selfPresence}",
                AuthorIdText = selfId.Value,
                IsSelf = true,
                IsOnline = true,
                PresenceBrush = OnlineBrush,
                Avatar = GetAvatar(selfId),
            },
            new()
            {
                AuthorId = peer.PeerAuthorId,
                DisplayName = peer.DisplayName,
                Subtitle = $"Pair de confiance · {peerPresence}",
                AuthorIdText = peer.PeerAuthorId.Value,
                IsSelf = false,
                IsOnline = peerOnline,
                PresenceBrush = peerOnline ? OnlineBrush : UnknownBrush,
                Avatar = GetAvatar(peer.PeerAuthorId),
            },
        };

        CountText.Text = "Conversation directe chiffrée";
        MembersList.ItemsSource = items;
    }

    // ------------------------------------------------------------------ admin : demandes d'adhésion

    private void RefreshJoinRequests()
    {
        if (_group is null || _admin is null || !_admin.CanModerate(_group))
        {
            JoinRequestsSection.Visibility = Visibility.Collapsed;
            return;
        }

        var requests = _admin.GetPendingRequests(_group.GroupId)
            .Select(r => new JoinRequestItem
            {
                RequesterId = r.RequesterAuthorId,
                DisplayName = string.IsNullOrWhiteSpace(r.RequesterUsername) ? ShortId(r.RequesterAuthorId) : r.RequesterUsername,
                RequesterAuthorIdText = r.RequesterAuthorId.Value,
                Avatar = GetAvatar(r.RequesterAuthorId),
                Details = $"Demandé le {r.RequestedAtUtc.ToLocalTime():dd/MM à HH:mm}"
                          + (_group.CurrentManifest.IsPasswordProtected ? " · mot de passe vérifié" : string.Empty),
            })
            .ToList();

        JoinRequestsSection.Visibility = Visibility.Visible;
        JoinRequestsTitle.Text = requests.Count == 0 ? "DEMANDES D'ADHÉSION" : $"DEMANDES D'ADHÉSION ({requests.Count})";
        NoJoinRequestsText.Visibility = requests.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        JoinRequestsList.ItemsSource = requests;
    }

    private async void OnApproveJoinClick(object sender, RoutedEventArgs e)
    {
        if (_admin is null || _group is null || (sender as FrameworkElement)?.DataContext is not JoinRequestItem request) return;
        GroupGovernanceState group = _group;
        if (sender is Button button) button.IsEnabled = false;

        try
        {
            await _admin.ApproveAsync(group, request.RequesterId);
            LogRequested?.Invoke($"{request.DisplayName} admis dans « {group.CurrentManifest.Title} ».");
            FeedbackRequested?.Invoke($"{request.DisplayName} est maintenant membre du groupe.", false);
            MembershipChanged?.Invoke(group.GroupId);
        }
        catch (Exception ex)
        {
            if (sender is Button b) b.IsEnabled = true;
            FeedbackRequested?.Invoke($"Impossible d'approuver {request.DisplayName} : {ex.Message}", true);
        }
        RefreshJoinRequests();
    }

    private void OnRefuseJoinClick(object sender, RoutedEventArgs e)
    {
        if (_admin is null || _group is null || (sender as FrameworkElement)?.DataContext is not JoinRequestItem request) return;

        _admin.Refuse(_group.GroupId, request.RequesterId);
        LogRequested?.Invoke($"Demande d'adhésion de {request.DisplayName} refusée.");
        FeedbackRequested?.Invoke($"Demande de {request.DisplayName} refusée.", false);
        RefreshJoinRequests();
    }

    // ------------------------------------------------------------------ actions

    private async void OnAddTrustedPeerClick(object sender, RoutedEventArgs e)
    {
        if (_trustedPeers is null || (sender as FrameworkElement)?.DataContext is not MemberItem member) return;
        if (string.IsNullOrWhiteSpace(member.PublicKeySpkiBase64)) return;

        try
        {
            await _trustedPeers.SendRequestAsync(
                member.AuthorId, member.PublicKeySpkiBase64, member.DisplayName, member.LastKnownNodeId);
            LogRequested?.Invoke($"Demande de confiance envoyée à {member.DisplayName}.");
            FeedbackRequested?.Invoke($"Demande de confiance envoyée à {member.DisplayName}.", false);
            Refresh();
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Impossible d'envoyer la demande : {ex.Message}", true);
        }
    }

    private async void OnPromoteClick(object sender, RoutedEventArgs e)
    {
        if (_admin is null || _group is null || (sender as FrameworkElement)?.DataContext is not MemberItem member) return;
        if (string.IsNullOrWhiteSpace(member.PublicKeySpkiBase64)) return;
        try
        {
            await _admin.PromoteModeratorAsync(_group, member.AuthorId, member.PublicKeySpkiBase64, member.LastKnownNodeId);
            LogRequested?.Invoke($"{member.DisplayName} nommé modérateur.");
            FeedbackRequested?.Invoke($"{member.DisplayName} est maintenant modérateur.", false);
            MembershipChanged?.Invoke(_group.GroupId);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Impossible de nommer {member.DisplayName} modérateur : {ex.Message}", true);
        }
    }

    private async void OnDemoteClick(object sender, RoutedEventArgs e)
    {
        if (_admin is null || _group is null || (sender as FrameworkElement)?.DataContext is not MemberItem member) return;
        try
        {
            await _admin.DemoteModeratorAsync(_group, member.AuthorId, member.LastKnownNodeId);
            LogRequested?.Invoke($"{member.DisplayName} n'est plus modérateur.");
            FeedbackRequested?.Invoke($"{member.DisplayName} n'est plus modérateur.", false);
            MembershipChanged?.Invoke(_group.GroupId);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Impossible de retirer le rôle de {member.DisplayName} : {ex.Message}", true);
        }
    }

    private void OnCopyIdClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MemberItem member) return;
        Clipboard.SetText(member.AuthorIdText);
        FeedbackRequested?.Invoke($"Identifiant de {member.DisplayName} copié.", false);
    }

    // ------------------------------------------------------------------ helpers

    private (bool Online, string Text) Presence(AuthorId id, bool isSelf)
    {
        if (isSelf) return (true, "en ligne");

        DateTimeOffset? lastSeen = _dm?.GetLastSeen(id);
        if (lastSeen is null) return (false, "jamais vu");

        TimeSpan ago = DateTimeOffset.UtcNow - lastSeen.Value;
        if (ago <= OnlineWindow) return (true, "actif");
        return (false, ago.TotalHours < 1
            ? $"vu il y a {(int)ago.TotalMinutes} min"
            : ago.TotalDays < 1
                ? $"vu il y a {(int)ago.TotalHours} h"
                : $"vu le {lastSeen.Value.ToLocalTime():dd/MM}");
    }

    private static ImageSource? GetAvatar(AuthorId id) => AvatarImages.ForUser(id);

    private static string ShortId(AuthorId id) =>
        id.Value.Length > 10 ? $"{id.Value[..10]}…" : id.Value;

    private static Brush Freeze(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}

public sealed class MemberItem
{
    public required AuthorId AuthorId { get; init; }
    public required string DisplayName { get; init; }
    public required string Subtitle { get; init; }
    public required string AuthorIdText { get; init; }
    public required bool IsSelf { get; init; }
    public required bool IsOnline { get; init; }
    public required Brush PresenceBrush { get; init; }
    public ImageSource? Avatar { get; init; }
    public string? PublicKeySpkiBase64 { get; init; }
    public NodeId? LastKnownNodeId { get; init; }
    public bool CanSendTrustRequest { get; init; }
    public bool CanPromote { get; init; }
    public bool CanDemote { get; init; }
}

public sealed class JoinRequestItem
{
    public required AuthorId RequesterId { get; init; }
    public required string DisplayName { get; init; }
    public required string RequesterAuthorIdText { get; init; }
    public required string Details { get; init; }
    public ImageSource? Avatar { get; init; }
}
