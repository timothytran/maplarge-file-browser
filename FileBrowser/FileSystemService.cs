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
        // The listing skips what it cannot read, which would show a folder the server may not open as empty
        // (and invite uploads that then fail). Opening it once without that option turns it into a clear 403.
        using (var probe = Directory.EnumerateFileSystemEntries(physical).GetEnumerator()) {
            probe.MoveNext();
        }

        // ToEntry returns null for a link that leads to a hidden item: it is as hidden as its target.
        var entries = new FileSystemEnumerable<FileEntry?>(physical, ToEntry, _listOptions).OfType<FileEntry>().ToList();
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
        if (limit < 1) {
            throw FileBrowserException.BadRequest("limit must be at least 1.");
        }
        var max = Math.Min(limit ?? _options.SearchResultLimit, _options.MaxSearchResultLimit);

        var options = new EnumerationOptions {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = _listOptions.AttributesToSkip | FileAttributes.ReparsePoint,
        };

        var scanned = 0;
        var stopwatch = Stopwatch.StartNew();
        var hits = new FileSystemEnumerable<FileEntry?>(physical, ToEntry, options) {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => {
                if ((++scanned & 0xFFF) == 0) cancellation.ThrowIfCancellationRequested();
                return query.IsMatch(entry.FileName, entry.IsDirectory);
            },
        };

        var results = new List<FileEntry>(Math.Min(max, 256));
        var truncated = false;
        foreach (var hit in hits.OfType<FileEntry>()) { // links are skipped above, so none is ever null here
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
        return ToEntry(info) ?? throw FileBrowserException.NotFound(path);
    }

    /// <summary>
    /// Describes the entry a path names without following it if it is a link, so that a link leading outside home,
    /// to nothing or round in a loop can still be described, renamed and deleted (it is never opened).
    /// </summary>
    private FileEntry DescribeEntry(string path) {
        var physical = _paths.ToPhysicalEntry(path);
        var info = new FileInfo(physical);
        if (info.LinkTarget is null) return Describe(path);
        return LinkEntry(physical, info.Name, info.LastWriteTimeUtc) ?? throw FileBrowserException.NotFound(path);
    }

    /// <summary>Physical path of an existing file, for streaming it to the client.</summary>
    public string RequireFile(string virtualPath) {
        var physical = _paths.ToPhysical(virtualPath);
        if (IsBrokenLink(physical)) {
            throw FileBrowserException.NotFound(PathResolver.Normalize(virtualPath));
        }
        if (!File.Exists(physical)) {
            throw Directory.Exists(physical)
                ? FileBrowserException.BadRequest($"'{virtualPath}' is a folder.")
                : FileBrowserException.NotFound(PathResolver.Normalize(virtualPath));
        }
        return physical;
    }

    public string RequireDirectory(string virtualPath) {
        var physical = _paths.ToPhysical(virtualPath);
        if (IsBrokenLink(physical)) {
            throw FileBrowserException.NotFound(PathResolver.Normalize(virtualPath));
        }
        if (!Directory.Exists(physical)) {
            throw File.Exists(physical)
                ? FileBrowserException.BadRequest($"'{virtualPath}' is a file, not a folder.")
                : FileBrowserException.NotFound(PathResolver.Normalize(virtualPath));
        }
        return physical;
    }

    /// <summary>A link whose target is missing (File.Exists still reports the link itself as a file).</summary>
    internal static bool IsBrokenLink(string physical) {
        var info = new FileInfo(physical);
        if (info.LinkTarget is null) return false;
        try {
            return info.ResolveLinkTarget(returnFinalTarget: true) is not { } target || !Path.Exists(target.FullName); // FileInfo.Exists is false for folders
        } catch (IOException) {
            return true; // a loop
        }
    }

    /// <summary>
    /// True when something hidden sits at <paramref name="physical"/>: an entry with the Hidden/System attribute
    /// (dot-names never get this far), or a link to a hidden item, which is as hidden as the item.
    /// </summary>
    private bool IsHiddenEntry(string physical) {
        try {
            var info = new FileInfo(physical);
            if (info.LinkTarget is not null && _paths.InspectLink(physical).Status == LinkStatus.Hidden) return true;
            // A missing entry reports Attributes as -1 (every bit set), so check that it is really there.
            return IsTaken(physical) && (int)info.Attributes != -1 && ZipStreamer.IsHidden(info);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    // ----------------------------------------------------------------- writing

    public FileEntry CreateFolder(string? parentPath, string name) {
        var parent = PathResolver.Normalize(parentPath);
        RequireDirectory(parent);
        var path = PathResolver.Combine(parent, name);
        var physical = _paths.ToPhysical(path);
        if (IsTaken(physical)) {
            throw FileBrowserException.Conflict($"'{name}' already exists.");
        }
        // Made under a hidden name and moved into place in one step, so a folder that appears at the same name
        // meanwhile (another create, a rename, a paste) is reported as a conflict instead of being passed off as new.
        var staging = Path.Combine(Path.GetDirectoryName(physical)!, $".new-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try {
            NoReplaceMove.Directory(staging, physical);
        } catch (IOException) when (IsTaken(physical)) {
            throw FileBrowserException.Conflict($"'{name}' already exists.");
        } finally {
            if (Directory.Exists(staging)) Directory.Delete(staging);
        }
        _sizes.Invalidate(path);
        return Describe(path);
    }

    public FileEntry Rename(string virtualPath, string newName) {
        var path = PathResolver.Normalize(virtualPath);
        if (path.Length == 0) {
            throw FileBrowserException.BadRequest("The home folder cannot be renamed.");
        }
        var source = _paths.ToPhysicalEntry(path); // a link is renamed itself, wherever it leads
        var isLink = new FileInfo(source).LinkTarget is not null;
        var isDirectory = !isLink && Directory.Exists(source);
        if (!isLink && !isDirectory && !File.Exists(source)) {
            throw FileBrowserException.NotFound(path);
        }

        var target = PathResolver.Combine(PathResolver.ParentOf(path), newName);
        var targetPhysical = _paths.ToPhysicalEntry(target);
        // A case-only rename ("readme" -> "README") is the same entry on case-insensitive disks.
        if (string.Equals(source, targetPhysical, StringComparison.Ordinal)) {
            return DescribeEntry(path); // same name: nothing to do
        }
        var caseOnly = string.Equals(source, targetPhysical, PathResolver.PathComparison);
        if (!caseOnly && Path.Exists(targetPhysical)) {
            throw FileBrowserException.Conflict($"'{newName}' already exists.");
        }

        if (isDirectory && caseOnly) Directory.Move(source, targetPhysical); // same entry, so an exclusive move would refuse it
        else if (isDirectory) {
            try {
                NoReplaceMove.Directory(source, targetPhysical);
            } catch (IOException) when (Path.Exists(targetPhysical)) {
                throw FileBrowserException.Conflict($"'{newName}' already exists."); // taken since the check above
            }
        }
        else if (caseOnly) NoReplaceMove.Plain(source, targetPhysical); // a file, or a link (to a file or a folder)
        else {
            try {
                // Also for links (to files or folders): the exclusive rename moves the link itself.
                NoReplaceMove.File(source, targetPhysical); // a plain File.Move would replace a file that appeared since the check
            } catch (IOException) when (IsTaken(targetPhysical)) {
                throw FileBrowserException.Conflict($"'{newName}' already exists.");
            }
        }

        _sizes.Invalidate(path);
        _sizes.Invalidate(target);
        return DescribeEntry(target);
    }

    public BatchResult Delete(IEnumerable<string> virtualPaths) =>
        ForEach(virtualPaths, path => {
            if (path.Length == 0) {
                throw FileBrowserException.BadRequest("The home folder cannot be deleted.");
            }
            var physical = _paths.ToPhysicalEntry(path); // a link is deleted itself, wherever it leads
            var entry = DescribeEntry(path);
            if (entry.Link is not null) DeleteLink(physical); // never what it points to
            else if (entry.IsDirectory) Directory.Delete(physical, recursive: true);
            else File.Delete(physical);
            _sizes.Invalidate(path);
            return entry;
        });

    /// <summary>Moves or copies each source into the destination folder, keeping its name (subject to <see cref="ConflictPolicy"/>).</summary>
    public BatchResult Transfer(TransferRequest request, TransferMode mode) {
        RequireDefined(request.Conflict);
        var destination = PathResolver.Normalize(request.Destination);
        var destinationPhysical = RequireDirectory(destination);
        var destinationCanonical = _paths.ToCanonical(destination);
        var destinationTrue = PathResolver.TrueSpelling(destinationPhysical);
        var verb = mode == TransferMode.Move ? "moved" : "copied";

        return ForEach(request.Sources ?? [], source => {
            if (source.Length == 0) {
                throw FileBrowserException.BadRequest("The home folder cannot be moved or copied.");
            }
            var sourcePhysical = _paths.ToPhysical(source);
            var isDirectory = Directory.Exists(sourcePhysical);
            if (!isDirectory && !File.Exists(sourcePhysical)) {
                throw FileBrowserException.NotFound(source);
            }
            var sourceCanonical = _paths.ToCanonical(source);
            // Compared as typed, with links resolved, and as the disk spells them (on macOS "strasse" is the folder
            // "straße"): a link back into the source, or another spelling of it, is the same folder.
            if (isDirectory && (PathResolver.IsSameOrInside(destination, source)
                                || PathResolver.IsSameOrInsidePhysical(destinationCanonical, sourceCanonical)
                                || PathResolver.IsSameOrInsidePhysical(destinationTrue, PathResolver.TrueSpelling(sourcePhysical)))) {
                throw FileBrowserException.BadRequest($"'{source}' cannot be {verb} into itself.");
            }

            var name = Path.GetFileName(sourcePhysical);
            if (!_paths.ShowHidden && IsHiddenEntry(Path.Combine(destinationPhysical, name))) {
                // Never replace (or reveal by numbering around) something the client is not allowed to see.
                throw FileBrowserException.Conflict($"'{name}' cannot be used in this folder.");
            }
            var sameFolder = PathResolver.ParentOf(source).Equals(destination, PathResolver.PathComparison)
                || string.Equals(PathResolver.TrueSpelling(Path.GetDirectoryName(sourcePhysical)!), destinationTrue, PathResolver.PathComparison);
            if (mode == TransferMode.Move && sameFolder) {
                throw FileBrowserException.BadRequest($"'{name}' is already in this folder.");
            }

            // Pasting a copy into its own folder always keeps both, like every desktop file manager.
            var policy = sameFolder ? ConflictPolicy.Rename : request.Conflict;
            var existing = Path.Combine(destinationPhysical, name);
            if (policy == ConflictPolicy.Overwrite && Path.Exists(existing)
                && (PathResolver.IsSameOrInsidePhysical(sourceCanonical, _paths.ToCanonical(PathResolver.Combine(destination, name)))
                    || PathResolver.IsSameOrInsidePhysical(PathResolver.TrueSpelling(sourcePhysical), PathResolver.TrueSpelling(existing)))) {
                // e.g. moving "a/a" over "a": replacing "a" would delete the very thing being moved.
                throw FileBrowserException.BadRequest(Directory.Exists(existing)
                    ? $"'{source}' cannot replace '{name}', because '{name}' contains it."
                    : $"'{source}' and '{name}' are the same file.");
            }

            if (isDirectory) {
                var placed = mode == TransferMode.Move
                    ? MoveDirectoryInto(sourcePhysical, source, destinationPhysical, name, policy)
                    : CopyDirectoryInto(sourcePhysical, destinationPhysical, name, policy);
                if (mode == TransferMode.Move) _sizes.Invalidate(source);
                var folderTarget = PathResolver.Combine(destination, placed);
                _sizes.Invalidate(folderTarget);
                try {
                    return Describe(folderTarget);
                } catch (FileBrowserException) when (policy == ConflictPolicy.Overwrite) {
                    // It landed, and a racing overwrite of the same name has already replaced it.
                    return new FileEntry(placed, folderTarget, true, null, DateTime.UtcNow);
                }
            }

            // A copy is built under a hidden temporary name first, then renamed over the reserved name in one
            // atomic step. (File.Copy straight onto the placeholder briefly frees the name on some systems,
            // which let a racing request claim it too.)
            var temp = mode == TransferMode.Copy ? Path.Combine(destinationPhysical, $".copy-{Guid.NewGuid():N}.tmp") : null;
            try {
                if (temp is not null) File.Copy(sourcePhysical, temp);
                using var slot = ReserveName(destinationPhysical, name, incomingIsDirectory: false, policy);
                // Replaces only our placeholder, or the file the Overwrite policy says to replace.
                File.Move(temp ?? sourcePhysical, slot.Physical, overwrite: true);
                slot.Commit();
                if (mode == TransferMode.Move) _sizes.Invalidate(source);
                var target = PathResolver.Combine(destination, slot.Name);
                _sizes.Invalidate(target);
                return Describe(target);
            } finally {
                if (temp is not null && File.Exists(temp)) {
                    try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        });
    }

    /// <summary>
    /// A name claimed in a folder for an incoming item. For files the claim is atomic: an empty placeholder
    /// is created with <see cref="FileMode.CreateNew"/>, so two requests can never pick the same free name, and
    /// the move or copy then replaces the placeholder. With <see cref="ConflictPolicy.Overwrite"/> an existing
    /// folder is set aside (not deleted) until the operation succeeds, and put back if it fails.
    /// Dispose without <see cref="Commit"/> undoes the claim; it never deletes anything it did not create.
    /// </summary>
    internal sealed class NameSlot : IDisposable {
        public required string Name { get; init; }
        public required string Physical { get; init; }
        internal string? Placeholder { get; init; }
        internal DateTime PlaceholderStamp { get; init; }
        internal string? SetAside { get; init; }
        internal ILogger? Logger { get; init; }
        private bool _committed;

        public void Commit() {
            _committed = true;
            if (SetAside is not null && !TryDeletePath(SetAside)) {
                Logger?.LogWarning("Part of a replaced folder could not be deleted and remains at {Path}", SetAside);
            }
        }

        public void Dispose() {
            if (_committed) return;
            if (SetAside is not null) {
                // Put the replaced folder back, unless a racing overwrite has already put its own folder here,
                // in which case the old one is replaced either way. The name can flip between the two while
                // other requests race, so look again a few times.
                for (var attempt = 0; attempt < 20; attempt++) {
                    if (Path.Exists(Physical)) {
                        // Something took the name meanwhile. This overwrite failed, so the old folder must not be
                        // lost: it comes back as "name (2)" (or the next free number) rather than being deleted.
                        KeepUnderFreeName();
                        return;
                    }
                    try {
                        NoReplaceMove.Directory(SetAside, Physical);
                        return;
                    } catch (IOException) when (Path.Exists(SetAside)) {
                        // taken meanwhile: look again
                    } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                        return; // keep the original error; the folder stays safe under its hidden .replaced-* name
                    }
                }
            } else if (Placeholder is not null && new FileInfo(Placeholder) is { Exists: true, Length: 0 } left
                       && left.LastWriteTimeUtc == PlaceholderStamp) { // still ours, not an empty file a racing overwrite put here
                File.Delete(Placeholder);
            }
        }

        /// <summary>Puts the set-aside folder back as "name (2)", "name (3)"…: never left hidden, never deleted.</summary>
        private void KeepUnderFreeName() {
            var folder = Path.GetDirectoryName(Physical)!;
            for (var n = 2; n < 10_000; n++) {
                try {
                    NoReplaceMove.Directory(SetAside!, Path.Combine(folder, NumberedName(Name, n)));
                    return;
                } catch (IOException) when (Path.Exists(SetAside!)) {
                    // taken: next number
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    break; // keep the request's original error
                }
            }
            Logger?.LogError("A replaced folder could not be put back and remains at {Path}", SetAside);
        }
    }

    /// <summary>
    /// Decides the name an incoming item lands under in <paramref name="folder"/>. Shared by move, copy and upload.
    /// </summary>
    internal NameSlot ReserveName(string folder, string name, bool incomingIsDirectory, ConflictPolicy policy) {
        RequireDefined(policy);
        var existing = Path.Combine(folder, name);
        if (policy == ConflictPolicy.Overwrite) {
            if (Directory.Exists(existing)) {
                if (!incomingIsDirectory) {
                    throw FileBrowserException.Conflict($"Cannot replace folder '{name}' with a file.");
                }
                // If a racing request moves it first this throws, and PlaceDirectory simply looks again.
                var aside = Path.Combine(folder, $".replaced-{Guid.NewGuid():N}");
                Directory.Move(existing, aside);
                if (!Directory.Exists(aside)) {
                    // A racing request put a file at the name since the check, and that is what moved: put it back.
                    NoReplaceMove.File(aside, existing);
                    throw FileBrowserException.Conflict($"Cannot replace file '{name}' with a folder.");
                }
                return new NameSlot { Name = name, Physical = existing, SetAside = aside, Logger = _logger };
            }
            if (File.Exists(existing)) {
                if (incomingIsDirectory) {
                    throw FileBrowserException.Conflict($"Cannot replace file '{name}' with a folder.");
                }
                return new NameSlot { Name = name, Physical = existing }; // the move or copy replaces it in one step
            }
            // Nothing there (any more): take the name like any free name.
        }

        for (var n = 1; ; n++) {
            var candidate = n == 1 ? name : NumberedName(name, n);
            var physical = Path.Combine(folder, candidate);
            if (IsTaken(physical)) {
                if (policy == ConflictPolicy.Overwrite && n == 1) {
                    return ReserveName(folder, name, incomingIsDirectory, policy); // it came back: replace it after all
                }
                if (policy == ConflictPolicy.Fail) {
                    throw FileBrowserException.Conflict($"'{name}' already exists in the destination.");
                }
                continue;
            }
            if (incomingIsDirectory) {
                // Folders: the move into place refuses an existing target atomically (NoReplaceMove), and PlaceDirectory retries.
                return new NameSlot { Name = candidate, Physical = physical };
            }
            try {
                new FileStream(physical, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
            } catch (IOException) when (IsTaken(physical)) {
                if (policy == ConflictPolicy.Fail) {
                    throw FileBrowserException.Conflict($"'{name}' already exists in the destination.");
                }
                if (policy == ConflictPolicy.Overwrite) {
                    return ReserveName(folder, name, incomingIsDirectory, policy); // someone created it first: replace that
                }
                continue; // someone else claimed it between the check and the create
            }
            return new NameSlot { Name = candidate, Physical = physical, Placeholder = physical, PlaceholderStamp = File.GetLastWriteTimeUtc(physical) };
        }
    }

    /// <summary>True when a name is in use, including by a link whose target is missing (which Path.Exists reports as free).</summary>
    private static bool IsTaken(string physical) => Path.Exists(physical) || new FileInfo(physical).LinkTarget is not null;

    /// <summary>"report.pdf" -> "report (2).pdf", "photos" -> "photos (2)".</summary>
    internal static string NumberedName(string name, int n) {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        if (stem.Length == 0) { // dot-files such as ".gitignore"
            stem = name;
            extension = "";
        }
        return $"{stem} ({n}){extension}";
    }

    /// <summary>The first name not yet taken in <paramref name="folder"/>.</summary>
    internal static string FreeName(string folder, string name) {
        for (var n = 2; ; n++) {
            var candidate = NumberedName(name, n);
            if (!Path.Exists(Path.Combine(folder, candidate))) {
                return candidate;
            }
        }
    }

    private static void RequireDefined(ConflictPolicy policy) {
        if (!Enum.IsDefined(policy)) {
            throw FileBrowserException.BadRequest("conflict must be one of: rename, overwrite, fail.");
        }
    }

    /// <summary>
    /// Copies a folder under a hidden staging name and renames it into place only when complete, so a failed
    /// copy leaves nothing behind and never touches whatever else may appear at the target meanwhile.
    /// Returns the name it landed under.
    /// </summary>
    private string CopyDirectoryInto(string source, string folder, string name, ConflictPolicy policy) {
        var staging = Path.Combine(folder, $".copy-{Guid.NewGuid():N}");
        try {
            CopyDirectory(source, staging, includeHidden: _paths.ShowHidden);
            return PlaceDirectory(folder, name, policy, staging);
        } finally {
            if (Directory.Exists(staging)) {
                try { Directory.Delete(staging, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    private const int MaxPlaceAttempts = 20;

    /// <summary>
    /// Returns a folder whose move failed to where it came from. If something took that name meanwhile, it comes
    /// back next to it as "name (2)" (or the next free number), visible, rather than staying hidden.
    /// </summary>
    private void PutBack(string staging, string sourcePhysical, string sourceVirtual) {
        var folder = Path.GetDirectoryName(sourcePhysical)!;
        var name = Path.GetFileName(sourcePhysical);
        for (var n = 1; n < 1000; n++) {
            var candidate = Path.Combine(folder, n == 1 ? name : NumberedName(name, n));
            try {
                NoReplaceMove.Directory(staging, candidate);
                if (n > 1) _logger.LogWarning("'{Source}' was put back as '{Name}' after a failed move: its name was taken meanwhile", sourceVirtual, Path.GetFileName(candidate));
                return;
            } catch (IOException) when (IsTaken(candidate) && Directory.Exists(staging)) {
                // taken: try the next number
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                break;
            }
        }
        _logger.LogError("Could not put '{Source}' back after a failed move; it is kept at {Staging}", sourceVirtual, staging);
    }

    /// <summary>
    /// Moves a folder by first renaming it, in one atomic step, to a hidden staging name inside the destination
    /// folder. That claims the source: a second request for the same source now finds nothing (404) instead of
    /// racing this one. Then it is placed like a finished copy; if that fails it goes back where it came from.
    /// </summary>
    private string MoveDirectoryInto(string sourcePhysical, string sourceVirtual, string folder, string name, ConflictPolicy policy) {
        var staging = Path.Combine(folder, $".move-{Guid.NewGuid():N}");
        try {
            NoReplaceMove.Directory(sourcePhysical, staging);
        } catch (DirectoryNotFoundException) {
            throw FileBrowserException.NotFound(sourceVirtual); // another request moved it first
        }
        try {
            return PlaceDirectory(folder, name, policy, staging);
        } catch {
            if (Directory.Exists(staging)) PutBack(staging, sourcePhysical, sourceVirtual);
            throw;
        }
    }

    /// <summary>
    /// Renames folder <paramref name="incoming"/> into <paramref name="folder"/> under <paramref name="name"/>, or the
    /// next free name. A rename cannot claim a folder name ahead of time the way a placeholder file does, so when
    /// another request takes the chosen name first, it looks again (under Fail, that is a conflict).
    /// To overwrite a folder, the two are exchanged in one atomic step where the system can do it, so the name is
    /// never free for another request to take, and the old folder then sits at <paramref name="incoming"/>'s path
    /// to be deleted. Elsewhere (Windows) the old folder is set aside first and put back if anything fails.
    /// </summary>
    private string PlaceDirectory(string folder, string name, ConflictPolicy policy, string incoming) {
        for (var attempt = 1; ; attempt++) {
            try {
                if (policy == ConflictPolicy.Overwrite) {
                    var target = Path.Combine(folder, name);
                    switch (TrySwapInto(incoming, target)) {
                        case SwapResult.Swapped:
                            return name;
                        case SwapResult.Free:
                            // Never "set aside" a folder that a racing overwrite may have just placed: claim the free
                            // name atomically, and if someone else got there first, the next attempt swaps with theirs.
                            NoReplaceMove.Directory(incoming, target);
                            return name;
                    } // Unsupported (Windows, or no exchange call): the set-aside route below
                }
                using var slot = ReserveName(folder, name, incomingIsDirectory: true, policy);
                try {
                    NoReplaceMove.Directory(incoming, slot.Physical);
                } catch (IOException) when (policy == ConflictPolicy.Fail && IsTaken(slot.Physical)) {
                    throw FileBrowserException.Conflict($"'{name}' already exists in the destination.");
                }
                slot.Commit();
                return slot.Name;
            } catch (IOException) when (policy != ConflictPolicy.Fail && attempt < MaxPlaceAttempts) {
                // Another request changed the name between our check and our rename (took it, or replaced it).
                // Look again; a real I/O fault fails the same way every time and gives up.
            }
        }
    }

    private enum SwapResult { Swapped, Free, Unsupported }

    /// <summary>
    /// Overwrites folder <paramref name="target"/> with folder <paramref name="incoming"/> by exchanging them.
    /// Returns <see cref="SwapResult.Free"/> when nothing is there to replace, and <see cref="SwapResult.Unsupported"/>
    /// when the system cannot exchange (the caller then uses the set-aside route); throws <see cref="IOException"/>
    /// when a race changed the target, so the caller looks again.
    /// </summary>
    private SwapResult TrySwapInto(string incoming, string target) {
        if (!Directory.Exists(target)) {
            if (!IsTaken(target)) {
                return SwapResult.Free;
            }
            if (Directory.Exists(target)) {
                throw new IOException("A folder appeared at the name meanwhile."); // PlaceDirectory looks again
            }
            throw FileBrowserException.Conflict($"Cannot replace file '{Path.GetFileName(target)}' with a folder.");
        }
        if (!NoReplaceMove.TrySwap(incoming, target)) {
            return SwapResult.Unsupported;
        }
        // What came out is now at incoming's path: normally the old folder, to be deleted.
        if (File.Exists(incoming) && !Directory.Exists(incoming)) {
            // A racing request had put a file at the name since our check: put it back and refuse.
            NoReplaceMove.TrySwap(incoming, target);
            throw FileBrowserException.Conflict($"Cannot replace file '{Path.GetFileName(target)}' with a folder.");
        }
        if (!TryDeletePath(incoming)) {
            // The replaced folder could not be removed completely (e.g. a read-only subfolder); what is left stays
            // under the hidden staging name. Say so, so an admin can find it.
            _logger.LogWarning("Part of a replaced folder could not be deleted and remains at {Path}", incoming);
        }
        return SwapResult.Swapped;
    }

    /// <summary>
    /// Removes a link itself. On Windows a link to a folder is a directory entry and needs RemoveDirectory;
    /// elsewhere unlink() removes any link. Neither ever touches what the link points to.
    /// </summary>
    internal static void DeleteLink(string path) {
        if (OperatingSystem.IsWindows() && (File.GetAttributes(path) & FileAttributes.Directory) != 0) Directory.Delete(path);
        else File.Delete(path);
    }

    /// <summary>Deletes a folder tree, a file, or a link (never what a link points to). False if anything is left.</summary>
    internal static bool TryDeletePath(string path) {
        try {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null) DeleteLink(path);
            else if (!Directory.Exists(path)) info.Delete();
            else Directory.Delete(path, recursive: true);
            return true;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return !Path.Exists(path) && new FileInfo(path).LinkTarget is null;
        }
    }

    /// <summary>
    /// Iterative (no recursion depth limit) copy of a folder tree. Links are skipped, never followed.
    /// The whole source tree is listed before anything is written, so even if a target inside the source slipped
    /// past the callers' checks, the copy could never pick up its own output and loop.
    /// </summary>
    private static void CopyDirectory(string source, string target, bool includeHidden) {
        var folders = new List<string> { "" };
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push("");
        while (pending.Count > 0) {
            var relative = pending.Pop();
            foreach (var entry in new DirectoryInfo(Path.Combine(source, relative)).EnumerateFileSystemInfos()) {
                if (entry.LinkTarget is not null || (!includeHidden && ZipStreamer.IsHidden(entry))) {
                    continue; // links are never followed; hidden entries stay out, as in zips (a new folder would lose the flag)
                }
                var path = Path.Combine(relative, entry.Name);
                if (entry is DirectoryInfo) {
                    folders.Add(path);
                    pending.Push(path);
                } else {
                    files.Add(path);
                }
            }
        }
        foreach (var folder in folders) Directory.CreateDirectory(Path.Combine(target, folder));
        foreach (var file in files) File.Copy(Path.Combine(source, file), Path.Combine(target, file), overwrite: false);
    }

    // ----------------------------------------------------------------- helpers

    /// <summary>Runs <paramref name="action"/> per item so one failure does not abort the rest.</summary>
    private BatchResult ForEach(IEnumerable<string> virtualPaths, Func<string, FileEntry> action) {
        var succeeded = new List<FileEntry>();
        var failed = new List<ItemError>();
        var seen = new HashSet<string>(PathResolver.PathComparer); // "a//b" and "a/b" are the same item
        foreach (var raw in virtualPaths ?? []) {
            var path = raw;
            try {
                path = PathResolver.Normalize(raw);
                if (!seen.Add(path)) continue;
                succeeded.Add(action(path));
            } catch (FileBrowserException ex) {
                failed.Add(new ItemError(path, ex.Message));
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                _logger.LogWarning(ex, "File operation failed for {Path}", path);
                failed.Add(new ItemError(path, _paths.Scrub(ex.Message)));
            }
        }
        return new BatchResult(succeeded, failed);
    }

    private FileEntry? ToEntry(ref FileSystemEntry entry) {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) {
            return LinkEntry(entry.ToFullPath(), entry.FileName.ToString(), entry.LastWriteTimeUtc.UtcDateTime);
        }
        var isDirectory = entry.IsDirectory;
        return new FileEntry(
            entry.FileName.ToString(),
            _paths.ToVirtual(entry.ToFullPath()),
            isDirectory,
            isDirectory ? null : entry.Length,
            entry.LastWriteTimeUtc.UtcDateTime);
    }

    internal FileEntry? ToEntry(FileSystemInfo info) {
        if (info.LinkTarget is not null) {
            return LinkEntry(Path.TrimEndingDirectorySeparator(info.FullName), info.Name, info.LastWriteTimeUtc);
        }
        var isDirectory = info is DirectoryInfo;
        var path = _paths.ToVirtual(Path.TrimEndingDirectorySeparator(info.FullName));
        return new FileEntry(
            path.Length == 0 ? _paths.RootName : info.Name,
            path,
            isDirectory,
            isDirectory ? null : ((FileInfo)info).Length,
            info.LastWriteTimeUtc);
    }

    /// <summary>
    /// A symbolic link as the client sees it. One that leads to an item in home stands for that item: a folder (its
    /// size comes with the folder sizes) or a file with the file's size, not the link's own few bytes. Any other
    /// link is shown as an item that cannot be opened, with no size, so it can still be renamed or deleted.
    /// Null for a link to a hidden item while hidden files are off: it is as hidden as what it points to.
    /// </summary>
    private FileEntry? LinkEntry(string physical, string name, DateTime modified) {
        var link = _paths.InspectLink(physical);
        var path = _paths.ToVirtual(physical);
        switch (link.Status) {
            case LinkStatus.Hidden:
                return null;
            case LinkStatus.Inside:
                try {
                    var target = link.CanonicalTarget!;
                    if (Directory.Exists(target)) return new FileEntry(name, path, true, null, Directory.GetLastWriteTimeUtc(target), LinkStatus.Inside);
                    var file = new FileInfo(target);
                    return new FileEntry(name, path, false, file.Length, file.LastWriteTimeUtc, LinkStatus.Inside);
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    return new FileEntry(name, path, false, null, modified, LinkStatus.Broken); // gone since it was looked at
                }
            default:
                return new FileEntry(name, path, false, null, modified, link.Status);
        }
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
