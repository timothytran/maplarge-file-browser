using System.Diagnostics;
using System.IO.Enumeration;
using Microsoft.Extensions.Options;

namespace TestProject.FileBrowser;

/// <summary>
/// Everything the API does to the disk: list, search, create, rename, move, copy and delete.
/// It speaks virtual paths only; <see cref="PathResolver"/> turns them into physical ones,
/// and every write invalidates the folder sizes it affects.
/// </summary>
public sealed class FileSystemService {
    private readonly PathResolver _paths;
    private readonly FolderSizeCache _sizes;
    private readonly FileBrowserOptions _options;
    private readonly ILogger<FileSystemService> _logger;
    private readonly EnumerationOptions _listOptions;

    public FileSystemService(PathResolver paths, FolderSizeCache sizes, IOptions<FileBrowserOptions> options, ILogger<FileSystemService> logger) {
        _paths = paths;
        _sizes = sizes;
        _options = options.Value;
        _logger = logger;
        _listOptions = new EnumerationOptions {
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = _options.ShowHiddenFiles ? 0 : FileAttributes.Hidden | FileAttributes.System,
        };
    }

    // ----------------------------------------------------------------- reading

    public DirectoryListing List(string? virtualPath) {
        var path = PathResolver.Normalize(virtualPath);
        var physical = RequireDirectory(path);

        var entries = new FileSystemEnumerable<FileEntry>(physical, ToEntry, _listOptions).ToList();
        entries.Sort(FoldersFirstByName);
        return new DirectoryListing(path, entries, Totals(entries));
    }

    /// <summary>
    /// Recursively finds entries under <paramref name="virtualPath"/> whose names match <paramref name="queryText"/>.
    /// Names are tested on the span the OS returned; a <see cref="FileEntry"/> is only built for a hit.
    /// Symbolic links are not followed, which also rules out cycles.
    /// </summary>
    public SearchResponse Search(string? virtualPath, string? queryText, int? limit, CancellationToken cancellation) {
        var path = PathResolver.Normalize(virtualPath);
        var physical = RequireDirectory(path);
        var query = SearchQuery.Parse(queryText);
        var max = Math.Clamp(limit ?? _options.SearchResultLimit, 1, _options.MaxSearchResultLimit);

        var options = new EnumerationOptions {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = _listOptions.AttributesToSkip | FileAttributes.ReparsePoint,
        };

        var scanned = 0;
        var stopwatch = Stopwatch.StartNew();
        var hits = new FileSystemEnumerable<FileEntry>(physical, ToEntry, options) {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => {
                if ((++scanned & 0xFFF) == 0) cancellation.ThrowIfCancellationRequested();
                return query.IsMatch(entry.FileName, entry.IsDirectory);
            },
        };

        var results = new List<FileEntry>(Math.Min(max, 256));
        var truncated = false;
        foreach (var hit in hits) {
            if (results.Count == max) {
                truncated = true;
                break;
            }
            results.Add(hit);
        }
        results.Sort(FoldersFirstByName);
        return new SearchResponse(path, query.Text, results, Totals(results), truncated, scanned, stopwatch.ElapsedMilliseconds);
    }

    /// <summary>Describes a single file or folder.</summary>
    public FileEntry Describe(string? virtualPath) {
        var path = PathResolver.Normalize(virtualPath);
        var physical = _paths.ToPhysical(path);
        FileSystemInfo info = Directory.Exists(physical) ? new DirectoryInfo(physical) : new FileInfo(physical);
        if (!info.Exists) {
            throw FileBrowserException.NotFound(path);
        }
        return ToEntry(info);
    }

    /// <summary>Physical path of an existing file, for streaming it to the client.</summary>
    public string RequireFile(string virtualPath) {
        var physical = _paths.ToPhysical(virtualPath);
        if (!File.Exists(physical)) {
            throw Directory.Exists(physical)
                ? FileBrowserException.BadRequest($"'{virtualPath}' is a folder.")
                : FileBrowserException.NotFound(PathResolver.Normalize(virtualPath));
        }
        return physical;
    }

    public string RequireDirectory(string virtualPath) {
        var physical = _paths.ToPhysical(virtualPath);
        if (!Directory.Exists(physical)) {
            throw File.Exists(physical)
                ? FileBrowserException.BadRequest($"'{virtualPath}' is a file, not a folder.")
                : FileBrowserException.NotFound(PathResolver.Normalize(virtualPath));
        }
        return physical;
    }

