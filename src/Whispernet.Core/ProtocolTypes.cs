using System.Text.Json;
using System.Text.Json.Serialization;

namespace Whispernet.Core;

/// <summary>
/// Identifiant unique d'un nœud (ex: EndpointId / clé publique Base32 Iroh).
/// </summary>
public readonly record struct NodeId(string Value)
{
    public override string ToString() => Value;
}

/// <summary>
/// Identifiant unique d'un message applicatif diffusé via Plumtree.
/// </summary>
public readonly record struct MsgId(string Value)
{
    public override string ToString() => Value;
}

/// <summary>
/// Identifiant cryptographique d'un auteur (SHA-256 hexadécimal de sa clé publique SPKI).
/// Indépendant du <see cref="NodeId"/> réseau.
/// </summary>
[JsonConverter(typeof(AuthorIdJsonConverter))]
public readonly record struct AuthorId(string Value)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Value) &&
        Value.Length == 64 &&
        Value.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public override string ToString() => Value;
}

public sealed class AuthorIdJsonConverter : JsonConverter<AuthorId>
{
    public override AuthorId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(reader.GetString() ?? string.Empty);

    public override void Write(Utf8JsonWriter writer, AuthorId value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);

    public override AuthorId ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(reader.GetString() ?? string.Empty);

    public override void WriteAsPropertyName(Utf8JsonWriter writer, AuthorId value, JsonSerializerOptions options)
        => writer.WritePropertyName(value.Value);
}

/// <summary>
/// Identifiant cryptographique d'un groupe (SHA-256 hexadécimal de la clé publique SPKI du créateur).
/// </summary>
public readonly record struct GroupId(string Value)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Value) &&
        Value.Length == 64 &&
        Value.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static GroupId FromOwnerPublicKeySpki(ReadOnlySpan<byte> ownerPublicKeySpki)
        => new(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(ownerPublicKeySpki)));

    public override string ToString() => Value;
}

/// <summary>
/// Identifiant cryptographique d'un canal à l'intérieur d'un groupe (SHA-256 hexadécimal de <c>"{groupId}:#{normalizedName}"</c>).
/// </summary>
[JsonConverter(typeof(ChannelIdJsonConverter))]
public readonly record struct ChannelId(string Value)
{
    public const string DefaultGeneralName = "general";

    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Value) &&
        Value.Length == 64 &&
        Value.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static string NormalizeName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            throw new ArgumentException("Channel name cannot be empty.", nameof(rawName));
        }

        string trimmed = rawName.Trim().TrimStart('#').Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Channel name cannot be empty.", nameof(rawName));
        }

        var sb = new System.Text.StringBuilder(trimmed.Length);
        foreach (char c in trimmed)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_')
            {
                sb.Append(c);
            }
            else if (char.IsWhiteSpace(c) && sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }

        string normalized = sb.ToString().Trim('-');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException($"Invalid channel name '{rawName}'.", nameof(rawName));
        }

        return normalized;
    }

    public static ChannelId FromGroupAndName(GroupId groupId, string rawName)
    {
        string normalized = NormalizeName(rawName);
        byte[] input = System.Text.Encoding.UTF8.GetBytes($"{groupId.Value}:#{normalized}");
        return new ChannelId(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(input)));
    }

    public static ChannelId DefaultGeneralFor(GroupId groupId)
        => FromGroupAndName(groupId, DefaultGeneralName);

    public byte[] ToBytes() => Convert.FromHexString(Value);

    public override string ToString() => Value;
}

public sealed class ChannelIdJsonConverter : JsonConverter<ChannelId>
{
    public override ChannelId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(reader.GetString() ?? string.Empty);

    public override void Write(Utf8JsonWriter writer, ChannelId value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);

    public override ChannelId ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(reader.GetString() ?? string.Empty);

    public override void WriteAsPropertyName(Utf8JsonWriter writer, ChannelId value, JsonSerializerOptions options)
        => writer.WritePropertyName(value.Value);
}

/// <summary>
/// Canal de discussion nommé appartenant à un groupe gouverné (ex: <c>#general</c> par défaut).
/// </summary>
public sealed record GroupChannel(
    ChannelId ChannelId,
    string Name,
    DateTimeOffset CreatedAtUtc)
{
    public string DisplayName => $"#{Name}";
}

/// <summary>
/// Rôle du nœud dans le réseau P2P (pair standard ou Point de Meeting 24/24 sur Raspberry Pi).
/// </summary>
public enum NodeRole
{
    Peer = 0,
    MeetingPoint = 1
}

/// <summary>
/// Runtime overlay state for a group, used to prevent connection saturation when a peer belongs to many groups.
/// </summary>
public enum GroupActivityState
{
    Hot = 0,
    Cold = 1
}

