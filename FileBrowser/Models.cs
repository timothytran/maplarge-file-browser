using System.Text.Json.Serialization;

namespace TestProject.FileBrowser;

// The JSON contract of the API. Paths are always "virtual": relative to the home directory,
// separated by '/', and "" for the home directory itself. Physical paths never leave the server.

public sealed record FileEntry(
    string Name,
    string Path,
    bool IsDirectory,
    long? Size,            // null for folders: their size is computed separately (see FolderSizes)
    DateTime Modified);    // UTC

public sealed record ListingTotals(int FolderCount, int FileCount, long FileBytes);

public sealed record DirectoryListing(string Path, IReadOnlyList<FileEntry> Entries, ListingTotals Totals);

public sealed record SearchResponse(
    string Path,
    string Query,
    IReadOnlyList<FileEntry> Results,
    ListingTotals Totals,
    bool Truncated,        // more matches exist than were returned
    int Scanned,           // entries looked at
    long ElapsedMs);

public sealed record FolderSize(long Bytes, int Files, int Folders);

/// <summary>Recursive size of a folder, plus the same figure for each of its immediate subfolders.</summary>
public sealed record FolderSizes(
    string Path,
    FolderSize Total,
    IReadOnlyDictionary<string, FolderSize> Children,
    bool Partial);         // the scan hit its time limit; figures are lower bounds

[JsonConverter(typeof(JsonStringEnumConverter<ConflictPolicy>))]
public enum ConflictPolicy {
    /// <summary>Keep both: the incoming item gets a free name such as "report (2).pdf".</summary>
    Rename,
    /// <summary>Replace the existing item.</summary>
    Overwrite,
    /// <summary>Leave the existing item and report the conflict.</summary>
    Fail,
}

public enum TransferMode { Move, Copy }

public sealed record TransferRequest(IReadOnlyList<string> Sources, string Destination, ConflictPolicy Conflict = ConflictPolicy.Rename);

public sealed record DeleteRequest(IReadOnlyList<string> Paths);

public sealed record RenameRequest(string Path, string NewName);

public sealed record CreateFolderRequest(string Parent, string Name);

public sealed record ItemError(string Path, string Error);

/// <summary>Outcome of an operation on many items: each one succeeds or fails on its own.</summary>
public sealed record BatchResult(IReadOnlyList<FileEntry> Succeeded, IReadOnlyList<ItemError> Failed);

public sealed record ServerInfo(string HomeName, bool ReadOnly, long MaxUploadBytes, int SearchResultLimit);
