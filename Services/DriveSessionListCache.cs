using System.Text.Json;
using SignalTracker.Models;

namespace SignalTracker.Services;

internal static class DriveSessionListCache
{
    private const string VersionKey = "drive-session-list-cache-version";
    private const int VersionTtlSeconds = 86400;
    private static long _localGeneration;
    private static string? _lastVersion;

    internal readonly record struct Snapshot(long LocalGeneration, string? Version, bool RedisAvailable)
    {
        public string RedisKey(string key) => $"{key}:version:{Version}";
        public string MemoryKey(string key) => $"{RedisKey(key)}:local:{LocalGeneration}";
    }

    public static async Task<Snapshot> ReadAsync(RedisService redis)
    {
        var generation = Volatile.Read(ref _localGeneration);
        var read = await redis.GetObjectWithStatusAsync<string>(VersionKey);
        if (read.Status == RedisCacheReadStatus.Miss)
        {
            var version = Guid.NewGuid().ToString("N");
            var result = await redis.TrySetStringWhenNotExistsAsync(VersionKey, JsonSerializer.Serialize(version), VersionTtlSeconds);
            if (result == RedisSetWhenNotExistsResult.Set)
                read = new(version, RedisCacheReadStatus.Hit);
            else if (result == RedisSetWhenNotExistsResult.AlreadyExists)
                read = await redis.GetObjectWithStatusAsync<string>(VersionKey);
        }

        if (read.Value != null)
            Volatile.Write(ref _lastVersion, read.Value);

        return new(generation, read.Value ?? Volatile.Read(ref _lastVersion), read.Value != null);
    }

    public static async Task InvalidateAsync(RedisService redis)
    {
        Interlocked.Increment(ref _localGeneration);
        if (redis.IsConnected)
            await redis.SetObjectAsync(VersionKey, Guid.NewGuid().ToString("N"), VersionTtlSeconds);
    }
}
