using SignalTracker.Models;

namespace SignalTracker.Services;

internal static class ProjectListCache
{
    public const string KeyPrefix = "projects-v3-map-valid-sessions";
    private const string VersionKey = "project-list-cache-version";
    private const int VersionTtlSeconds = 86400;

    public static async Task<string?> GetVersionAsync(RedisService? redis)
    {
        if (redis?.IsConnected != true)
            return null;

        var version = await redis.GetStringAsync(VersionKey);
        if (version != null)
            return version;

        version = Guid.NewGuid().ToString("N");
        var result = await redis.TrySetStringWhenNotExistsAsync(VersionKey, version, VersionTtlSeconds);
        return result switch
        {
            RedisSetWhenNotExistsResult.Set => version,
            RedisSetWhenNotExistsResult.AlreadyExists => await redis.GetStringAsync(VersionKey),
            _ => null
        };
    }

    public static async Task InvalidateAsync(RedisService? redis)
    {
        if (redis?.IsConnected == true)
            await redis.SetStringAsync(VersionKey, Guid.NewGuid().ToString("N"), VersionTtlSeconds);
    }
}
