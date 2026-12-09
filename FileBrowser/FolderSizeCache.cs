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
///   <item>Expired results are swept out at most once per TTL, so the cache holds only what was asked for
///         recently, however many folders are browsed over the server's lifetime.</item>
///   <item>A link to a folder in home is given that folder's size, looked up when asked (never stored with the
///         folder holding the link), so it is as fresh as the folder it points to.</item>
/// </list>
/// </summary>
public sealed class FolderSizeCache {
    // Lazy so that only the entry that wins the race into the dictionary ever starts scanning.
    private sealed record Entry(Lazy<Task<FolderSizes>> Scan, DateTime StartedUtc);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(PathResolver.PathComparer);
    private readonly PathResolver _paths;
    private readonly FileBrowserOptions _options;
    private readonly TimeProvider _clock;
    private long _lastSweepTicks;

    public FolderSizeCache(PathResolver paths, IOptions<FileBrowserOptions> options, TimeProvider clock) {
        _paths = paths;
        _options = options.Value;
        _clock = clock;
    }

    /// <summary>
    /// Returns the sizes of <paramref name="virtualPath"/>. Cancelling <paramref name="requestAborted"/> only stops
    /// this caller from waiting: the scan keeps going for others (bounded by <see cref="FileBrowserOptions.FolderSizeTimeout"/>).
    /// </summary>
    public async Task<FolderSizes> GetAsync(string virtualPath, CancellationToken requestAborted) {
        var key = PathResolver.Normalize(virtualPath);
        var physical = _paths.ToPhysical(key);
        if (!Directory.Exists(physical)) {
            throw FileBrowserException.NotFound(key);
        }
        var sizes = await ScanAsync(key, physical, requestAborted);
        return await AddLinkedFoldersAsync(sizes, physical, requestAborted);
    }

    /// <summary>
    /// The scan never follows links (they can loop, or lead out of home). A link in this folder that leads to a
    /// folder in home is given that folder's own total instead, from that folder's cached scan. That scan does not
    /// look at links in turn, so a link to an ancestor (or to itself) costs one ordinary scan and cannot recurse.
    /// </summary>
    private async Task<FolderSizes> AddLinkedFoldersAsync(FolderSizes sizes, string physical, CancellationToken requestAborted) {
        List<(string Name, string Target)>? links = null;
        try {
            foreach (var entry in new DirectoryInfo(physical).EnumerateFileSystemInfos("*", new EnumerationOptions {
                         IgnoreInaccessible = true,
                         AttributesToSkip = _paths.ShowHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
                     })) {
                if (entry.LinkTarget is null) continue;
                var link = _paths.InspectLink(entry.FullName);
                if (link.Status == LinkStatus.Inside && Directory.Exists(link.CanonicalTarget)) {
                    (links ??= []).Add((entry.Name, link.CanonicalTarget!));
                }
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return sizes;
        }
        if (links is null) return sizes;

        // Side by side: each target is its own (cached, time-limited) scan, so N links cost one scan's wait, not N.
        var scans = await Task.WhenAll(links.Select(async link => {
            try {
                var targetVirtual = _paths.CanonicalToVirtual(link.Target);
                return (link.Name, Sizes: (FolderSizes?)await ScanAsync(targetVirtual, _paths.ToPhysical(targetVirtual), requestAborted));
            } catch (FileBrowserException) {
                return (link.Name, Sizes: (FolderSizes?)null); // changed since it was looked at: that link just gets no size
            }
        }));
        var children = new Dictionary<string, FolderSize>(sizes.Children, PathResolver.PathComparer); // the cached one is shared
        var partial = sizes.Partial;
        foreach (var (name, targetSizes) in scans) {
            if (targetSizes is null) continue;
            children[name] = targetSizes.Total;
            partial |= targetSizes.Partial;
        }
        return sizes with { Children = children, Partial = partial };
    }

    private Task<FolderSizes> ScanAsync(string key, string physical, CancellationToken requestAborted) {
        var now = _clock.GetUtcNow().UtcDateTime;
        SweepExpired(now);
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

    /// <summary>
    /// Drops finished results older than the TTL (they would be rescanned anyway). Runs at most once per TTL and
    /// only one caller at a time does it, so a busy server pays for one pass over the keys now and then.
    /// </summary>
    private void SweepExpired(DateTime now) {
        var last = Interlocked.Read(ref _lastSweepTicks);
        if (now.Ticks - last < _options.FolderSizeCacheDuration.Ticks) return;
        if (Interlocked.CompareExchange(ref _lastSweepTicks, now.Ticks, last) != last) return; // another caller is sweeping
        foreach (var (key, entry) in _entries) {
            if (now - entry.StartedUtc >= _options.FolderSizeCacheDuration && entry.Scan.IsValueCreated && entry.Scan.Value.IsCompleted) {
                // Removes only this exact entry: a fresh one put in meanwhile stays.
                _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            }
        }
    }

    /// <summary>How many folders have a result cached (for tests and diagnostics).</summary>
    internal int Count => _entries.Count;

    private Entry NewEntry(string physical, string virtualPath, DateTime now) {
        var timeout = _options.FolderSizeTimeout;
        var includeHidden = _paths.ShowHidden;
        var scan = new Lazy<Task<FolderSizes>>(() => Task.Run(() => {
            using var limit = new CancellationTokenSource(timeout);
            return FolderSizeScanner.Scan(physical, virtualPath, limit.Token, includeHidden);
        }));
        return new Entry(scan, now);
    }
}
