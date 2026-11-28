using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;

namespace Whispernet.Core;

public enum TrafficClass
{
    HumanMessage = 0,
    EphemeralControl = 1,
    BulkSync = 2,
    UnsolicitedRequest = 3,
    DtnRelay = 4
}

/// <summary>
/// Memory-hard Hashcash Proof-of-Work stamp bound to a specific message/request context.
/// </summary>
public sealed record HashcashStamp(
    ulong Nonce,
    int DifficultyBits,
    long IssuedAtUnixMs,
    string ContextBindingHex);

/// <summary>
/// Challenge returned to a peer that exceeded its normal free traffic quota.
/// </summary>
public sealed record HashcashChallengePacket(
    Guid ChallengeId,
    TrafficClass TrafficClass,
    int RequiredDifficultyBits,
    string ChallengeSalt,
    DateTimeOffset ExpiresAtUtc,
    string Reason);

public sealed record PeerRateLimitDecision(
    bool Allowed,
    int RequiredDifficultyBits,
    string? Reason);

public sealed record TrafficClassPolicy(
    int FreeQuota,
    TimeSpan Window,
    int BaseDifficultyBits,
    int StepBitsPerExcess,
    int MaxDifficultyBits);

public sealed class PeerTrafficWindow
{
    public DateTimeOffset WindowStartUtc { get; set; } = DateTimeOffset.MinValue;
    public int CountInWindow { get; set; }
    public int ViolationPenalty { get; set; }
    public double EwmaMsgsPerMinute { get; set; }
}

