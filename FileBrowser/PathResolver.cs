using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Options;

namespace TestProject.FileBrowser;

/// <summary>
/// The only way a client-supplied path becomes a physical path. It is the sandbox of the app:
/// "..", absolute paths, drive letters and symbolic links that lead outside the home
/// directory are all rejected here, so the rest of the code can trust what it is given.
/// </summary>
public sealed class PathResolver {
    private const int MaxLinkHops = 32; // the macOS kernel's own limit (MAXSYMLINKS); Linux allows 40

    // Names the API creates must be valid on every OS, so Windows' reserved characters are refused everywhere,
    // and so are control characters (newlines in a name break logs, headers and most tools).
    private static readonly char[] InvalidNameChars =
        Path.GetInvalidFileNameChars().Union(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '\u007f'])
            .Union(Enumerable.Range(0, 0x20).Select(c => (char)c)).ToArray();

    // Existing names are read as the OS allows: on Unix "a:b" and "a\\b" are ordinary file names.
    private static readonly char[] Separators = OperatingSystem.IsWindows() ? ['/', '\\'] : ['/'];

    /// <summary>Windows and macOS file systems are case-insensitive by default; Linux is not.</summary>
    public static StringComparison PathComparison { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static StringComparer PathComparer { get; } =
        PathComparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>Home directory as configured (made absolute), without a trailing separator.</summary>
    public string Root { get; }

    /// <summary>Home directory with every symbolic link along it resolved, used for containment checks.</summary>
    private readonly string _canonicalRoot;

    /// <summary>When false, dot-files and Hidden/System entries cannot be reached at all, not just left out of listings.</summary>
    public bool ShowHidden { get; }

    public PathResolver(IOptions<FileBrowserOptions> options, IHostEnvironment environment)
        : this(Path.Combine(environment.ContentRootPath, options.Value.HomeDirectory), options.Value.ShowHiddenFiles) { }

    internal PathResolver(string homeDirectory, bool showHidden = false) {
        ShowHidden = showHidden;
        if (string.IsNullOrWhiteSpace(homeDirectory)) {
            throw new InvalidOperationException($"{FileBrowserOptions.SectionName}:HomeDirectory is not set.");
        }
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(homeDirectory));
        Directory.CreateDirectory(Root);
        _canonicalRoot = Path.TrimEndingDirectorySeparator(Canonicalize(Root));
    }

    /// <summary>The display name of the home folder.</summary>
    public string RootName => Path.GetFileName(Root) is { Length: > 0 } name ? name : Root;

    /// <summary>
    /// Normalizes a client path to its canonical virtual form: "a/b/c", or "" for home.
    /// Accepts '/' (and '\\' on Windows), ignores empty and "." segments, and rejects "..".
    /// </summary>
    public static string Normalize(string? virtualPath) => string.Join('/', Split(virtualPath));

    /// <summary>Maps a virtual path to a physical one, refusing anything that escapes the home directory.</summary>
    public string ToPhysical(string? virtualPath) {
        var segments = Split(virtualPath);
        if (segments.Count == 0) {
            return Root;
        }

        var physical = Path.GetFullPath(Path.Combine(Root, Path.Combine([.. segments])));
        // Lexical check: belt and braces, Split already refuses "..".
        if (!IsWithin(Root, physical)) {
            throw OutsideHome(virtualPath);
        }
        // Physical check: a symlink inside home may point anywhere.
        var canonical = CanonicalizeBelowRoot(segments);
        if (!IsWithin(_canonicalRoot, canonical)) {
            throw OutsideHome(virtualPath);
        }
        if (!ShowHidden) {
            RejectHidden(segments);
            // A visible link to a hidden item ("docs/envlink" -> "../.env") must not expose it either.
            if (LeadsThroughHidden(canonical)) {
                throw FileBrowserException.NotFound(string.Join('/', segments));
            }
        }
        return physical;
    }

    /// <summary>
    /// Where a virtual path really leads, with every symbolic link resolved. Two paths that reach the same
    /// folder through different links compare equal here, which is what "copy into itself" checks need.
    /// </summary>
    public string ToCanonical(string? virtualPath) {
        var segments = Split(virtualPath);
        return segments.Count == 0 ? _canonicalRoot : CanonicalizeBelowRoot(segments);
    }

    /// <summary>
    /// The physical path of the entry a virtual path names, without following it if it is a link: what a delete
    /// or rename acts on. The folder it sits in must be reachable like any other path, but the entry itself may be
    /// a link that leads outside home, to nothing, or round in a loop (such a link can only be removed or renamed).
    /// </summary>
    public string ToPhysicalEntry(string? virtualPath) {
        var segments = Split(virtualPath);
        if (segments.Count == 0) {
            return Root;
        }
        var parent = string.Join('/', segments[..^1]);
        var parentPhysical = ToPhysical(parent);
        var physical = Path.Combine(parentPhysical, segments[^1]);
        if (new FileInfo(physical).LinkTarget is null) {
            return ToPhysical(virtualPath); // not a link: every usual check applies
        }
        if (!ShowHidden) {
            RejectHidden(segments);
            if (InspectLink(physical).Status == LinkStatus.Hidden) {
                throw FileBrowserException.NotFound(string.Join('/', segments));
            }
        }
        return physical;
    }

    /// <summary>Where a link found in a listing leads, as far as the client may know.</summary>
    public LinkInfo InspectLink(string physicalLink) {
        string canonical;
        try {
            canonical = CanonicalizeBelowRoot(Split(ToVirtual(physicalLink)));
        } catch (FileBrowserException) {
            return new LinkInfo(LinkStatus.Broken, null); // a loop
        } catch (ArgumentException) {
            return new LinkInfo(LinkStatus.Outside, null);
        }
        if (!IsWithin(_canonicalRoot, canonical)) return new LinkInfo(LinkStatus.Outside, null);
        // Hidden before missing: whether a hidden name exists must not show through a link either.
        if (!ShowHidden && LeadsThroughHidden(canonical)) return new LinkInfo(LinkStatus.Hidden, null);
        if (!Path.Exists(canonical)) return new LinkInfo(LinkStatus.Broken, null);
        return new LinkInfo(LinkStatus.Inside, canonical);
    }

    /// <summary>The virtual path of a canonical physical path inside home (as <see cref="InspectLink"/> returns).</summary>
    public string CanonicalToVirtual(string canonical) {
        if (canonical.Length == _canonicalRoot.Length) return "";
        var relative = canonical[(_canonicalRoot.Length + 1)..];
        return Path.DirectorySeparatorChar == '/' ? relative : relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>
    /// The path as the file system itself spells it. macOS matches names with its own case and Unicode folding,
    /// under which "STRASSE", "strasse" and "straße" are one folder, a match no string comparison here can
    /// reproduce; its realpath(3) returns the stored spelling, so two names for one folder compare equal.
    /// Elsewhere (or if the call fails) the path is returned unchanged: Linux is case-sensitive, and NTFS does not
    /// fold "ß" to "ss", so OrdinalIgnoreCase already matches what the disk does.
    /// </summary>
    public static string TrueSpelling(string physical) {
        if (!OperatingSystem.IsMacOS()) return physical;
        var buffer = Marshal.AllocHGlobal(4096); // PATH_MAX is 1024 on macOS
        try {
            var result = RealPath(physical, buffer);
            return result == IntPtr.Zero ? physical : Marshal.PtrToStringUTF8(result) ?? physical;
        } finally {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("libc", EntryPoint = "realpath", SetLastError = true)]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolved);

    /// <summary>True when physical <paramref name="path"/> is <paramref name="ancestor"/> or lies inside it.</summary>
    public static bool IsSameOrInsidePhysical(string path, string ancestor) => IsWithin(ancestor, path);

    /// <summary>
    /// Removes the physical home path from an OS error message ("Could not find a part of the path
    /// '/srv/files/a/b'" becomes "... '/a/b'"), so server paths never reach a client.
    /// </summary>
    public string Scrub(string message) {
        foreach (var root in _canonicalRoot.Length >= Root.Length ? new[] { _canonicalRoot, Root } : [Root, _canonicalRoot]) {
            message = message.Replace(root + Path.DirectorySeparatorChar, "/", PathComparison).Replace(root, "/", PathComparison);
        }
        return message;
    }

    private static bool HasHiddenAttribute(string path) {
        try {
            return (File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.System)) != 0;
        } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
            return false; // gone (or never there): nothing hidden to protect
        }
    }

    /// <summary>True when the real path below the home folder passes through a hidden entry (a dot-name or the Hidden/System attribute).</summary>
    private bool LeadsThroughHidden(string canonical) {
        if (canonical.Length <= _canonicalRoot.Length) return false;
        var current = _canonicalRoot;
        foreach (var part in canonical[(_canonicalRoot.Length + 1)..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)) {
            current = Path.Combine(current, part);
            if (part.StartsWith('.')) return true;
            if (HasHiddenAttribute(current)) return true;
        }
        return false;
    }

    /// <summary>Hidden entries are treated as absent (404); a new name that would be hidden is refused (400).</summary>
    private void RejectHidden(List<string> segments) {
        var current = Root;
        for (var i = 0; i < segments.Count; i++) {
            current = Path.Combine(current, segments[i]);
            var exists = Path.Exists(current);
            var hidden = segments[i].StartsWith('.') || (exists && HasHiddenAttribute(current));
            if (!hidden) continue;
            if (!exists && i == segments.Count - 1) {
                throw FileBrowserException.BadRequest($"'{segments[i]}' would be a hidden file, and hidden files are turned off on this server.");
            }
            throw FileBrowserException.NotFound(string.Join('/', segments));
        }
    }

    /// <summary>Maps a physical path under <see cref="Root"/> (e.g. from an enumeration) back to its virtual path.</summary>
    public string ToVirtual(string physicalPath) {
        if (physicalPath.Length == Root.Length) {
            return "";
        }
        if (!IsWithin(Root, physicalPath)) {
            throw new ArgumentException($"'{physicalPath}' is not under the home directory.", nameof(physicalPath));
        }
        var relative = physicalPath.AsSpan(Root.Length + 1);
        return Path.DirectorySeparatorChar == '/' ? relative.ToString() : relative.ToString().Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>Joins a folder's virtual path and a single, validated item name.</summary>
    public static string Combine(string virtualDirectory, string name) {
        ValidateName(name);
        var parent = Normalize(virtualDirectory);
        return parent.Length == 0 ? name : $"{parent}/{name}";
    }

    public static string ParentOf(string virtualPath) {
        var normalized = Normalize(virtualPath);
        var slash = normalized.LastIndexOf('/');
        return slash < 0 ? "" : normalized[..slash];
    }

    /// <summary>True when <paramref name="candidate"/> is <paramref name="ancestor"/> or lies inside it (virtual paths).</summary>
    public static bool IsSameOrInside(string candidate, string ancestor) {
        if (ancestor.Length == 0) {
            return true;
        }
        candidate = Fold(candidate);
        ancestor = Fold(ancestor);
        return candidate.Equals(ancestor, PathComparison)
            || (candidate.Length > ancestor.Length
                && candidate[ancestor.Length] == '/'
                && candidate.StartsWith(ancestor, PathComparison));
    }

    /// <summary>Throws unless <paramref name="name"/> is a usable single file or folder name.</summary>
    public static void ValidateName(string? name) {
        if (string.IsNullOrWhiteSpace(name)) {
            throw FileBrowserException.BadRequest("A name is required.");
        }
        if (name is "." or ".." || name.IndexOfAny(InvalidNameChars) >= 0) {
            throw FileBrowserException.BadRequest($"'{name}' is not a valid name.");
        }
        if (name.Length > 255) {
            throw FileBrowserException.BadRequest("Names are limited to 255 characters.");
        }
        if (name != name.Trim() || name.EndsWith('.')) {
            // Windows silently strips these, which would make the name we report a lie.
            throw FileBrowserException.BadRequest($"'{name}' cannot start or end with a space or end with a dot.");
        }
    }

    private static List<string> Split(string? virtualPath) {
        var segments = new List<string>();
        if (string.IsNullOrEmpty(virtualPath)) {
            return segments;
        }
        foreach (var segment in virtualPath.Split(Separators, StringSplitOptions.RemoveEmptyEntries)) {
            if (segment == ".") {
                continue;
            }
            if (segment == ".." || segment.Contains('\0') || (OperatingSystem.IsWindows() && segment.Contains(':'))) {
                throw FileBrowserException.BadRequest($"'{virtualPath}' is not a valid path.");
            }
            segments.Add(segment);
        }
        return segments;
    }

    private static FileBrowserException OutsideHome(string? virtualPath) =>
        FileBrowserException.Forbidden($"'{virtualPath}' is outside the home directory.");

    private static bool IsWithin(string root, string path) {
        root = Fold(root);
        path = Fold(path);
        return path.StartsWith(root, PathComparison)
            && (path.Length == root.Length || path[root.Length] == Path.DirectorySeparatorChar || root.EndsWith(Path.DirectorySeparatorChar));
    }

    /// <summary>
    /// macOS (APFS and HFS+) treats "café" typed as one code point and as "e" + accent as the same name, so paths
    /// are compared in one Unicode form there. Linux and NTFS keep the two forms as different names.
    /// </summary>
    private static string Fold(string path) =>
        OperatingSystem.IsMacOS() && !path.IsNormalized(NormalizationForm.FormC) ? path.Normalize(NormalizationForm.FormC) : path;

    /// <summary>
    /// Walks the virtual segments from the canonical root, resolving each symbolic link on the way,
    /// and returns where the path really leads. Segments that do not exist yet are appended as-is.
    /// Costs one lstat per segment, which is cheap next to the operation that follows.
    /// </summary>
    private string CanonicalizeBelowRoot(List<string> segments) {
        var current = _canonicalRoot;
        var hops = 0;
        foreach (var segment in segments) {
            current = ResolveIfLink(Path.Combine(current, segment), ref hops);
        }
        return current;
    }

    /// <summary>The same walk for an absolute path, from the file system root (used for the home directory itself).</summary>
    internal static string Canonicalize(string absolutePath) {
        var full = Path.GetFullPath(absolutePath);
        var current = Path.GetPathRoot(full)!;
        var hops = 0;
        foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)) {
            current = ResolveIfLink(Path.Combine(current, segment), ref hops);
        }
        return current;
    }

    /// <summary>
    /// If <paramref name="path"/> (whose parent is already canonical) is a symbolic link, follows it the way the
    /// OS does: the link's text is walked segment by segment from the link's folder, so ".." means the parent of
    /// the real folder reached so far, never a lexical "x/.." that would skip a link. <paramref name="hops"/> counts
    /// every link followed in the whole walk, like the kernel's own limit, so nested links cannot multiply the work.
    /// </summary>
    private static string ResolveIfLink(string path, ref int hops) {
        var text = new FileInfo(path).LinkTarget;
        if (text is null) {
            return path; // not a link, or does not exist
        }
        if (++hops > MaxLinkHops) {
            throw FileBrowserException.BadRequest("Too many levels of symbolic links.");
        }
        var root = Path.IsPathRooted(text) ? Path.GetPathRoot(text)! : null;
        var current = root ?? Path.GetDirectoryName(path)!;
        foreach (var segment in (root is null ? text : text[root.Length..]).Split(Separators, StringSplitOptions.RemoveEmptyEntries)) {
            if (segment == ".") continue;
            if (segment == "..") {
                current = Path.GetDirectoryName(current) ?? current; // the root's parent is the root
                continue;
            }
            current = ResolveIfLink(Path.Combine(current, segment), ref hops);
        }
        return current;
    }
}
