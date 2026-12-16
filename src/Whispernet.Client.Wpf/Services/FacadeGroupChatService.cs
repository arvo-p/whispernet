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
    private readonly string _historyDbPath;
    private readonly object _gate = new();

    // Un DAG par salon, indexé par l'id hex du salon.
    private readonly Dictionary<string, ChatRoomDagState> _dags = new(StringComparer.OrdinalIgnoreCase);
    // Nom d'auteur enregistré avec chaque événement (id hex -> nom).
    private readonly Dictionary<string, string> _storedNames = new(StringComparer.OrdinalIgnoreCase);

    private SqliteChatHistoryRepository? _history;
    private Task? _hydrateTask;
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
        await EnsureHydratedAsync(ct);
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

        lock (_gate) return dag.SortedHistory.ToList();
    }

    public async Task<ChatEvent> SendAsync(GroupGovernanceState group, ChannelId channelId, string text, CancellationToken ct = default)
    {
        if (!IsAvailable)
            throw new InvalidOperationException("Le réseau n'est pas démarré : impossible d'envoyer un message.");

        await EnsureHydratedAsync(ct);
        ChatRoomDagState dag = GetDag(channelId);

        if (_mesh is { } mesh && !mesh.TryGetGroupGovernanceState(group.GroupId, out _)) mesh.RegisterGroup(group);

        ChatEvent evt = await _facade.SendChannelMessageAsync(group, channelId, dag, text, ct);
        await SaveAsync(evt, _session.Profile.Username);
        return evt;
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
            await EnsureHydratedAsync(CancellationToken.None);
            ChannelId channelId = batch.ChannelId ?? ChannelId.DefaultGeneralFor(batch.GroupId);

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

    private Task EnsureHydratedAsync(CancellationToken ct)
    {
        lock (_gate) return _hydrateTask ??= HydrateAsync(ct);
    }

    private async Task HydrateAsync(CancellationToken ct)
    {
        try
        {
            var repo = new SqliteChatHistoryRepository(_historyDbPath);
            await repo.InitializeAsync(ct);
            _history = repo;

            IReadOnlyList<(ChatEvent Event, string AuthorName)> all = await repo.LoadAllEventsAsync(ct);
            lock (_gate)
            {
                foreach (var group in all.GroupBy(x => x.Event.EffectiveChannelIdHex, StringComparer.OrdinalIgnoreCase))
                {
                    ChatRoomDagState dag = GetDagUnsafe(new ChannelId(group.Key));
                    _chatEvents.TryIngestBatch(dag, group.Select(x => x.Event), out _);
                    foreach (var (evt, name) in group)
                        if (!string.IsNullOrWhiteSpace(name)) _storedNames[evt.EventIdHex] = name;
                }
            }
        }
        catch
        {
            // Pas d'historique lisible : on démarre avec des salons vides.
        }
    }

    private async Task SaveAsync(ChatEvent evt, string authorName)
    {
        if (_history is null) return;
        try { await _history.UpsertEventAsync(evt, authorName); }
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
