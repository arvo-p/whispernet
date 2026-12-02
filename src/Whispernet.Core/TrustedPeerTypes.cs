using System.Security.Cryptography;
using System.Text;

namespace Whispernet.Core;

/// <summary>
/// Relationship status between the local account and a peer in the trustedPeer graph.
/// </summary>
public enum TrustedPeerStatus
{
    None = 0,
    PendingOutgoing = 1,
    PendingIncoming = 2,
    Accepted = 3,
    Rejected = 4,
    Removed = 5
}

/// <summary>
/// Persistent and in-memory entry representing a peer in the local trustedPeer graph.
/// </summary>
public sealed record TrustedPeerEntry(
    AuthorId PeerAuthorId,
    string PeerPublicKeySpkiBase64,
    string DisplayName,
    NodeId? LastKnownNodeId,
    TrustedPeerStatus Status,
    ulong LogicalClock,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Signed trust request sent from one author to another.
/// </summary>
public sealed record TrustedPeerRequestPacket(
    Guid PacketUuid,
    AuthorId SenderAuthorId,
    AuthorId RecipientAuthorId,
    string SenderPublicKeySpkiBase64,
    string SenderDisplayName,
    NodeId? SenderNodeId,
    ulong LogicalClock,
    DateTimeOffset SentAtUtc,
    string SignatureBase64)
{
    public byte[] BuildSignableBytes()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write("WHISPERNET_TRUSTED_PEER_REQUEST_V1");
        bw.Write(PacketUuid.ToByteArray());
        bw.Write(SenderAuthorId.Value);
        bw.Write(RecipientAuthorId.Value);
        bw.Write(SenderPublicKeySpkiBase64);
        bw.Write(SenderDisplayName);
        bw.Write(SenderNodeId?.Value ?? string.Empty);
        bw.Write(LogicalClock);
        bw.Write(SentAtUtc.ToUnixTimeMilliseconds());
        bw.Flush();
        return ms.ToArray();
    }

    public string ComputePacketId()
        => Convert.ToHexStringLower(SHA256.HashData(BuildSignableBytes()));
}

/// <summary>
/// Signed accept or reject response to a trust request.
/// </summary>
public sealed record TrustedPeerResponsePacket(
    Guid PacketUuid,
    AuthorId SenderAuthorId,
    AuthorId RecipientAuthorId,
    string SenderPublicKeySpkiBase64,
    string SenderDisplayName,
    NodeId? SenderNodeId,
    bool Accepted,
    ulong LogicalClock,
    DateTimeOffset RespondedAtUtc,
    string SignatureBase64)
{
    public byte[] BuildSignableBytes()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write("WHISPERNET_TRUSTED_PEER_RESPONSE_V1");
        bw.Write(PacketUuid.ToByteArray());
        bw.Write(SenderAuthorId.Value);
        bw.Write(RecipientAuthorId.Value);
        bw.Write(SenderPublicKeySpkiBase64);
        bw.Write(SenderDisplayName);
        bw.Write(SenderNodeId?.Value ?? string.Empty);
        bw.Write(Accepted);
        bw.Write(LogicalClock);
        bw.Write(RespondedAtUtc.ToUnixTimeMilliseconds());
        bw.Flush();
        return ms.ToArray();
    }

    public string ComputePacketId()
        => Convert.ToHexStringLower(SHA256.HashData(BuildSignableBytes()));
}

/// <summary>
/// Signed removal notice sent when a user removes a trustedPeer.
/// </summary>
public sealed record TrustedPeerRemovePacket(
    Guid PacketUuid,
    AuthorId SenderAuthorId,
    AuthorId RecipientAuthorId,
    string SenderPublicKeySpkiBase64,
    ulong LogicalClock,
    DateTimeOffset RemovedAtUtc,
    string SignatureBase64)
{
    public byte[] BuildSignableBytes()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write("WHISPERNET_TRUSTED_PEER_REMOVE_V1");
        bw.Write(PacketUuid.ToByteArray());
        bw.Write(SenderAuthorId.Value);
        bw.Write(RecipientAuthorId.Value);
        bw.Write(SenderPublicKeySpkiBase64);
        bw.Write(LogicalClock);
        bw.Write(RemovedAtUtc.ToUnixTimeMilliseconds());
        bw.Flush();
        return ms.ToArray();
    }

    public string ComputePacketId()
        => Convert.ToHexStringLower(SHA256.HashData(BuildSignableBytes()));
}

/// <summary>
/// Signed acknowledgment confirming receipt of a TrustedPeerRequest, TrustedPeerResponse, or TrustedPeerRemove packet.
/// </summary>
public sealed record TrustedPeerPacketAck(
    Guid AckedPacketUuid,
    AuthorId SenderAuthorId,
    AuthorId RecipientAuthorId,
    string SenderPublicKeySpkiBase64,
    NodeId? SenderNodeId,
    DateTimeOffset AckedAtUtc,
    string SignatureBase64)
{
    public byte[] BuildSignableBytes()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write("WHISPERNET_TRUSTED_PEER_ACK_V1");
        bw.Write(AckedPacketUuid.ToByteArray());
        bw.Write(SenderAuthorId.Value);
        bw.Write(RecipientAuthorId.Value);
        bw.Write(SenderPublicKeySpkiBase64);
        bw.Write(SenderNodeId?.Value ?? string.Empty);
        bw.Write(AckedAtUtc.ToUnixTimeMilliseconds());
        bw.Flush();
        return ms.ToArray();
    }
}

/// <summary>
/// Signed daily private mutual-trustedPeer sync packet carrying ECDH-salted daily HMAC hashes of accepted trusted peers.
/// </summary>
public sealed record MutualTrustedPeerSyncPacket(
    Guid PacketUuid,
    AuthorId SenderAuthorId,
    AuthorId RecipientAuthorId,
    string SenderPublicKeySpkiBase64,
    NodeId? SenderNodeId,
    long DayIndex,
    IReadOnlyList<string> SaltedTrustedPeerHashesHex,
    DateTimeOffset SentAtUtc,
    string SignatureBase64)
{
    public byte[] BuildSignableBytes()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write("WHISPERNET_MUTUAL_TRUSTED_PEER_SYNC_V1");
        bw.Write(PacketUuid.ToByteArray());
        bw.Write(SenderAuthorId.Value);
        bw.Write(RecipientAuthorId.Value);
        bw.Write(SenderPublicKeySpkiBase64);
        bw.Write(SenderNodeId?.Value ?? string.Empty);
        bw.Write(DayIndex);
        bw.Write(SaltedTrustedPeerHashesHex.Count);
        foreach (string h in SaltedTrustedPeerHashesHex)
        {
            bw.Write(h);
        }
        bw.Write(SentAtUtc.ToUnixTimeMilliseconds());
        bw.Flush();
        return ms.ToArray();
    }
}

/// <summary>
/// Out-of-band trustedPeer invitation payload encoded inside <c>whispernet://trustedPeer/...</c> links.
/// </summary>
public sealed record TrustedPeerInvitationData(
    AuthorId AuthorId,
    string PublicKeySpkiBase64,
    string DisplayName,
    NodeId BootstrapNodeId);
