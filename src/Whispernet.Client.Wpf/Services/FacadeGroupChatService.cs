using System.Text;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Services;

/// <summary>Implémentation de <see cref="IGroupChatService"/> au-dessus de la façade et du GroupMeshService.</summary>
public sealed class FacadeGroupChatService : IGroupChatService, IDisposable
{
    private readonly WhispernetClientFacade _facade;
    private readonly ChatEventService _chatEvents;
    private readonly AccountSession _session;
    private readonly SynchronizationContext? _ui;
    private readonly string _dataRoot;
    private readonly string _historyDbPath;
    private readonly object _gate = new();

    // Un DAG par salon, indexé par l'id hex du salon.
    private readonly Dictionary<string, ChatRoomDagState> _dags = new(StringComparer.OrdinalIgnoreCase);
    // Salons déjà hydratés depuis la façade (LoadChannelMessagesAsync).
    private readonly HashSet<string> _hydratedChannels = new(StringComparer.OrdinalIgnoreCase);
    // Nom d'auteur enregistré avec chaque événement (id hex -> nom).
    private readonly Dictionary<string, string> _storedNames = new(StringComparer.OrdinalIgnoreCase);

    private SqliteChatHistoryRepository? _history;
    private GroupMeshService? _mesh;

    public event Action<GroupId, ChannelId, IReadOnlyList<ChatEvent>>? MessagesAdded;
    public event Action<GroupId, ChannelId, ChatEvent>? HeadMessageReceived;

    public FacadeGroupChatService(WhispernetClientFacade facade, ChatEventService chatEvents,
        AccountSession session, string dataRoot)
    {
        _facade = facade;
        _chatEvents = chatEvents;
        _session = session;
        _ui = SynchronizationContext.Current;
        _dataRoot = dataRoot;
        _historyDbPath = WhispernetPaths.GetChatHistoryDbPath(dataRoot);
        AttachToRuntime();
    }

    public bool IsAvailable => _facade.MeshService is not null;

    /// <summary>Se branche sur le GroupMeshService courant. À rappeler si le runtime réseau est redémarré.</summary>
    public void AttachToRuntime()
    {
        GroupMeshService? current = _facade.MeshService;
        if (ReferenceEquals(current, _mesh)) return;

        Detach();
        _mesh = current;
        if (_mesh is null) return;
        _mesh.DagSyncBatchReceived += OnDagSyncBatchReceived;
        _mesh.DagSyncRequestReceived += OnDagSyncRequestReceived;
    }

    public async Task<IReadOnlyList<ChatEvent>> OpenChannelAsync(GroupGovernanceState group, ChannelId channelId, CancellationToken ct = default)
    {
        await EnsureChannelHydratedAsync(channelId, ct);
        ChatRoomDagState dag = GetDag(channelId);

        GroupMeshService? mesh = _mesh;
        if (mesh is not null)
        {
            // Les groupes chargés depuis le coffre ne sont pas forcément enregistrés sur le maillage.
            if (!mesh.TryGetGroupGovernanceState(group.GroupId, out _)) mesh.RegisterGroup(group);

            // Demande les messages manquants aux meilleurs pairs du groupe (en arrière-plan).
            foreach (NodeId peer in mesh.GetPreferredSyncPeers(group.GroupId))
            {
                _ = SafeAsync(() => mesh.SendDagSyncRequestAsync(peer, group.GroupId, dag, ct, channelId));
            }
        }

        lock (_gate) return _facade.GetChannelMessages(dag).Select(static m => m.RawEvent).ToList();
    }

    public async Task<ChatEvent> SendAsync(GroupGovernanceState group, ChannelId channelId, string text, CancellationToken ct = default)
    {
        if (!IsAvailable)
            throw new InvalidOperationException("Le réseau n'est pas démarré : impossible d'envoyer un message.");

        await EnsureChannelHydratedAsync(channelId, ct);
        ChatRoomDagState dag = GetDag(channelId);

        if (_mesh is { } mesh && !mesh.TryGetGroupGovernanceState(group.GroupId, out _)) mesh.RegisterGroup(group);

        // SendChannelMessageAsync persiste déjà l'événement dans chat_history.db via la façade.
        return await _facade.SendChannelMessageAsync(group, channelId, dag, text, ct);
    }

    public string GetAuthorName(GroupGovernanceState group, ChatEvent evt)
    {
        AuthorId author = evt.GetAuthorId();
        if (author == _session.Profile.AuthorId) return _session.Profile.Username;
        if (group.KnownAuthorNames.TryGetValue(author, out string? known) && !string.IsNullOrWhiteSpace(known)) return known;
        lock (_gate)
        {
            if (_storedNames.TryGetValue(evt.EventIdHex, out string? stored) && !string.IsNullOrWhiteSpace(stored)) return stored;
        }
        return author.Value.Length > 10 ? $"{author.Value[..10]}…" : author.Value;
    }

