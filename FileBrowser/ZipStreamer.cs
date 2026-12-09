using System.IO.Compression;

namespace TestProject.FileBrowser;

/// <summary>
/// Writes a zip of files and folders directly into a stream (the HTTP response), so downloading a
/// large folder needs neither a temp file nor the whole archive in memory. Bytes start flowing
/// to the browser as soon as the first entry is compressed.
/// </summary>
public static class ZipStreamer {
    // Already-compressed formats gain nothing from deflate; storing them saves a lot of CPU.
    private static readonly HashSet<string> StoredExtensions = new(StringComparer.OrdinalIgnoreCase) {
        ".zip", ".gz", ".7z", ".rar", ".jpg", ".jpeg", ".png", ".gif", ".webp", ".mp3", ".mp4", ".mov", ".mkv", ".pdf", ".docx", ".xlsx", ".pptx",
    };

    /// <summary>Name of the note added to a zip when some items could not be read.</summary>
    public const string SkippedNoteName = "_not included.txt";

    /// <param name="roots">Physical paths of the selected files and folders; each becomes a top-level entry.</param>
    /// <param name="includeHidden">When false, dot-files and Hidden/System entries inside folders are left out.</param>
    /// <returns>
    /// Entries left out because the server could not read them. One unreadable file must not cost the user the
    /// whole download (the response has already started, so it could only be cut off), so each is skipped and
    /// listed in a short note at the top of the zip instead.
    /// </returns>
    public static async Task<IReadOnlyList<string>> WriteAsync(Stream output, IEnumerable<string> roots, bool includeHidden, CancellationToken cancellation) {
        var skipped = new List<string>();
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var topNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // zip tools compare names case-insensitively
        var nextNumber = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Distinct(PathResolver.PathComparer)) {
            // "a/x.txt" and "b/x.txt" would both be "x.txt" at the top: the second becomes "x (2).txt".
            var name = Path.GetFileName(root);
            var top = name;
            if (!topNames.Add(top)) {
                // Remember where numbering stopped for each name, so N copies of one name cost N steps, not N².
                var n = nextNumber.GetValueOrDefault(name, 2);
                do top = FileSystemService.NumberedName(name, n++); while (!topNames.Add(top));
                nextNumber[name] = n;
            }

            if (File.Exists(root)) {
                await AddFileAsync(archive, root, top, skipped, cancellation);
                continue;
            }

            var pending = new Stack<(DirectoryInfo Directory, string Entry)>();
            pending.Push((new DirectoryInfo(root), top));
            while (pending.Count > 0) {
                var (directory, prefix) = pending.Pop();
                var any = false;
                List<FileSystemInfo> entries;
                try {
                    entries = directory.EnumerateFileSystemInfos().ToList();
                } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) {
                    skipped.Add(prefix + "/");
                    continue;
                }
                foreach (var entry in entries) {
                    if (entry.LinkTarget is not null) continue; // never follow links out of the sandbox
                    if (!includeHidden && IsHidden(entry)) continue;
                    any = true;
                    var entryName = $"{prefix}/{entry.Name}";
                    if (entry is DirectoryInfo sub) pending.Push((sub, entryName));
                    else await AddFileAsync(archive, entry.FullName, entryName, skipped, cancellation);
                }
                if (!any) {
                    archive.CreateEntry(prefix + "/"); // keep empty folders
                }
            }
        }

        if (skipped.Count > 0) {
            // A selected item may already use the note's name: never put two entries with one name in the zip.
            var noteName = SkippedNoteName;
            for (var n = 2; !topNames.Add(noteName); n++) noteName = FileSystemService.NumberedName(SkippedNoteName, n);
            var note = archive.CreateEntry(noteName, CompressionLevel.Fastest);
            await using var writer = new StreamWriter(note.Open());
            await writer.WriteLineAsync("The server was not allowed to read these items, so they are not in this zip:");
            await writer.WriteLineAsync();
            foreach (var item in skipped) await writer.WriteLineAsync(item);
        }
        return skipped;
    }

    internal static bool IsHidden(FileSystemInfo entry) =>
        entry.Name.StartsWith('.') || (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;

    private static async Task AddFileAsync(ZipArchive archive, string physical, string relative, List<string> skipped, CancellationToken cancellation) {
        FileStream input;
        try {
            // Opened before the entry is created, so an unreadable file leaves no empty entry behind.
            input = new FileStream(physical, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) {
            skipped.Add(relative);
            return;
        }
        await using var _ = input;
        var level = StoredExtensions.Contains(Path.GetExtension(physical)) ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
        var entry = archive.CreateEntry(relative, level);
        entry.LastWriteTime = File.GetLastWriteTime(physical);
        await using var target = entry.Open();
        await input.CopyToAsync(target, cancellation);
    }
}