public sealed class HashcashRateLimiterState
{
    public Dictionary<(string PeerKey, TrafficClass Class), PeerTrafficWindow> Windows { get; } = new();
    public Dictionary<string, int> InvalidSignaturePenalties { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Pure, Sans-I/O memory-hard Hashcash solver, verifier, and exponential rate limiter.
/// Uses Balloon-style data-dependent scratchpad mixing so specialized compute/shift-add/CORDIC
/// pipelines do not gain an asymmetric hardware advantage over standard CPUs.
/// </summary>
public static class HashcashRateLimiterEngine
{
    public const int ScratchpadBlocks = 256; // 256 * 32 = 8 KiB scratchpad
    public const int MixingRounds = 1;
    public const int MaxDifficultyBitsCap = 24;

    public static TrafficClassPolicy GetDefaultPolicy(TrafficClass trafficClass) => trafficClass switch
    {
        TrafficClass.HumanMessage => new TrafficClassPolicy(
            FreeQuota: 8,
            Window: TimeSpan.FromSeconds(10),
            BaseDifficultyBits: 4,
            StepBitsPerExcess: 2,
            MaxDifficultyBits: MaxDifficultyBitsCap),
        TrafficClass.EphemeralControl => new TrafficClassPolicy(
            FreeQuota: 6,
            Window: TimeSpan.FromSeconds(10),
            BaseDifficultyBits: 0,
            StepBitsPerExcess: 0,
            MaxDifficultyBits: 0),
        TrafficClass.BulkSync => new TrafficClassPolicy(
            FreeQuota: 40,
            Window: TimeSpan.FromSeconds(10),
            BaseDifficultyBits: 4,
            StepBitsPerExcess: 2,
            MaxDifficultyBits: 20),
        TrafficClass.UnsolicitedRequest => new TrafficClassPolicy(
            FreeQuota: 2,
            Window: TimeSpan.FromSeconds(60),
            BaseDifficultyBits: 6,
            StepBitsPerExcess: 2,
            MaxDifficultyBits: MaxDifficultyBitsCap),
        TrafficClass.DtnRelay => new TrafficClassPolicy(
            FreeQuota: 15,
            Window: TimeSpan.FromSeconds(10),
            BaseDifficultyBits: 6,
            StepBitsPerExcess: 2,
            MaxDifficultyBits: MaxDifficultyBitsCap),
        _ => new TrafficClassPolicy(8, TimeSpan.FromSeconds(10), 4, 2, MaxDifficultyBitsCap)
    };

    /// <summary>
    /// Computes a memory-hard 256-bit hash using Balloon-style sequential fill + data-dependent random mixing.
    /// </summary>
    public static byte[] ComputeMemoryHardHash(string contextBindingHex, long issuedAtUnixMs, ulong nonce)
    {
        byte[] scratchpad = new byte[ScratchpadBlocks * 32];
        byte[] result = new byte[32];
        ComputeMemoryHardHashInto(contextBindingHex, issuedAtUnixMs, nonce, scratchpad, result);
        return result;
    }

    private static void ComputeMemoryHardHashInto(
        string contextBindingHex,
        long issuedAtUnixMs,
        ulong nonce,
        byte[] scratchpad,
        Span<byte> output)
    {
        Span<byte> seedInput = stackalloc byte[256];
        int prefixLen = Encoding.UTF8.GetBytes($"{contextBindingHex}:{issuedAtUnixMs}:", seedInput);
        Utf8.TryWrite(seedInput[prefixLen..], $"{nonce}", out int nonceLen);
        Span<byte> stepBuf = stackalloc byte[36];
        Span<byte> mixBuf = stackalloc byte[64];

        // 1. Seed block 0
        SHA256.HashData(seedInput[..(prefixLen + nonceLen)], scratchpad.AsSpan(0, 32));

        // 2. Sequential dependency fill
        for (int i = 1; i < ScratchpadBlocks; i++)
        {
            scratchpad.AsSpan((i - 1) * 32, 32).CopyTo(stepBuf[..32]);
            BinaryPrimitives.WriteInt32LittleEndian(stepBuf[32..36], i);
            SHA256.HashData(stepBuf, scratchpad.AsSpan(i * 32, 32));
        }

        // 3. Data-dependent random memory mixing rounds
        Span<byte> acc = stackalloc byte[32];
        scratchpad.AsSpan((ScratchpadBlocks - 1) * 32, 32).CopyTo(acc);

        for (int r = 0; r < MixingRounds; r++)
        {
            for (int i = 0; i < ScratchpadBlocks; i++)
            {
                uint randIdx = BinaryPrimitives.ReadUInt32LittleEndian(acc) % ScratchpadBlocks;
                acc.CopyTo(mixBuf[..32]);
                scratchpad.AsSpan((int)randIdx * 32, 32).CopyTo(mixBuf[32..64]);
                SHA256.HashData(mixBuf, scratchpad.AsSpan(i * 32, 32));
                scratchpad.AsSpan(i * 32, 32).CopyTo(acc);
            }
        }

        acc.CopyTo(output);
    }

    public static int CountLeadingZeroBits(ReadOnlySpan<byte> hash)
    {
        int bits = 0;
        for (int i = 0; i < hash.Length; i++)
        {
            byte b = hash[i];
            if (b == 0)
            {
                bits += 8;
                continue;
            }
            for (int bit = 7; bit >= 0; bit--)
            {
                if ((b & (1 << bit)) == 0)
                    bits++;
                else
                    return bits;
            }
        }
        return bits;
    }

    public static HashcashStamp Solve(
        string contextBindingHex,
        int requiredBits,
        long issuedAtUnixMs,
        CancellationToken ct = default)
    {
        if (requiredBits <= 0)
        {
            return new HashcashStamp(0, 0, issuedAtUnixMs, contextBindingHex);
        }

        byte[] scratchpad = new byte[ScratchpadBlocks * 32];
        Span<byte> hash = stackalloc byte[32];
        ulong nonce = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ComputeMemoryHardHashInto(contextBindingHex, issuedAtUnixMs, nonce, scratchpad, hash);
            if (CountLeadingZeroBits(hash) >= requiredBits)
            {
                return new HashcashStamp(nonce, requiredBits, issuedAtUnixMs, contextBindingHex);
            }
            nonce++;
        }
    }

    public static bool VerifyStamp(
        HashcashStamp stamp,
        string expectedContextBindingHex,
        int requiredBits,
        DateTimeOffset nowUtc,
        TimeSpan maxAge)
    {
        if (requiredBits <= 0)
        {
            return true;
        }

        if (!string.Equals(stamp.ContextBindingHex, expectedContextBindingHex, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        DateTimeOffset issuedAt = DateTimeOffset.FromUnixTimeMilliseconds(stamp.IssuedAtUnixMs);
        if (nowUtc - issuedAt > maxAge || issuedAt - nowUtc > TimeSpan.FromMinutes(2))
        {
            return false;
        }

        byte[] hash = ComputeMemoryHardHash(stamp.ContextBindingHex, stamp.IssuedAtUnixMs, stamp.Nonce);
        return CountLeadingZeroBits(hash) >= requiredBits;
    }

    public static void RecordInvalidSignature(HashcashRateLimiterState state, string peerKey, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.InvalidSignaturePenalties.TryGetValue(peerKey, out int cur);
        state.InvalidSignaturePenalties[peerKey] = Math.Min(10, cur + 2);
    }

    public static PeerRateLimitDecision Evaluate(
        HashcashRateLimiterState state,
        string peerKey,
        TrafficClass trafficClass,
        HashcashStamp? stamp,
        string contextBindingHex,
        DateTimeOffset nowUtc,
        TrafficClassPolicy? customPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        TrafficClassPolicy policy = customPolicy ?? GetDefaultPolicy(trafficClass);
        var key = (peerKey, trafficClass);

        if (!state.Windows.TryGetValue(key, out PeerTrafficWindow? win))
        {
            win = new PeerTrafficWindow { WindowStartUtc = nowUtc };
            state.Windows[key] = win;
        }

        if ((nowUtc - win.WindowStartUtc) >= policy.Window)
        {
            double windowMins = Math.Max(0.01, policy.Window.TotalMinutes);
            double instantRate = win.CountInWindow / windowMins;
            win.EwmaMsgsPerMinute = (0.3 * instantRate) + (0.7 * win.EwmaMsgsPerMinute);
            win.WindowStartUtc = nowUtc;
            win.CountInWindow = 0;
            if (win.ViolationPenalty > 0)
            {
                win.ViolationPenalty--;
            }
        }

        win.CountInWindow++;
        state.InvalidSignaturePenalties.TryGetValue(peerKey, out int sigPenalty);
        int excess = Math.Max(0, win.CountInWindow - policy.FreeQuota) + win.ViolationPenalty + sigPenalty;

        if (excess == 0)
        {
            return new PeerRateLimitDecision(Allowed: true, RequiredDifficultyBits: 0, Reason: null);
        }

        if (policy.MaxDifficultyBits <= 0)
        {
            return new PeerRateLimitDecision(Allowed: false, RequiredDifficultyBits: 0, Reason: $"Rate limit exceeded for {trafficClass}.");
        }

        int requiredBits = Math.Min(
            policy.MaxDifficultyBits,
            policy.BaseDifficultyBits + ((excess - 1) * policy.StepBitsPerExcess));

        if (stamp is not null &&
            VerifyStamp(stamp, contextBindingHex, requiredBits, nowUtc, TimeSpan.FromMinutes(5)))
        {
            return new PeerRateLimitDecision(Allowed: true, RequiredDifficultyBits: requiredBits, Reason: null);
        }

        win.ViolationPenalty = Math.Min(8, win.ViolationPenalty + 1);
        return new PeerRateLimitDecision(
            Allowed: false,
            RequiredDifficultyBits: requiredBits,
            Reason: $"Hashcash PoW required ({requiredBits} bits) for {trafficClass} (excess={excess}).");
    }
}
