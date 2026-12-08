using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace TestProject.FileBrowser;

/// <summary>
/// Shares and remembers folder-size scans, the most expensive thing the API does.
/// <list type="bullet">
///   <item>Concurrent requests for the same folder wait on one scan instead of starting their own.</item>
///   <item>A result is reused for <see cref="FileBrowserOptions.FolderSizeCacheDuration"/>.</item>
///   <item>Every change made through the API invalidates the folders it affects, so the browser's own
///         uploads and deletes show up immediately; changes made by other programs show up within the TTL.</item>
/// </list>
/// </summary>
public sealed class FolderSizeCache {
    // Lazy so that only the entry that wins the race into the dictionary ever starts scanning.
    private sealed record Entry(Lazy<Task<FolderSizes>> Scan, DateTime StartedUtc);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(PathResolver.PathComparer);
    private readonly PathResolver _paths;
    private readonly FileBrowserOptions _options;
    private readonly TimeProvider _clock;

    public FolderSizeCache(PathResolver paths, IOptions<FileBrowserOptions> options, TimeProvider clock) {
        _paths = paths;
        _options = options.Value;
        _clock = clock;
    }

    /// <summary>
    /// Returns the sizes of <paramref name="virtualPath"/>. Cancelling <paramref name="requestAborted"/> only stops
    /// this caller from waiting: the scan keeps going for others (bounded by <see cref="FileBrowserOptions.FolderSizeTimeout"/>).
    /// </summary>
    public Task<FolderSizes> GetAsync(string virtualPath, CancellationToken requestAborted) {
        var key = PathResolver.Normalize(virtualPath);
        var physical = _paths.ToPhysical(key);
        if (!Directory.Exists(physical)) {
            throw FileBrowserException.NotFound(key);
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        while (true) {
            if (_entries.TryGetValue(key, out var existing)) {
                var fresh = now - existing.StartedUtc < _options.FolderSizeCacheDuration;
                if (fresh && !existing.Scan.Value.IsFaulted) {
                    return existing.Scan.Value.WaitAsync(requestAborted);
                }
                // Stale: replace it, unless another request already did.
                var replacement = NewEntry(physical, key, now);
                if (_entries.TryUpdate(key, replacement, existing)) {
                    return replacement.Scan.Value.WaitAsync(requestAborted);
                }
                continue;
            }

            var created = NewEntry(physical, key, now);
            if (_entries.TryAdd(key, created)) {
                return created.Scan.Value.WaitAsync(requestAborted);
            }
        }
    }

    /// <summary>
    /// Forgets every cached scan whose figures include <paramref name="virtualPath"/>: the path itself,
    /// all its ancestors (their totals contain it) and all its descendants (they may be gone or moved).
    /// </summary>
    public void Invalidate(string virtualPath) {
        var changed = PathResolver.Normalize(virtualPath);
        foreach (var key in _entries.Keys) {
            if (PathResolver.IsSameOrInside(changed, key) || PathResolver.IsSameOrInside(key, changed)) {
                _entries.TryRemove(key, out _);
            }
        }
    }

    private Entry NewEntry(string physical, string virtualPath, DateTime now) {
        var timeout = _options.FolderSizeTimeout;
        var scan = new Lazy<Task<FolderSizes>>(() => Task.Run(() => {
            using var limit = new CancellationTokenSource(timeout);
            return FolderSizeScanner.Scan(physical, virtualPath, limit.Token);
        }));
        return new Entry(scan, now);
    }
}
