using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using SignalTracker.Controllers;

namespace SignalTracker.Services;

// Keep page bodies off the managed heap between requests. Files are private to
// this process and deleted by Windows on close, including abnormal termination.
public sealed class NetworkLogSnapshot : IDisposable
{
    private static readonly MemoryCache Store = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private readonly FileStream file = new(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
        FileOptions.Asynchronous | FileOptions.DeleteOnClose);
    private readonly List<(long Start, long End)> ranges = new();
    private TaskCompletionSource<bool>[]? pending;
    private readonly CancellationTokenSource stop = new();
    private readonly long reservedMiB;
    private readonly SemaphoreSlim gate = new(1, 1);
    public int Total { get; }
    public string Version { get; }

    public NetworkLogSnapshot(int total, string version)
    {
        reservedMiB = Math.Max(1, (total * 2048L + 1048575) / 1048576);
        Total = total;
        Version = version;
    }

    public async Task AppendAsync(List<MapViewController.NetworkLogCacheRow> rows, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var start = file.Position = file.Length;
            await using (var gzip = new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true))
                await JsonSerializer.SerializeAsync(gzip, rows, cancellationToken: token);
            if (file.Position > reservedMiB * 1048576)
                throw new IOException("Network log snapshot exceeds reserved space.");
            ranges.Add((start, file.Position));
        }
        finally { gate.Release(); }
    }

    // The producer owns its database connection. Do not carry request-scoped
    // services or the first request's cancellation into subsequent pages.
    public void Start(int pages, Func<CancellationToken, Task> produce)
    {
        pending = Enumerable.Range(0, pages).Select(_ =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        stop.CancelAfter(TimeSpan.FromMinutes(10));
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await produce(stop.Token);
                    if (ranges.Count != pages) throw new InvalidDataException("Incomplete snapshot.");
                }
                catch (Exception ex)
                {
                    Trace.TraceError("Network log snapshot failed: {0}", ex.GetType().Name);
                    foreach (var signal in pending) signal.TrySetResult(false);
                }
            });
        }
    }

    public void MarkReady() => pending![ranges.Count - 1].TrySetResult(true);

    public async Task<List<MapViewController.NetworkLogCacheRow>> ReadAsync(int page, CancellationToken token)
    {
        if (page < 2) throw new ArgumentOutOfRangeException(nameof(page));
        if (pending != null)
        {
            if (page - 2 >= pending.Length) return new();
            if (!await pending[page - 2].Task.WaitAsync(token))
                throw new InvalidDataException("Snapshot interrupted. Reload from page 1.");
        }
        await gate.WaitAsync(token);
        try
        {
            if (page - 2 >= ranges.Count) return new();
            var (start, end) = ranges[page - 2];
            file.Position = start;
            var bytes = new byte[checked((int)(end - start))];
            await file.ReadExactlyAsync(bytes, token);
            using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
            return await JsonSerializer.DeserializeAsync<List<MapViewController.NetworkLogCacheRow>>(gzip,
                cancellationToken: token) ?? throw new InvalidDataException("Empty network log snapshot.");
        }
        finally { gate.Release(); }
    }

    public string Publish()
    {
        var id = Guid.NewGuid().ToString("N");
        var size = reservedMiB;
        var options = new MemoryCacheEntryOptions().SetSize(size)
            .SetSlidingExpiration(TimeSpan.FromMinutes(15)).SetAbsoluteExpiration(TimeSpan.FromHours(1))
            .RegisterPostEvictionCallback((_, value, _, _) => ((NetworkLogSnapshot)value!).Dispose());
        Store.Set(id, this, options);
        if (!Store.TryGetValue(id, out _)) throw new InvalidOperationException("Snapshot capacity exceeded.");
        return id;
    }

    public static NetworkLogSnapshot? Find(string id) => Store.Get<NetworkLogSnapshot>(id);

    public void Dispose()
    {
        stop.Cancel();
        gate.Wait();
        try { file.Dispose(); }
        finally { gate.Release(); }
    }
}
