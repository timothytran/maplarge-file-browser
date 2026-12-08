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
    private static readonly EnumerationOptions Options = new() {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        // Never follow links: they can point outside home or back up the tree (cycles).
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    private sealed class Tally {
        public long Bytes;
        public int Files;
        public int Folders;
        public FolderSize ToSize() => new(Bytes, Files, Folders);
    }

    private readonly int _rootLength;
    private readonly CancellationToken _cancellation;
    private readonly Tally _total = new();
    private readonly Dictionary<string, Tally> _children = new(PathResolver.PathComparer);
    private string? _lastChildName;
    private Tally? _lastChild;
    private int _sinceCancellationCheck;

    private FolderSizeScanner(string directory, CancellationToken cancellation) : base(directory, Options) {
        _rootLength = Path.TrimEndingDirectorySeparator(directory).Length;
        _cancellation = cancellation;
    }

    /// <summary>
    /// Scans <paramref name="physicalDirectory"/>. When <paramref name="cancellation"/> fires the scan stops
    /// early and the figures so far are returned with <see cref="FolderSizes.Partial"/> set.
    /// </summary>
    public static FolderSizes Scan(string physicalDirectory, string virtualPath, CancellationToken cancellation) {
        using var scanner = new FolderSizeScanner(physicalDirectory, cancellation);
        var partial = false;
        try {
            while (scanner.MoveNext()) { /* all the work happens in TransformEntry */ }
        } catch (OperationCanceledException) {
            partial = true;
        }
        var children = scanner._children.ToDictionary(c => c.Key, c => c.Value.ToSize(), PathResolver.PathComparer);
        return new FolderSizes(virtualPath, scanner._total.ToSize(), children, partial);
    }

    protected override byte TransformEntry(ref FileSystemEntry entry) {
        if (++_sinceCancellationCheck == 4096) {
            _sinceCancellationCheck = 0;
            _cancellation.ThrowIfCancellationRequested();
        }

        var isDirectory = entry.IsDirectory;
        if (isDirectory) _total.Folders++;
        else {
            _total.Files++;
            _total.Bytes += entry.Length;
        }

        var relativeParent = entry.Directory.Length > _rootLength ? entry.Directory[(_rootLength + 1)..] : default;
        if (relativeParent.IsEmpty) {
            // A direct child: register folders so empty ones still report 0 bytes.
            if (isDirectory) ChildTally(entry.FileName);
            return 0;
        }

        var separator = relativeParent.IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var child = ChildTally(separator < 0 ? relativeParent : relativeParent[..separator]);
        if (isDirectory) child.Folders++;
        else {
            child.Files++;
            child.Bytes += entry.Length;
        }
        return 0;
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
