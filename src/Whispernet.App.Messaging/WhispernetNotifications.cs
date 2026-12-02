using Whispernet.Core;

namespace Whispernet.App.Messaging;

public enum NotificationKind
{
    NewMessage = 0,
    TrustedPeerRequest = 1,
    GroupJoinRequest = 2
}

/// <summary>
/// High-level notification emitted by <see cref="WhispernetClientFacade"/> for UIs or desktop/app integrations.
/// </summary>
public sealed record WhispernetNotification(
    Guid Id,
    NotificationKind Kind,
    string Title,
    string Body,
    DateTimeOffset CreatedAtUtc,
    string? GroupId = null,
    string? ChannelId = null,
    AuthorId? PeerAuthorId = null);

/// <summary>
/// Pure helper that decides whether an incoming message belongs at the newest head (top)
/// of a conversation or was backfilled into the middle of history.
/// </summary>
public static class NotificationEvaluator
{
    /// <summary>
    /// Returns true only if at least one newly inserted <see cref="ChatEvent"/> (not authored by <paramref name="selfAuthorId"/>)
    /// lands after the previous newest event in <paramref name="sortedAfter"/> (i.e. at the top/head of history, not in the middle).
    /// </summary>
    public static bool IsHeadMessageInsertion(
        IReadOnlyList<ChatEvent> sortedBefore,
        IReadOnlyList<ChatEvent> sortedAfter,
        IReadOnlyCollection<ChatEvent> newlyInserted,
        AuthorId? selfAuthorId,
        out ChatEvent? headEvent)
    {
        headEvent = null;
        if (newlyInserted.Count == 0 || sortedAfter.Count == 0)
        {
            return false;
        }

        var insertedIds = new HashSet<string>(
            newlyInserted.Select(static e => e.EventIdHex),
            StringComparer.OrdinalIgnoreCase);

        int prevHeadIndexInAfter = -1;
        if (sortedBefore.Count > 0)
        {
            string prevHeadId = sortedBefore[^1].EventIdHex;
            for (int i = sortedAfter.Count - 1; i >= 0; i--)
            {
                if (sortedAfter[i].EventIdHex.Equals(prevHeadId, StringComparison.OrdinalIgnoreCase))
                {
                    prevHeadIndexInAfter = i;
                    break;
                }
            }
        }

        // Only consider events placed strictly after the previous head event
        for (int i = sortedAfter.Count - 1; i > prevHeadIndexInAfter; i--)
        {
            ChatEvent candidate = sortedAfter[i];
            if (!insertedIds.Contains(candidate.EventIdHex))
            {
                continue;
            }

            if (selfAuthorId is AuthorId self && candidate.GetAuthorId() == self)
            {
                continue;
            }

            headEvent = candidate;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true only if an incoming 1-on-1 DM is newer than (or equal to) the latest message in the thread.
    /// </summary>
    public static bool IsHeadDirectMessage(
        IReadOnlyList<DirectMessageRecord> existingThread,
        DirectMessageRecord incoming)
    {
        if (incoming.IsOutgoing)
        {
            return false;
        }

        if (existingThread.Count == 0)
        {
            return true;
        }

        DateTimeOffset latestUtc = existingThread.Max(static m => m.SentAtUtc);
        return incoming.SentAtUtc >= latestUtc;
    }
}
