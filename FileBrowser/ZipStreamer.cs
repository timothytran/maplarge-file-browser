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

    /// <param name="roots">Physical paths of the selected files and folders; each becomes a top-level entry.</param>
    public static async Task WriteAsync(Stream output, IEnumerable<string> roots, CancellationToken cancellation) {
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var root in roots) {
            var baseLength = (Path.GetDirectoryName(root)?.Length ?? 0) + 1;
            if (File.Exists(root)) {
                await AddFileAsync(archive, root, root[baseLength..], cancellation);
                continue;
            }

            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(root));
            while (pending.Count > 0) {
                var directory = pending.Pop();
                var any = false;
                foreach (var entry in directory.EnumerateFileSystemInfos()) {
                    if (entry.LinkTarget is not null) continue; // never follow links out of the sandbox
                    any = true;
                    if (entry is DirectoryInfo sub) pending.Push(sub);
                    else await AddFileAsync(archive, entry.FullName, entry.FullName[baseLength..], cancellation);
                }
                if (!any) {
                    archive.CreateEntry(EntryName(directory.FullName[baseLength..]) + "/"); // keep empty folders
                }
            }
        }
    }

    private static async Task AddFileAsync(ZipArchive archive, string physical, string relative, CancellationToken cancellation) {
        var level = StoredExtensions.Contains(Path.GetExtension(physical)) ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
        var entry = archive.CreateEntry(EntryName(relative), level);
        entry.LastWriteTime = File.GetLastWriteTime(physical);
        await using var input = new FileStream(physical, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        await using var target = entry.Open();
        await input.CopyToAsync(target, cancellation);
    }

    private static string EntryName(string relative) => relative.Replace('\\', '/');
}