/// <summary>
/// Advertised connection availability of a peer for a group or daemon node.
/// </summary>
public enum PeerAvailabilityState
{
    /// <summary>Node/UI is active and accepts its full connection budget.</summary>
    Open = 0,
    /// <summary>Node is conserving connections (daemon-only / Cold); connecting peers should prefer Open peers once up to MaxHybernatingPeersInActiveView are present.</summary>
    HybernatingMode = 1
}

public enum GroupWirePacketKind
{
    None = 0,
    Chat = 1,
    JoinRequest = 2,
    RosterSync = 3,
    ModerationAction = 4,
    DagSyncRequest = 5,
    DagSyncBatch = 6,
    DirectMessage = 7,
    DirectMessageAck = 8,
    TypingIndicator = 9,
    DtnBundle = 10,
    DtnTagQuery = 11,
    TrustedPeerRequest = 12,
    TrustedPeerResponse = 13,
    TrustedPeerRemove = 14,
    OrganicAppPayload = 15,
    HashcashChallenge = 16,
    TrustedPeerPacketAck = 17,
    MutualTrustedPeerSync = 18,
    PeerAvailabilityNotice = 19,
    GroupPeerDiscoveryRequest = 20,
    GroupDigestSync = 21
}

public sealed record ReferredGroupPeer(
    NodeId NodeId,
    PeerAvailabilityState Availability);

public sealed record PeerAvailabilityNoticePacket(
    GroupId? GroupId,
    NodeId SenderNodeId,
    PeerAvailabilityState State,
    DateTimeOffset SentAtUtc,
    IReadOnlyList<ReferredGroupPeer>? SuggestedPeers = null);

public sealed record GroupPeerDiscoveryRequestPacket(
    GroupId GroupId,
    NodeId RequesterNodeId,
    DateTimeOffset SentAtUtc);

/// <summary>
/// Types de timers utilisés par l'orchestration Sans-I/O (HyParView + Plumtree).
/// </summary>
public abstract record TimerKind
{
    private TimerKind() { }

    /// <summary>Timer périodique HyParView déclenchant un Shuffle.</summary>
    public sealed record ShuffleTimer : TimerKind;

    /// <summary>Timer périodique Plumtree regroupant et envoyant les IHAVE en file Lazy.</summary>
    public sealed record LazyPushTimer : TimerKind;

    /// <summary>Timer ponctuel Plumtree avant d'envoyer un GRAFT pour un message manquant.</summary>
    public sealed record IHaveTimer(MsgId MessageId) : TimerKind;

    /// <summary>Timer de reconnexion périodique lorsque la Vue Active HyParView est vide.</summary>
    public sealed record ReconnectTimer : TimerKind;

    /// <summary>Timer périodique anti-îlots déclenchant un pont DHT pour fusionner d'éventuelles partitions réseau.</summary>
    public sealed record PartitionHealTimer : TimerKind;
}

/// <summary>
/// Entrée persistée dans le cache de pairs (Peer Cache) permettant à un nœud de se reconnecter
/// au réseau après un redémarrage ou une coupure réseau.
/// </summary>
public sealed record CachedPeerEntry(
    NodeId NodeId,
    NodeRole Role,
    string? EndpointTicket,
    DateTimeOffset LastSeenUtc,
    int SuccessCount = 0,
    int ConsecutiveFailures = 0,
    int TotalFailureCount = 0,
    DateTimeOffset? LastAttemptUtc = null)
{
    /// <summary>
    /// Un pair standard est considéré comme périmé (stale) si sa dernière activité dépasse <paramref name="maxAge"/>.
    /// Les Points de Meeting 24/24 (<see cref="NodeRole.MeetingPoint"/>) ne sont jamais périmés.
    /// </summary>
    public bool IsStale(DateTimeOffset nowUtc, TimeSpan maxAge)
        => Role != NodeRole.MeetingPoint && (nowUtc - LastSeenUtc) > maxAge;

    /// <summary>
    /// Détermine si ce pair doit être évincé du cache (dépassement du seuil d'échecs consécutifs ou TTL expiré).
    /// Les Points de Meeting 24/24 sont immunisés contre l'éviction automatique.
    /// </summary>
    public bool ShouldEvict(DateTimeOffset nowUtc, int maxConsecutiveFailures, TimeSpan maxAge)
        => Role != NodeRole.MeetingPoint
           && (ConsecutiveFailures >= maxConsecutiveFailures || IsStale(nowUtc, maxAge));

    /// <summary>
    /// Indique si le pair est actuellement en période de refroidissement (cooldown backoff) après un échec récent.
    /// </summary>
    public bool IsInCooldown(DateTimeOffset nowUtc, TimeSpan baseCooldown)
    {
        if (ConsecutiveFailures <= 0 || LastAttemptUtc is null)
        {
            return false;
        }

        int exponent = Math.Min(ConsecutiveFailures - 1, 6); // Plafonne le multiplicateur à 2^6 = 64x
        TimeSpan requiredCooldown = TimeSpan.FromTicks(baseCooldown.Ticks * (1L << exponent));
        return (nowUtc - LastAttemptUtc.Value) < requiredCooldown;
    }
}

