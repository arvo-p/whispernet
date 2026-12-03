using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Whispernet.App.Messaging;

public enum AvatarKind
{
    Peer = 0,
    Group = 1
}

public sealed record AvatarGeneratorResult(byte[] Bytes, string Extension);

public interface IAvatarGenerator
{
    AvatarGeneratorResult? Generate(string seed, AvatarKind kind, int sizePx = 64);
}

/// <summary>
/// Optional, opt-in local avatar cache for peers and groups.
/// Disabled by default until activated by a UI via <see cref="Enable"/>.
/// </summary>
public sealed class AvatarCacheService
{
    private readonly ConcurrentDictionary<string, string> _cachedPaths = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<string?>> _inFlight = new(StringComparer.Ordinal);
    private readonly object _configLock = new();

    private IAvatarGenerator? _generator;
    private string? _avatarsDir;
    private int _sizePx = 64;

    public bool IsEnabled
    {
        get
        {
            lock (_configLock)
            {
                return _generator is not null && !string.IsNullOrWhiteSpace(_avatarsDir);
            }
        }
    }

    public event Action<AvatarKind, string>? AvatarReady;

    public void Enable(IAvatarGenerator generator, string cacheDirectory, int sizePx = 64)
    {
        ArgumentNullException.ThrowIfNull(generator);
        if (string.IsNullOrWhiteSpace(cacheDirectory))
        {
            throw new ArgumentException("Cache directory must not be empty.", nameof(cacheDirectory));
        }

        string avatarsDir = Path.Combine(cacheDirectory, "avatars");
        Directory.CreateDirectory(avatarsDir);

        // Clean up legacy DiceBear group_*.svg files now that groups use initial badges or custom icons.
        try
        {
            foreach (string staleSvg in Directory.EnumerateFiles(avatarsDir, "group_*.svg"))
            {
                File.Delete(staleSvg);
            }
        }
        catch
        {
        }

        lock (_configLock)
        {
            _generator = generator;
            _avatarsDir = avatarsDir;
            _sizePx = Math.Clamp(sizePx, 16, 512);
        }
    }

    public void Disable()
    {
        lock (_configLock)
        {
            _generator = null;
            _avatarsDir = null;
        }
        _cachedPaths.Clear();
    }

    public string? GetCachedAvatarPath(AvatarKind kind, string entityId)
    {
        if (string.IsNullOrWhiteSpace(entityId))
        {
            return null;
        }

        string key = BuildCacheKey(kind, entityId);
        if (_cachedPaths.TryGetValue(key, out string? existing) && File.Exists(existing))
        {
            return existing;
        }

        string? avatarsDir;
        lock (_configLock)
        {
            avatarsDir = _avatarsDir;
        }

        if (string.IsNullOrWhiteSpace(avatarsDir) || !Directory.Exists(avatarsDir))
        {
            return null;
        }

        string prefix = $"{key}.";
        foreach (string candidate in Directory.EnumerateFiles(avatarsDir, prefix + "*"))
        {
            if (candidate.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            _cachedPaths[key] = candidate;
            return candidate;
        }

        return null;
    }

    public void EnsureAvatarInBackground(AvatarKind kind, string entityId)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(entityId))
        {
            return;
        }
        _ = EnsureAvatarAsync(kind, entityId);
    }

    public Task<string?> EnsureAvatarAsync(AvatarKind kind, string entityId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entityId))
        {
            return Task.FromResult<string?>(null);
        }

        string? cached = GetCachedAvatarPath(kind, entityId);
        if (cached is not null)
        {
            return Task.FromResult<string?>(cached);
        }

        IAvatarGenerator? generator;
        string? avatarsDir;
        int sizePx;
        lock (_configLock)
        {
            generator = _generator;
            avatarsDir = _avatarsDir;
            sizePx = _sizePx;
        }

        if (generator is null || string.IsNullOrWhiteSpace(avatarsDir))
        {
            return Task.FromResult<string?>(null);
        }

        string key = BuildCacheKey(kind, entityId);
        return _inFlight.GetOrAdd(key, _ => GenerateAndStoreAsync(key, kind, entityId, generator, avatarsDir, sizePx, ct));
    }

    private async Task<string?> GenerateAndStoreAsync(
        string key,
        AvatarKind kind,
        string entityId,
        IAvatarGenerator generator,
        string avatarsDir,
        int sizePx,
        CancellationToken ct)
    {
        try
        {
            string? already = GetCachedAvatarPath(kind, entityId);
            if (already is not null)
            {
                return already;
            }

            AvatarGeneratorResult? result = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return generator.Generate(entityId, kind, sizePx);
            }, ct).ConfigureAwait(false);

            if (result is null || result.Bytes.Length == 0)
            {
                return null;
            }

            string ext = result.Extension.StartsWith('.') ? result.Extension : "." + result.Extension;
            string targetPath = Path.Combine(avatarsDir, key + ext);
            string tempPath = Path.Combine(avatarsDir, $"{key}.{Guid.NewGuid():N}.tmp");

            await File.WriteAllBytesAsync(tempPath, result.Bytes, ct).ConfigureAwait(false);
            File.Move(tempPath, targetPath, overwrite: true);

            _cachedPaths[key] = targetPath;
            AvatarReady?.Invoke(kind, entityId);
            return targetPath;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    public static string BuildCacheKey(AvatarKind kind, string entityId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(entityId));
        string shortHash = Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
        string kindPrefix = kind == AvatarKind.Group ? "group" : "peer";
        return $"{kindPrefix}_{shortHash}";
    }
}
