namespace TestProject.FileBrowser;

/// <summary>
/// Settings bound from the "FileBrowser" configuration section. Every value can be overridden
/// without touching code, e.g. by an environment variable (<c>FileBrowser__HomeDirectory=/srv/files</c>)
/// or a command line switch (<c>--FileBrowser:HomeDirectory=/srv/files</c>).
/// </summary>
public sealed class FileBrowserOptions {
    public const string SectionName = "FileBrowser";

    /// <summary>
    /// The folder the browser is rooted at. Nothing outside it can be read or written.
    /// A relative path is resolved against the app's content root.
    /// </summary>
    public string HomeDirectory { get; set; } = "App_Data/home";

    /// <summary>When true every endpoint that changes the disk answers 403.</summary>
    public bool ReadOnly { get; set; }

    /// <summary>Show dot-files and files with the Hidden/System attribute.</summary>
    public bool ShowHiddenFiles { get; set; }

    /// <summary>
    /// Most bytes of file content one upload may carry, all files together: the same figure the browser checks before
    /// sending. (The request itself may be slightly larger, for the form framing around each file.)
    /// </summary>
    public long MaxUploadBytes { get; set; } = 1L * 1024 * 1024 * 1024; // 1 GiB

    /// <summary>Default and upper bound for the number of hits one search returns.</summary>
    public int SearchResultLimit { get; set; } = 500;
    public int MaxSearchResultLimit { get; set; } = 5000;

    /// <summary>How long a computed folder-size breakdown is reused before it is recalculated.</summary>
    public TimeSpan FolderSizeCacheDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Folder-size scans of very large trees give up after this long and report partial totals.</summary>
    public TimeSpan FolderSizeTimeout { get; set; } = TimeSpan.FromSeconds(20);
}
