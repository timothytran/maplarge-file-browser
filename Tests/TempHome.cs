using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TestProject.FileBrowser;

namespace TestProject.Tests;

/// <summary>A throw-away home directory with the services wired to it, deleted after each test.</summary>
public sealed class TempHome : IDisposable {
    public string Root { get; }
    public PathResolver Paths { get; }
    public FolderSizeCache Sizes { get; }
    public FileSystemService Files { get; }
    public FileBrowserOptions Options { get; } = new();

    public TempHome() {
        Root = Path.Combine(Path.GetTempPath(), "fb-tests-" + Guid.NewGuid().ToString("N"));
        Paths = new PathResolver(Root);
        var options = Microsoft.Extensions.Options.Options.Create(Options);
        Sizes = new FolderSizeCache(Paths, options, TimeProvider.System);
        Files = new FileSystemService(Paths, Sizes, options, NullLogger<FileSystemService>.Instance);
    }

    /// <summary>Creates a file (and its folders) with <paramref name="bytes"/> bytes of content.</summary>
    public string File(string virtualPath, int bytes = 1) {
        var physical = Path.Combine(Root, virtualPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(physical)!);
        System.IO.File.WriteAllBytes(physical, new byte[bytes]);
        return physical;
    }

    public string Folder(string virtualPath) =>
        Directory.CreateDirectory(Path.Combine(Root, virtualPath.Replace('/', Path.DirectorySeparatorChar))).FullName;

    public bool Exists(string virtualPath) => Path.Exists(Path.Combine(Root, virtualPath.Replace('/', Path.DirectorySeparatorChar)));

    public void Dispose() {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
    }
}
