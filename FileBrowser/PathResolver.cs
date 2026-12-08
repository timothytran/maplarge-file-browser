using Microsoft.Extensions.Options;

namespace TestProject.FileBrowser;

/// <summary>
/// The only way a client-supplied path becomes a physical path. It is the sandbox of the app:
/// "..", absolute paths, drive letters and symbolic links that lead outside the home
/// directory are all rejected here, so the rest of the code can trust what it is given.
/// </summary>
public sealed class PathResolver {
    private const int MaxLinkHops = 40; // same order as the kernel's own loop limit

    private static readonly char[] InvalidNameChars =
        Path.GetInvalidFileNameChars().Union(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToArray();

    /// <summary>Windows and macOS file systems are case-insensitive by default; Linux is not.</summary>
    public static StringComparison PathComparison { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static StringComparer PathComparer { get; } =
        PathComparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>Home directory as configured (made absolute), without a trailing separator.</summary>
    public string Root { get; }

    /// <summary>Home directory with every symbolic link along it resolved, used for containment checks.</summary>
    private readonly string _canonicalRoot;

    public PathResolver(IOptions<FileBrowserOptions> options, IHostEnvironment environment)
        : this(Path.Combine(environment.ContentRootPath, options.Value.HomeDirectory)) { }

    internal PathResolver(string homeDirectory) {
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
    /// Accepts either separator, ignores empty and "." segments, and rejects "..".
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
        if (!IsWithin(_canonicalRoot, CanonicalizeBelowRoot(segments))) {
            throw OutsideHome(virtualPath);
        }
        return physical;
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
        foreach (var segment in virtualPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)) {
            if (segment == ".") {
                continue;
            }
            if (segment == ".." || segment.Contains(':') || segment.Contains('\0')) {
                throw FileBrowserException.BadRequest($"'{virtualPath}' is not a valid path.");
            }
            segments.Add(segment);
        }
        return segments;
    }

    private static FileBrowserException OutsideHome(string? virtualPath) =>
        FileBrowserException.Forbidden($"'{virtualPath}' is outside the home directory.");

    private static bool IsWithin(string root, string path) =>
        path.StartsWith(root, PathComparison)
        && (path.Length == root.Length || path[root.Length] == Path.DirectorySeparatorChar || root.EndsWith(Path.DirectorySeparatorChar));

    /// <summary>
    /// Walks the virtual segments from the canonical root, resolving each symbolic link on the way,
    /// and returns where the path really leads. Segments that do not exist yet are appended as-is.
    /// Costs one lstat per segment, which is cheap next to the operation that follows.
    /// </summary>
    private string CanonicalizeBelowRoot(List<string> segments) {
        var current = _canonicalRoot;
        foreach (var segment in segments) {
            current = ResolveIfLink(Path.Combine(current, segment));
        }
        return current;
    }

    /// <summary>The same walk for an absolute path, from the file system root (used for the home directory itself).</summary>
    internal static string Canonicalize(string absolutePath, int depth = 0) {
        var full = Path.GetFullPath(absolutePath);
        var current = Path.GetPathRoot(full)!;
        foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)) {
            current = ResolveIfLink(Path.Combine(current, segment), depth);
        }
        return current;
    }

    private static string ResolveIfLink(string path, int depth = 0) {
        for (var hop = depth; hop < MaxLinkHops; hop++) {
            FileSystemInfo info = new FileInfo(path);
            if (info.LinkTarget is null) {
                return path; // not a link, or does not exist
            }
            var target = info.ResolveLinkTarget(returnFinalTarget: false);
            if (target is null) {
                return path;
            }
            // A link target may itself contain links in its parent folders, so canonicalize those too.
            var parent = Path.GetDirectoryName(target.FullName);
            path = parent is null ? target.FullName : Path.Combine(Canonicalize(parent, hop + 1), target.Name);
        }
        throw FileBrowserException.BadRequest("Too many levels of symbolic links.");
    }
}
