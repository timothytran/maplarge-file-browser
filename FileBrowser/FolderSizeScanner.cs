using System.IO.Enumeration;

namespace TestProject.FileBrowser;

/// <summary>
/// Measures a folder and each of its immediate subfolders in a single recursive pass.
///
/// The naive approach (one recursive walk per subfolder) is the same amount of disk work, but each
/// request from the client would pay for a separate walk. Here every entry is attributed to the
/// top-level child it lives under, so one walk answers the whole listing. It runs on the raw
/// <see cref="FileSystemEntry"/> data the OS already returned, so no FileInfo is allocated per file
/// and the child name is only turned into a string when the enumerator moves to another child.
/// </summary>
internal sealed class FolderSizeScanner : FileSystemEnumerator<byte> {
    private static EnumerationOptions OptionsFor(bool includeHidden) => new() {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        // Never follow links: they can point outside home or back up the tree (cycles). Hidden entries
        // are skipped like in listings, so the totals add up to what the user can see.
        AttributesToSkip = FileAttributes.ReparsePoint | (includeHidden ? 0 : FileAttributes.Hidden | FileAttributes.System),
        ReturnSpecialDirectories = false,
    };

    private sealed class Tally {
        public long Bytes;
        public int Files;
        public int Folders;
        // Folders found under this child that the scan has not finished reading. One that is still open when the
        // walk ends could not be opened at all (no permission), so the figures leave it out.
        public int Unfinished;
        public FolderSize ToSize(bool complete) => new(Bytes, Files, Folders, complete && Unfinished > 0);
    }

    private readonly int _rootLength;
    private readonly CancellationToken _cancellation;
    private readonly Tally _total = new();
    private readonly Dictionary<string, Tally> _children = new(PathResolver.PathComparer);
    private string? _lastChildName;
    private Tally? _lastChild;
    private int _sinceCancellationCheck;

    private FolderSizeScanner(string directory, bool includeHidden, CancellationToken cancellation) : base(directory, OptionsFor(includeHidden)) {
        _rootLength = Path.TrimEndingDirectorySeparator(directory).Length;
        _cancellation = cancellation;
    }

    /// <summary>
    /// Scans <paramref name="physicalDirectory"/>. When <paramref name="cancellation"/> fires the scan stops
    /// early and the figures so far are returned with <see cref="FolderSizes.Partial"/> set.
    /// </summary>
    public static FolderSizes Scan(string physicalDirectory, string virtualPath, CancellationToken cancellation, bool includeHidden = false) {
        try {
            // The walk skips what it cannot read, which would report a folder the server may not open as empty.
            using var probe = Directory.EnumerateFileSystemEntries(physicalDirectory).GetEnumerator();
            probe.MoveNext();
        } catch (UnauthorizedAccessException) {
            return new FolderSizes(virtualPath, new FolderSize(0, 0, 0, Unreadable: true), new Dictionary<string, FolderSize>(), false);
        }
        using var scanner = new FolderSizeScanner(physicalDirectory, includeHidden, cancellation);
        var partial = false;
        try {
            while (scanner.MoveNext()) { /* all the work happens in TransformEntry */ }
        } catch (OperationCanceledException) {
            partial = true;
        }
        // After a timeout every child still has folders in the queue; that is already said by Partial.
        var children = scanner._children.ToDictionary(c => c.Key, c => c.Value.ToSize(!partial), PathResolver.PathComparer);
        return new FolderSizes(virtualPath, scanner._total.ToSize(!partial), children, partial);
    }

    protected override byte TransformEntry(ref FileSystemEntry entry) {
        if (++_sinceCancellationCheck == 4096) {
            _sinceCancellationCheck = 0;
            _cancellation.ThrowIfCancellationRequested();
        }

        var isDirectory = entry.IsDirectory;
        if (isDirectory) {
            _total.Folders++;
            _total.Unfinished++;
        }
        else {
            _total.Files++;
            _total.Bytes += entry.Length;
        }

        var relativeParent = entry.Directory.Length > _rootLength ? entry.Directory[(_rootLength + 1)..] : default;
        if (relativeParent.IsEmpty) {
            // A direct child: register folders so empty ones still report 0 bytes.
            if (isDirectory) ChildTally(entry.FileName).Unfinished++;
            return 0;
        }

        var separator = relativeParent.IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var child = ChildTally(separator < 0 ? relativeParent : relativeParent[..separator]);
        if (isDirectory) {
            child.Folders++;
            child.Unfinished++;
        } else {
            child.Files++;
            child.Bytes += entry.Length;
        }
        return 0;
    }

    /// <summary>Called once a folder has been read to the end (an unreadable folder never gets here).</summary>
    protected override void OnDirectoryFinished(ReadOnlySpan<char> directory) {
        if (directory.Length <= _rootLength) return; // the scanned folder itself
        _total.Unfinished--;
        var relative = directory[(_rootLength + 1)..];
        var separator = relative.IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        ChildTally(separator < 0 ? relative : relative[..separator]).Unfinished--;
    }

    /// <summary>Entries arrive folder by folder, so the previous child is nearly always the right one.</summary>
    private Tally ChildTally(ReadOnlySpan<char> name) {
        if (_lastChild is not null && name.Equals(_lastChildName, PathResolver.PathComparison)) {
            return _lastChild;
        }
        var key = name.ToString();
        if (!_children.TryGetValue(key, out var tally)) {
            tally = new Tally();
            _children[key] = tally;
        }
        _lastChildName = key;
        _lastChild = tally;
        return tally;
    }
}
