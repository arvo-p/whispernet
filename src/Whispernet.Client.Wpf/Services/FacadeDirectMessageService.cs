using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Services;

/// <summary>
/// Implémentation de <see cref="IDirectMessageService"/> : envoi via la façade, réception via
/// facade.DmService, historique lu dans la base SQLite des DM du compte.
/// </summary>
public sealed class FacadeDirectMessageService : IDirectMessageService, IDisposable
{
    private readonly WhispernetClientFacade _facade;
    private readonly AccountSession _session;
    private readonly SynchronizationContext? _ui;
    private readonly string _dbPath;
    private DirectMessagingService? _dm;
    private SqliteDirectMessageRepository? _history;

    public event Action<DirectMessageRecord>? MessageReceived;
    public event Action<DirectMessageRecord>? MessageQueued;
    public event Action<Guid, DirectMessageStatus, DateTimeOffset?>? MessageStatusChanged;
    public event Action<AuthorId, bool>? TypingChanged;

    public FacadeDirectMessageService(WhispernetClientFacade facade, AccountSession session, string dataRoot)
    {
        _facade = facade;
        _session = session;
        _ui = SynchronizationContext.Current;
        _dbPath = WhispernetPaths.GetDirectMessagesDbPath(dataRoot, session.Profile.AuthorId);
        AttachToRuntime();
    }

    public bool IsAvailable => _facade.DmService is not null;

    /// <summary>
    /// Se branche sur le DirectMessagingService courant. À rappeler si le runtime réseau est redémarré.
    /// </summary>
    public void AttachToRuntime()
    {
        DirectMessagingService? current = _facade.DmService;
        if (ReferenceEquals(current, _dm)) return;

        Detach();
        _dm = current;
        if (_dm is null) return;

        _dm.DirectMessageReceived += OnReceived;
        _dm.MessageQueued += OnQueued;
        _dm.MessageStatusChanged += OnStatusChanged;
        _dm.TypingIndicatorReceived += OnTyping;
    }

    public async Task<IReadOnlyList<DirectMessageRecord>> LoadThreadAsync(AuthorId peerAuthorId, CancellationToken ct = default)
    {
        if (_history is null)
        {
            var repo = new SqliteDirectMessageRepository(_dbPath);
            await repo.InitializeAsync(ct);
            _history = repo;
        }

        IReadOnlyList<DirectMessageRecord> all = await _history.LoadAllMessagesAsync(ct);
        return all
            .Where(m => m.PeerAuthorId == peerAuthorId)
            .OrderBy(m => m.SentAtUtc)
            .ToList();
    }

    public Task<DirectMessageRecord> SendAsync(TrustedPeerEntry peer, string content, CancellationToken ct = default)
    {
        if (!IsAvailable)
            throw new InvalidOperationException("Le réseau n'est pas démarré : impossible d'envoyer un message direct.");

        return _facade.SendDirectMessageAsync(
            peer.PeerAuthorId, content, peer.PeerPublicKeySpkiBase64, peer.LastKnownNodeId, ct);
    }

    public Task SendTypingAsync(AuthorId peerAuthorId, bool isTyping, CancellationToken ct = default) =>
        _facade.SendTypingIndicatorAsync(peerAuthorId, isTyping, ct);

    public DateTimeOffset? GetLastSeen(AuthorId peerAuthorId)
    {
        if (_dm is null) return null;
        try
        {
            return _dm.GetActivityProfilesSnapshot().TryGetValue(peerAuthorId, out PeerActivityProfile? profile)
                   && profile.TotalSamples > 0
                ? profile.LastUpdatedUtc
                : null;
        }
        catch
        {
            return null;
        }
    }

    private void OnReceived(DirectMessageRecord record) => Post(() => MessageReceived?.Invoke(record));
    private void OnQueued(DirectMessageRecord record) => Post(() => MessageQueued?.Invoke(record));

    private void OnStatusChanged(Guid id, DirectMessageStatus status, DateTimeOffset? deliveredAt) =>
        Post(() => MessageStatusChanged?.Invoke(id, status, deliveredAt));

    private void OnTyping(TypingIndicatorPacket packet)
    {
        if (packet.RecipientAuthorId != _session.Profile.AuthorId) return;
        Post(() => TypingChanged?.Invoke(packet.SenderAuthorId, packet.IsTyping));
    }

    private void Post(Action action)
    {
        if (_ui is null) action();
        else _ui.Post(_ => action(), null);
    }

    private void Detach()
    {
        if (_dm is null) return;
        _dm.DirectMessageReceived -= OnReceived;
        _dm.MessageQueued -= OnQueued;
        _dm.MessageStatusChanged -= OnStatusChanged;
        _dm.TypingIndicatorReceived -= OnTyping;
        _dm = null;
    }

    public void Dispose() => Detach();
}
