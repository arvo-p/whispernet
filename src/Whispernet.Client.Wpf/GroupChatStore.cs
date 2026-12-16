using System.IO;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf;

/// <summary>Garde les messages de tous les groupes et les enregistre en SQLite.</summary>
public sealed class GroupChatStore : IDisposable
{
    private readonly WhispernetClientFacade _facade;
    private readonly ChatEventService _events;
    private readonly Dictionary<string, ChatRoomDagState> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private SqliteChatHistoryRepository? _repo;
    private GroupMeshService? _mesh;

    public event Action? Changed;

    public GroupChatStore(WhispernetClientFacade facade, ChatEventService events)
    {
        _facade = facade;
        _events = events;
    }

    public async Task InitializeAsync()
    {
        string root = WhispernetPaths.GetDataDirectory();
        Directory.CreateDirectory(root);
        var repo = new SqliteChatHistoryRepository(WhispernetPaths.GetChatHistoryDbPath(root));
        await repo.InitializeAsync();

        var saved = await repo.LoadAllEventsAsync();
        lock (_lock)
        {
            foreach (var room in saved.Select(x => x.Event).GroupBy(e => e.EffectiveChannelIdHex))
                _events.TryIngestBatch(Room(room.First().EffectiveChannelId), room, out _);
        }
        _repo = repo;

        _mesh = _facade.MeshService;
        if (_mesh is not null) _mesh.DagSyncBatchReceived += OnBatch;
        Changed?.Invoke();
    }

    private ChatRoomDagState Room(byte[] id)
    {
        string key = Convert.ToHexString(id);
        if (!_rooms.TryGetValue(key, out var room))
            _rooms[key] = room = new ChatRoomDagState(id);
        return room;
    }

    public IReadOnlyList<ChatEvent> History(ChannelId channel)
    {
        lock (_lock) return Room(channel.ToBytes()).SortedHistory.ToList();
    }

    public async Task SendAsync(GroupGovernanceState group, ChannelId channel, string text)
    {
        ChatRoomDagState room;
        lock (_lock) room = Room(channel.ToBytes());

        ChatEvent evt = await _facade.SendChannelMessageAsync(group, channel, room, text);
        if (_repo is not null)
            await _repo.UpsertEventAsync(evt, _facade.CurrentSession!.Profile.Username);
        Changed?.Invoke();
    }

    // Appelé par un thread réseau.
    private async void OnBatch(ChatDagSyncBatch batch)
    {
        try
        {
            var groups = await _facade.LoadSavedGroupsAsync();
            var group = groups.FirstOrDefault(g => g.GroupId.Value == batch.GroupId.Value);
            if (group is null) return;

            var accepted = batch.Events
                .Where(e => GroupGovernanceEngine.CanAuthorPost(group, e.GetAuthorId())
                    && group.CurrentManifest.HasChannel(new ChannelId(e.EffectiveChannelIdHex)))
                .ToList();

            foreach (var evt in accepted)
            {
                bool added;
                lock (_lock) added = _events.TryIngestEvent(Room(evt.EffectiveChannelId), evt, out _);
                if (added && _repo is not null) await _repo.UpsertEventAsync(evt);
            }
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    public void Dispose()
    {
        if (_mesh is not null) _mesh.DagSyncBatchReceived -= OnBatch;
    }
}