    public static string GetText(ChatEvent evt) => Encoding.UTF8.GetString(evt.Payload);

    // ------------------------------------------------------------------ réception réseau

    private async void OnDagSyncBatchReceived(ChatDagSyncBatch batch)
    {
        try
        {
            ChannelId channelId = batch.ChannelId ?? ChannelId.DefaultGeneralFor(batch.GroupId);
            await EnsureChannelHydratedAsync(channelId, CancellationToken.None);

            List<ChatEvent> added;
            ChatEvent? head = null;
            bool isHead;
            lock (_gate)
            {
                ChatRoomDagState dag = GetDagUnsafe(channelId);
                var before = dag.SortedHistory.ToList();
                var knownIds = new HashSet<string>(dag.EventsById.Keys, StringComparer.OrdinalIgnoreCase);

                _chatEvents.TryIngestBatch(dag, batch.Events, out _);

                added = dag.SortedHistory.Where(e => !knownIds.Contains(e.EventIdHex)).ToList();
                isHead = added.Count > 0 && NotificationEvaluator.IsHeadMessageInsertion(
                    before, dag.SortedHistory.ToList(), added, _session.Profile.AuthorId, out head);
            }

            if (added.Count == 0) return;
            foreach (ChatEvent evt in added) await SaveAsync(evt, string.Empty);

            Post(() =>
            {
                MessagesAdded?.Invoke(batch.GroupId, channelId, added);
                if (isHead && head is not null) HeadMessageReceived?.Invoke(batch.GroupId, channelId, head);
            });
        }
        catch
        {
            // Lot invalide ou base indisponible : on ignore, la prochaine synchro réessaiera.
        }
    }

    private void OnDagSyncRequestReceived(ChatDagSyncRequest request)
    {
        GroupMeshService? mesh = _mesh;
        if (mesh is null) return;

        ChannelId channelId = request.ChannelId ?? ChannelId.DefaultGeneralFor(request.GroupId);
        ChatRoomDagState? dag;
        lock (_gate) _dags.TryGetValue(channelId.Value, out dag);
        if (dag is null) return; // salon jamais ouvert ici : rien à partager

        _ = SafeAsync(() => mesh.StreamTopologicalSliceAsync(
            request.RequesterNodeId, request.GroupId, dag, request.KnownHeadIds,
            channelId: channelId, maxMessages: request.MaxMessages, sinceTimestampMs: request.SinceTimestampMs));
    }

    // ------------------------------------------------------------------ historique

    private async Task EnsureChannelHydratedAsync(ChannelId channelId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_hydratedChannels.Contains(channelId.Value)) return;
        }

        try
        {
            IReadOnlyList<ChannelMessageItem> persisted =
                await _facade.LoadChannelMessagesAsync(channelId, _dataRoot, ct);

            lock (_gate)
            {
                if (_hydratedChannels.Contains(channelId.Value)) return;
                ChatRoomDagState dag = GetDagUnsafe(channelId);
                _chatEvents.TryIngestBatch(dag, persisted.Select(static m => m.RawEvent), out _);
                foreach (ChannelMessageItem item in persisted)
                {
                    if (!string.IsNullOrWhiteSpace(item.AuthorName))
                    {
                        _storedNames[item.EventIdHex] = item.AuthorName;
                    }
                }
                _hydratedChannels.Add(channelId.Value);
            }
        }
        catch
        {
            // Pas d'historique lisible : on démarre avec un salon vide.
        }
    }

    private async Task SaveAsync(ChatEvent evt, string authorName)
    {
        try
        {
            if (_history is null)
            {
                var repo = new SqliteChatHistoryRepository(_historyDbPath);
                await repo.InitializeAsync();
                _history = repo;
            }
            await _history.UpsertEventAsync(evt, authorName);
        }
        catch { /* l'historique local est best-effort */ }
    }

    private ChatRoomDagState GetDag(ChannelId channelId)
    {
        lock (_gate) return GetDagUnsafe(channelId);
    }

    private ChatRoomDagState GetDagUnsafe(ChannelId channelId)
    {
        if (!_dags.TryGetValue(channelId.Value, out ChatRoomDagState? dag))
        {
            dag = new ChatRoomDagState(channelId.ToBytes());
            _dags[channelId.Value] = dag;
        }
        return dag;
    }

    private static async Task SafeAsync(Func<Task> action)
    {
        try { await action(); }
        catch { /* pair injoignable : sans importance */ }
    }

    private void Post(Action action)
    {
        if (_ui is null) action();
        else _ui.Post(_ => action(), null);
    }

    private void Detach()
    {
        if (_mesh is null) return;
        _mesh.DagSyncBatchReceived -= OnDagSyncBatchReceived;
        _mesh.DagSyncRequestReceived -= OnDagSyncRequestReceived;
        _mesh = null;
    }

    public void Dispose() => Detach();
}