    // ----------------------------------------------------------------- writing

    public FileEntry CreateFolder(string? parentPath, string name) {
        var parent = PathResolver.Normalize(parentPath);
        RequireDirectory(parent);
        var path = PathResolver.Combine(parent, name);
        var physical = _paths.ToPhysical(path);
        if (Path.Exists(physical)) {
            throw FileBrowserException.Conflict($"'{name}' already exists.");
        }
        Directory.CreateDirectory(physical);
        _sizes.Invalidate(path);
        return Describe(path);
    }

    public FileEntry Rename(string virtualPath, string newName) {
        var path = PathResolver.Normalize(virtualPath);
        if (path.Length == 0) {
            throw FileBrowserException.BadRequest("The home folder cannot be renamed.");
        }
        var source = _paths.ToPhysical(path);
        var isDirectory = Directory.Exists(source);
        if (!isDirectory && !File.Exists(source)) {
            throw FileBrowserException.NotFound(path);
        }

        var target = PathResolver.Combine(PathResolver.ParentOf(path), newName);
        var targetPhysical = _paths.ToPhysical(target);
        // A case-only rename ("readme" -> "README") is the same entry on case-insensitive disks.
        var caseOnly = string.Equals(source, targetPhysical, PathResolver.PathComparison);
        if (!caseOnly && Path.Exists(targetPhysical)) {
            throw FileBrowserException.Conflict($"'{newName}' already exists.");
        }

        if (isDirectory) Directory.Move(source, targetPhysical);
        else File.Move(source, targetPhysical);

        _sizes.Invalidate(path);
        _sizes.Invalidate(target);
        return Describe(target);
    }

    public BatchResult Delete(IEnumerable<string> virtualPaths) =>
        ForEach(virtualPaths, path => {
            if (path.Length == 0) {
                throw FileBrowserException.BadRequest("The home folder cannot be deleted.");
            }
            var physical = _paths.ToPhysical(path);
            var entry = Describe(path);
            if (entry.IsDirectory) Directory.Delete(physical, recursive: true);
            else File.Delete(physical);
            _sizes.Invalidate(path);
            return entry;
        });

    /// <summary>Moves or copies each source into the destination folder, keeping its name (subject to <see cref="ConflictPolicy"/>).</summary>
    public BatchResult Transfer(TransferRequest request, TransferMode mode) {
        var destination = PathResolver.Normalize(request.Destination);
        var destinationPhysical = RequireDirectory(destination);

        return ForEach(request.Sources, source => {
            if (source.Length == 0) {
                throw FileBrowserException.BadRequest("The home folder cannot be moved or copied.");
            }
            var sourcePhysical = _paths.ToPhysical(source);
            var isDirectory = Directory.Exists(sourcePhysical);
            if (!isDirectory && !File.Exists(sourcePhysical)) {
                throw FileBrowserException.NotFound(source);
            }
            if (isDirectory && PathResolver.IsSameOrInside(destination, source)) {
                throw FileBrowserException.BadRequest($"'{source}' cannot be {(mode == TransferMode.Move ? "moved" : "copied")} into itself.");
            }

            var name = Path.GetFileName(sourcePhysical);
            var sameFolder = PathResolver.ParentOf(source).Equals(destination, PathResolver.PathComparison);
            if (mode == TransferMode.Move && sameFolder) {
                return Describe(source); // nothing to do
            }

            // Pasting a copy into its own folder always keeps both, like every desktop file manager.
            var policy = sameFolder ? ConflictPolicy.Rename : request.Conflict;
            var targetName = ResolveConflict(destinationPhysical, name, isDirectory, policy);
            var target = PathResolver.Combine(destination, targetName);
            var targetPhysical = _paths.ToPhysical(target);

            if (mode == TransferMode.Move) {
                if (isDirectory) Directory.Move(sourcePhysical, targetPhysical);
                else File.Move(sourcePhysical, targetPhysical, overwrite: true);
                _sizes.Invalidate(source);
            } else {
                if (isDirectory) CopyDirectory(sourcePhysical, targetPhysical);
                else File.Copy(sourcePhysical, targetPhysical, overwrite: true);
            }
            _sizes.Invalidate(target);
            return Describe(target);
        });
    }