/// <summary>
/// Messages réseau propres au protocole HyParView.
/// </summary>
public abstract record HyParViewMessage
{
    private HyParViewMessage() { }

    public sealed record Join(NodeId Sender, NodeRole Role = NodeRole.Peer) : HyParViewMessage;

    public sealed record ForwardJoin(NodeId NewNode, byte Ttl, NodeId Sender, NodeRole Role = NodeRole.Peer) : HyParViewMessage;

    public sealed record Neighbor(NodeId Sender, bool HighPriority, NodeRole Role = NodeRole.Peer) : HyParViewMessage;

    public sealed record NeighborAck(NodeId Sender, bool Accepted, NodeRole Role = NodeRole.Peer) : HyParViewMessage;

    public sealed record Disconnect(NodeId Sender) : HyParViewMessage;

    public sealed record Shuffle(NodeId Origin, IReadOnlyList<NodeId> Sample, byte Ttl, NodeId Sender) : HyParViewMessage;

    public sealed record ShuffleReply(NodeId Sender, IReadOnlyList<NodeId> Sample) : HyParViewMessage;
}

/// <summary>
/// Messages réseau propres au protocole Plumtree.
/// </summary>
public abstract record PlumtreeMessage
{
    private PlumtreeMessage() { }

    public sealed record Gossip(MsgId MessageId, uint Round, byte[] Payload) : PlumtreeMessage;

    public sealed record Prune : PlumtreeMessage;

    public sealed record IHave(IReadOnlyList<(MsgId MessageId, uint Round)> Entries) : PlumtreeMessage;

    public sealed record Graft(MsgId MessageId, uint Round) : PlumtreeMessage;
}

/// <summary>
/// Enveloppe globale des messages réseau échangés entre pairs.
/// </summary>
public abstract record NetworkMessage
{
    private NetworkMessage() { }

    public sealed record HyParView(HyParViewMessage Message) : NetworkMessage;

    public sealed record Plumtree(PlumtreeMessage Message) : NetworkMessage;
}

/// <summary>
/// Effets de bord (actions de sortie) produits par la couche Sans-I/O
/// et destinés à être exécutés par Whispernet.Transport.Iroh ou testés en mémoire.
/// </summary>
public abstract record OutAction
{
    private OutAction() { }

    /// <summary>
    /// Demande à la couche transport d'ouvrir une connexion vers Target.
    /// Si <paramref name="AllowDhtLookup"/> est vrai, la couche Iroh peut résoudre Target par son NodeId seul via Mainline DHT / Pkarr.
    /// </summary>
    public sealed record Connect(NodeId Target, bool AllowDhtLookup = true) : OutAction;

    /// <summary>Demande à la couche transport de fermer la connexion active vers Target.</summary>
    public sealed record CloseConnection(NodeId Target) : OutAction;

    /// <summary>Demande l'envoi d'un message protocolaire à Target.</summary>
    public sealed record Send(NodeId Target, NetworkMessage Message) : OutAction;

    /// <summary>Livre un message applicatif reçu à la couche supérieure (Whispernet.App.Messaging).</summary>
    public sealed record DeliverToApp(MsgId MessageId, byte[] Payload) : OutAction;

    /// <summary>Démarre ou redémarre un timer pour la durée indiquée.</summary>
    public sealed record StartTimer(TimerKind Timer, TimeSpan Duration) : OutAction;

    /// <summary>Annule un timer en cours.</summary>
    public sealed record CancelTimer(TimerKind Timer) : OutAction;

    /// <summary>Événement interne de couplage : un pair vient d'entrer dans la Vue Active HyParView.</summary>
    public sealed record NeighborUp(NodeId Peer, NodeRole Role = NodeRole.Peer) : OutAction;

    /// <summary>Événement interne de couplage : un pair vient de quitter la Vue Active HyParView.</summary>
    public sealed record NeighborDown(NodeId Peer) : OutAction;

    /// <summary>Trace de débogage produite par la couche Sans-I/O (état des vues, décisions prises, messages).</summary>
    public sealed record Log(ProtocolLogLevel Level, string Category, string Message) : OutAction;

    /// <summary>Demande à la couche de persistance (SQLite) de sauvegarder les entrées mises à jour et de supprimer les pairs évincés.</summary>
    public sealed record PersistPeerCache(
        IReadOnlyList<CachedPeerEntry> UpsertedEntries,
        IReadOnlyList<NodeId> EvictedNodes) : OutAction;

    /// <summary>Signale à l'application que tous les pairs du cache (ainsi que les Points de Meeting) sont actuellement injoignables.</summary>
    public sealed record PeerCacheExhausted(string Reason) : OutAction;
}

/// <summary>
/// Niveau de sévérité des traces de débogage Sans-I/O.
/// </summary>
public enum ProtocolLogLevel
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warning = 3,
    Error = 4
}
