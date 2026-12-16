using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Services;

/// <summary>Implémentation de <see cref="ITrustedPeerService"/> au-dessus de WhispernetClientFacade.</summary>
public sealed class FacadeTrustedPeerService : ITrustedPeerService, IDisposable
{
    private readonly WhispernetClientFacade _facade;
    private readonly SynchronizationContext? _ui;

    public event Action? Changed;

    public FacadeTrustedPeerService(WhispernetClientFacade facade)
    {
        _facade = facade;
        _ui = SynchronizationContext.Current;
        _facade.TrustedPeers.TrustedPeersChanged += OnDirectoryChanged;
        _facade.TrustedPeers.TrustedPeerRequestsChanged += OnDirectoryChanged;
    }

    public bool RestrictDmsToTrustedPeers => _facade.TrustedPeers.RestrictDmsToTrustedPeers;

    public IReadOnlyList<TrustedPeerEntry> GetAcceptedPeers() => _facade.TrustedPeers.GetAcceptedTrustedPeers();
    public IReadOnlyList<TrustedPeerEntry> GetIncomingRequests() => _facade.TrustedPeers.GetIncomingRequests();
    public IReadOnlyList<TrustedPeerEntry> GetOutgoingRequests() => _facade.TrustedPeers.GetOutgoingRequests();
    public TrustedPeerStatus GetStatus(AuthorId peerAuthorId) => _facade.TrustedPeers.GetStatus(peerAuthorId);

    public string CreateTrustedPeerLink() => _facade.CreateTrustedPeerLink();

    public Task<TrustedPeerEntry> SendRequestByLinkAsync(string trustedPeerLink, CancellationToken ct = default) =>
        _facade.SendTrustedPeerRequestByLinkAsync(trustedPeerLink, ct);

    public Task<TrustedPeerEntry> SendRequestAsync(AuthorId recipientAuthorId, string recipientPublicKeySpkiBase64,
        string recipientDisplayName, NodeId? recipientNodeId = null, CancellationToken ct = default) =>
        _facade.SendTrustedPeerRequestAsync(recipientAuthorId, recipientPublicKeySpkiBase64, recipientDisplayName, recipientNodeId, ct);

    public Task<TrustedPeerEntry> AcceptRequestAsync(AuthorId peerAuthorId, CancellationToken ct = default) =>
        _facade.AcceptTrustedPeerRequestAsync(peerAuthorId, ct);

    public Task<TrustedPeerEntry> RejectRequestAsync(AuthorId peerAuthorId, CancellationToken ct = default) =>
        _facade.RejectTrustedPeerRequestAsync(peerAuthorId, ct);

    public Task RemoveAsync(AuthorId peerAuthorId, CancellationToken ct = default) =>
        _facade.RemoveTrustedPeerAsync(peerAuthorId, ct);

    public Task SetRestrictDmsToTrustedPeersAsync(bool restrictToTrustedPeers, CancellationToken ct = default) =>
        _facade.SetRestrictDmsToTrustedPeersAsync(restrictToTrustedPeers, ct);

    private void OnDirectoryChanged() => Post(() => Changed?.Invoke());

    private void Post(Action action)
    {
        if (_ui is null) action();
        else _ui.Post(_ => action(), null);
    }

    public void Dispose()
    {
        _facade.TrustedPeers.TrustedPeersChanged -= OnDirectoryChanged;
        _facade.TrustedPeers.TrustedPeerRequestsChanged -= OnDirectoryChanged;
    }
}
