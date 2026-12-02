using System.Security.Cryptography;

namespace Whispernet.Core;

/// <summary>
/// Deterministic, I/O-free state machine validating and applying trust request, accept, reject, and remove transitions.
/// </summary>
public static class TrustedPeerGraphEngine
{
    public static bool TryValidateAuthorSpki(AuthorId expectedAuthorId, string spkiBase64, out byte[] spkiBytes, out string? error)
    {
        spkiBytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(spkiBase64))
        {
            error = "Missing SPKI public key.";
            return false;
        }

        try
        {
            spkiBytes = Convert.FromBase64String(spkiBase64);
        }
        catch (FormatException)
        {
            error = "Invalid Base64 SPKI public key.";
            return false;
        }

        var derived = new AuthorId(Convert.ToHexStringLower(SHA256.HashData(spkiBytes)));
        if (derived != expectedAuthorId)
        {
            error = $"SPKI hash ({derived}) does not match AuthorId ({expectedAuthorId}).";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryVerifyPacketSignature(
        AuthorId senderId,
        string senderSpkiBase64,
        byte[] signableBytes,
        string signatureBase64,
        GroupGovernanceEngine.SignatureVerifier verifySignature,
        out string? error)
    {
        if (!TryValidateAuthorSpki(senderId, senderSpkiBase64, out byte[] spkiBytes, out error))
        {
            return false;
        }

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(signatureBase64);
        }
        catch (FormatException)
        {
            error = "Invalid Base64 signature.";
            return false;
        }

        if (!verifySignature(spkiBytes, signableBytes, signature))
        {
            error = "Invalid cryptographic signature on trusted peer protocol packet.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryApplyIncomingRequest(
        TrustedPeerGraphState state,
        TrustedPeerRequestPacket packet,
        GroupGovernanceEngine.SignatureVerifier verifySignature,
        out bool autoAcceptedMutual,
        out string? error)
        => TryApplyIncomingRequest(state, packet, verifySignature, out autoAcceptedMutual, out _, out error);

    public static bool TryApplyIncomingRequest(
        TrustedPeerGraphState state,
        TrustedPeerRequestPacket packet,
        GroupGovernanceEngine.SignatureVerifier verifySignature,
        out bool autoAcceptedMutual,
        out bool isDuplicateRetry,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(packet);
        ArgumentNullException.ThrowIfNull(verifySignature);
        autoAcceptedMutual = false;
        isDuplicateRetry = false;

        if (packet.RecipientAuthorId != state.SelfAuthorId)
        {
            error = "TrustedPeerRequestPacket is not addressed to this account.";
            return false;
        }

        if (packet.SenderAuthorId == state.SelfAuthorId)
        {
            error = "Cannot send a trust request to self.";
            return false;
        }

        if (!TryVerifyPacketSignature(
                packet.SenderAuthorId,
                packet.SenderPublicKeySpkiBase64,
                packet.BuildSignableBytes(),
                packet.SignatureBase64,
                verifySignature,
                out error))
        {
            return false;
        }

        if (state.Entries.TryGetValue(packet.SenderAuthorId, out TrustedPeerEntry? existing))
        {
            // Simultaneous mutual trusted peer request: promote PendingOutgoing directly to Accepted
            if (existing.Status == TrustedPeerStatus.PendingOutgoing)
            {
                ulong clock = Math.Max(existing.LogicalClock, packet.LogicalClock) + 1;
                state.MaxLogicalClock = Math.Max(state.MaxLogicalClock, clock);
                state.Entries[packet.SenderAuthorId] = existing with
                {
                    PeerPublicKeySpkiBase64 = packet.SenderPublicKeySpkiBase64,
                    DisplayName = string.IsNullOrWhiteSpace(packet.SenderDisplayName) ? existing.DisplayName : packet.SenderDisplayName.Trim(),
                    LastKnownNodeId = packet.SenderNodeId ?? existing.LastKnownNodeId,
                    Status = TrustedPeerStatus.Accepted,
                    LogicalClock = clock,
                    UpdatedAtUtc = packet.SentAtUtc
                };
                autoAcceptedMutual = true;
                error = null;
                return true;
            }

            if (existing.Status == TrustedPeerStatus.Accepted)
            {
                state.Entries[packet.SenderAuthorId] = existing with
                {
                    LastKnownNodeId = packet.SenderNodeId ?? existing.LastKnownNodeId,
                    DisplayName = string.IsNullOrWhiteSpace(packet.SenderDisplayName) ? existing.DisplayName : packet.SenderDisplayName.Trim()
                };
                error = null;
                return true;
            }

            if (packet.LogicalClock <= existing.LogicalClock)
            {
                if (packet.LogicalClock == existing.LogicalClock &&
                    existing.Status == TrustedPeerStatus.PendingIncoming)
                {
                    isDuplicateRetry = true;
                }
                error = $"Stale TrustedPeerRequestPacket clock ({packet.LogicalClock} <= {existing.LogicalClock}).";
                return false;
            }
        }

        state.MaxLogicalClock = Math.Max(state.MaxLogicalClock, packet.LogicalClock);
        state.Entries[packet.SenderAuthorId] = new TrustedPeerEntry(
            PeerAuthorId: packet.SenderAuthorId,
            PeerPublicKeySpkiBase64: packet.SenderPublicKeySpkiBase64,
            DisplayName: string.IsNullOrWhiteSpace(packet.SenderDisplayName) ? packet.SenderAuthorId.Value : packet.SenderDisplayName.Trim(),
            LastKnownNodeId: packet.SenderNodeId,
            Status: TrustedPeerStatus.PendingIncoming,
            LogicalClock: packet.LogicalClock,
            UpdatedAtUtc: packet.SentAtUtc);

        error = null;
        return true;
    }

    public static bool TryApplyIncomingResponse(
        TrustedPeerGraphState state,
        TrustedPeerResponsePacket packet,
        GroupGovernanceEngine.SignatureVerifier verifySignature,
        out string? error)
        => TryApplyIncomingResponse(state, packet, verifySignature, out _, out error);

    public static bool TryApplyIncomingResponse(
        TrustedPeerGraphState state,
        TrustedPeerResponsePacket packet,
        GroupGovernanceEngine.SignatureVerifier verifySignature,
        out bool isDuplicateRetry,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(packet);
        ArgumentNullException.ThrowIfNull(verifySignature);
        isDuplicateRetry = false;

        if (packet.RecipientAuthorId != state.SelfAuthorId)
        {
            error = "TrustedPeerResponsePacket is not addressed to this account.";
            return false;
        }

        if (!TryVerifyPacketSignature(
                packet.SenderAuthorId,
                packet.SenderPublicKeySpkiBase64,
                packet.BuildSignableBytes(),
                packet.SignatureBase64,
                verifySignature,
                out error))
        {
            return false;
        }

        if (state.Entries.TryGetValue(packet.SenderAuthorId, out TrustedPeerEntry? existing) &&
            packet.LogicalClock <= existing.LogicalClock)
        {
            TrustedPeerStatus expectedStatus = packet.Accepted ? TrustedPeerStatus.Accepted : TrustedPeerStatus.Rejected;
            if (packet.LogicalClock == existing.LogicalClock && existing.Status == expectedStatus)
            {
                isDuplicateRetry = true;
            }
            error = $"Stale TrustedPeerResponsePacket clock ({packet.LogicalClock} <= {existing.LogicalClock}).";
            return false;
        }

        TrustedPeerStatus newStatus = packet.Accepted ? TrustedPeerStatus.Accepted : TrustedPeerStatus.Rejected;
        state.MaxLogicalClock = Math.Max(state.MaxLogicalClock, packet.LogicalClock);
        state.Entries[packet.SenderAuthorId] = new TrustedPeerEntry(
            PeerAuthorId: packet.SenderAuthorId,
            PeerPublicKeySpkiBase64: packet.SenderPublicKeySpkiBase64,
            DisplayName: string.IsNullOrWhiteSpace(packet.SenderDisplayName) ? packet.SenderAuthorId.Value : packet.SenderDisplayName.Trim(),
            LastKnownNodeId: packet.SenderNodeId ?? existing?.LastKnownNodeId,
            Status: newStatus,
            LogicalClock: packet.LogicalClock,
            UpdatedAtUtc: packet.RespondedAtUtc);

        error = null;
        return true;
    }

    public static bool TryApplyIncomingRemove(
        TrustedPeerGraphState state,
        TrustedPeerRemovePacket packet,
        GroupGovernanceEngine.SignatureVerifier verifySignature,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(packet);
        ArgumentNullException.ThrowIfNull(verifySignature);

        if (packet.RecipientAuthorId != state.SelfAuthorId)
        {
            error = "TrustedPeerRemovePacket is not addressed to this account.";
            return false;
        }

        if (!TryVerifyPacketSignature(
                packet.SenderAuthorId,
                packet.SenderPublicKeySpkiBase64,
                packet.BuildSignableBytes(),
                packet.SignatureBase64,
                verifySignature,
                out error))
        {
            return false;
        }

        if (state.Entries.TryGetValue(packet.SenderAuthorId, out TrustedPeerEntry? existing) &&
            packet.LogicalClock <= existing.LogicalClock)
        {
            error = $"Stale TrustedPeerRemovePacket clock ({packet.LogicalClock} <= {existing.LogicalClock}).";
            return false;
        }

        state.MaxLogicalClock = Math.Max(state.MaxLogicalClock, packet.LogicalClock);
        state.Entries[packet.SenderAuthorId] = new TrustedPeerEntry(
            PeerAuthorId: packet.SenderAuthorId,
            PeerPublicKeySpkiBase64: packet.SenderPublicKeySpkiBase64,
            DisplayName: existing?.DisplayName ?? packet.SenderAuthorId.Value,
            LastKnownNodeId: existing?.LastKnownNodeId,
            Status: TrustedPeerStatus.Removed,
            LogicalClock: packet.LogicalClock,
            UpdatedAtUtc: packet.RemovedAtUtc);

        error = null;
        return true;
    }

    public static bool TryVerifyAckSignature(
        TrustedPeerGraphState state,
        TrustedPeerPacketAck ack,
        GroupGovernanceEngine.SignatureVerifier verifySignature,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(ack);
        ArgumentNullException.ThrowIfNull(verifySignature);

        if (ack.RecipientAuthorId != state.SelfAuthorId)
        {
            error = "TrustedPeerPacketAck is not addressed to this account.";
            return false;
        }

        return TryVerifyPacketSignature(
            ack.SenderAuthorId,
            ack.SenderPublicKeySpkiBase64,
            ack.BuildSignableBytes(),
            ack.SignatureBase64,
            verifySignature,
            out error);
    }

    public static bool TryVerifyMutualTrustedPeerSyncSignature(
        TrustedPeerGraphState state,
        MutualTrustedPeerSyncPacket packet,
        GroupGovernanceEngine.SignatureVerifier verifySignature,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(packet);
        ArgumentNullException.ThrowIfNull(verifySignature);

        if (packet.RecipientAuthorId != state.SelfAuthorId)
        {
            error = "MutualTrustedPeerSyncPacket is not addressed to this account.";
            return false;
        }

        return TryVerifyPacketSignature(
            packet.SenderAuthorId,
            packet.SenderPublicKeySpkiBase64,
            packet.BuildSignableBytes(),
            packet.SignatureBase64,
            verifySignature,
            out error);
    }

    public static IReadOnlyList<AuthorId> PruneExpiredPendingOutgoing(
        TrustedPeerGraphState state,
        DateTimeOffset nowUtc,
        TimeSpan maxAge)
    {
        ArgumentNullException.ThrowIfNull(state);
        var expired = new List<AuthorId>();
        foreach ((AuthorId peerId, TrustedPeerEntry entry) in state.Entries)
        {
            if (entry.Status == TrustedPeerStatus.PendingOutgoing && nowUtc - entry.UpdatedAtUtc >= maxAge)
            {
                expired.Add(peerId);
            }
        }

        foreach (AuthorId peerId in expired)
        {
            state.Entries.Remove(peerId);
        }

        return expired;
    }

    public static ulong NextClock(TrustedPeerGraphState state, AuthorId peerAuthorId)
    {
        ulong peerClock = state.Entries.TryGetValue(peerAuthorId, out TrustedPeerEntry? existing)
            ? existing.LogicalClock
            : 0;
        ulong next = Math.Max(state.MaxLogicalClock, peerClock) + 1;
        state.MaxLogicalClock = next;
        return next;
    }
}