    /// <summary>
    /// Decides the name an incoming item lands under in <paramref name="folder"/>, clearing the way first
    /// when the policy is <see cref="ConflictPolicy.Overwrite"/>. Shared by move, copy and upload.
    /// </summary>
    internal string ResolveConflict(string folder, string name, bool incomingIsDirectory, ConflictPolicy policy) {
        var existing = Path.Combine(folder, name);
        if (!Path.Exists(existing)) {
            return name;
        }
        switch (policy) {
            case ConflictPolicy.Fail:
                throw FileBrowserException.Conflict($"'{name}' already exists in the destination.");
            case ConflictPolicy.Overwrite:
                var existingIsDirectory = Directory.Exists(existing);
                if (existingIsDirectory != incomingIsDirectory) {
                    throw FileBrowserException.Conflict($"Cannot replace {(existingIsDirectory ? "folder" : "file")} '{name}' with a {(incomingIsDirectory ? "folder" : "file")}.");
                }
                if (existingIsDirectory) Directory.Delete(existing, recursive: true);
                // files are replaced by the move/copy itself
                return name;
            default:
                return FreeName(folder, name);
        }
    }

    /// <summary>"report.pdf" -> "report (2).pdf", "photos" -> "photos (2)": the first name not yet taken.</summary>
    internal static string FreeName(string folder, string name) {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        if (stem.Length == 0) { // dot-files such as ".gitignore"
            stem = name;
            extension = "";
        }
        for (var n = 2; ; n++) {
            var candidate = $"{stem} ({n}){extension}";
            if (!Path.Exists(Path.Combine(folder, candidate))) {
                return candidate;
            }
        }
    }

    /// <summary>Iterative (no recursion depth limit) copy of a folder tree. Links are skipped, never followed.</summary>
    private static void CopyDirectory(string source, string target) {
        var pending = new Stack<(string From, string To)>();
        pending.Push((source, target));
        while (pending.Count > 0) {
            var (from, to) = pending.Pop();
            Directory.CreateDirectory(to);
            foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos()) {
                if (entry.LinkTarget is not null) {
                    continue;
                }
                var destination = Path.Combine(to, entry.Name);
                if (entry is DirectoryInfo) pending.Push((entry.FullName, destination));
                else ((FileInfo)entry).CopyTo(destination, overwrite: true);
            }
        }
    }

    // ----------------------------------------------------------------- helpers

    /// <summary>Runs <paramref name="action"/> per item so one failure does not abort the rest.</summary>
    private BatchResult ForEach(IEnumerable<string> virtualPaths, Func<string, FileEntry> action) {
        var succeeded = new List<FileEntry>();
        var failed = new List<ItemError>();
        foreach (var raw in virtualPaths.Distinct(PathResolver.PathComparer)) {
            var path = raw;
            try {
                path = PathResolver.Normalize(raw);
                succeeded.Add(action(path));
            } catch (FileBrowserException ex) {
                failed.Add(new ItemError(path, ex.Message));
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                _logger.LogWarning(ex, "File operation failed for {Path}", path);
                failed.Add(new ItemError(path, ex.Message));
            }
        }
        return new BatchResult(succeeded, failed);
    }

    private FileEntry ToEntry(ref FileSystemEntry entry) {
        var isDirectory = entry.IsDirectory;
        return new FileEntry(
            entry.FileName.ToString(),
            _paths.ToVirtual(entry.ToFullPath()),
            isDirectory,
            isDirectory ? null : entry.Length,
            entry.LastWriteTimeUtc.UtcDateTime);
    }

    internal FileEntry ToEntry(FileSystemInfo info) {
        var isDirectory = info is DirectoryInfo;
        var path = _paths.ToVirtual(Path.TrimEndingDirectorySeparator(info.FullName));
        return new FileEntry(
            path.Length == 0 ? _paths.RootName : info.Name,
            path,
            isDirectory,
            isDirectory ? null : ((FileInfo)info).Length,
            info.LastWriteTimeUtc);
    }

    private static ListingTotals Totals(IReadOnlyCollection<FileEntry> entries) {
        int folders = 0, files = 0;
        long bytes = 0;
        foreach (var entry in entries) {
            if (entry.IsDirectory) folders++;
            else {
                files++;
                bytes += entry.Size ?? 0;
            }
        }
        return new ListingTotals(folders, files, bytes);
    }

    private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;

    private static int FoldersFirstByName(FileEntry a, FileEntry b) =>
        a.IsDirectory != b.IsDirectory ? (a.IsDirectory ? -1 : 1) : NameComparer.Compare(a.Path, b.Path);
}
