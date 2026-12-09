using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace TestProject.FileBrowser;

/// <summary>
/// Streams a multipart/form-data upload straight to disk, one section at a time.
///
/// Model binding (<c>IFormFile</c>) would first buffer every file to a temp folder and only then hand
/// them over; reading the sections ourselves keeps memory flat and writes each byte once. A file
/// is written under a hidden temporary name, and the files are moved into place only once the whole
/// request has arrived, so a cancelled, cut-off or oversized upload leaves nothing at all behind.
///
/// A part's file name may carry a relative path ("photos/2024/a.jpg"), which is how folder uploads
/// arrive; the folders are created as needed. Every segment is validated like any other name.
/// </summary>
public sealed class UploadService {
    private const int BufferSize = 128 * 1024;

    private readonly PathResolver _paths;
    private readonly FileSystemService _files;
    private readonly FolderSizeCache _sizes;
    private readonly ILogger<UploadService> _logger;
    private readonly FileBrowserOptions _options;

    public UploadService(PathResolver paths, FileSystemService files, FolderSizeCache sizes, IOptions<FileBrowserOptions> options, ILogger<UploadService> logger) {
        _paths = paths;
        _files = files;
        _sizes = sizes;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Room allowed per file for its multipart framing: a boundary plus a few headers carrying its relative path.</summary>
    public const int FramingBytesPerFile = 2048;

    /// <summary>Most files one request may announce, which bounds the framing allowance (and so the request size).</summary>
    public const int MaxAnnouncedFiles = 1_000_000;

    /// <summary>
    /// The request body limit for an upload: <see cref="FileBrowserOptions.MaxUploadBytes"/> of file content plus room
    /// for the multipart framing, which grows with the number of files (the browser says how many it sends, so a
    /// folder of thousands of tiny files is not refused for its headers). The content itself is counted exactly
    /// while it streams in, so this limit only bounds the framing; framing is parsed and dropped, never stored.
    /// </summary>
    public static long RequestLimit(long maxUploadBytes, int announcedFiles = 0) =>
        maxUploadBytes + Math.Max(1L << 20, maxUploadBytes / 64) + (long)Math.Clamp(announcedFiles, 0, MaxAnnouncedFiles) * FramingBytesPerFile;

    /// <summary>
    /// Saves every file of the upload, or none of them if the upload does not arrive whole. Each file is first
    /// written under a hidden temporary name; only when the request has been read to the end (so it was neither
    /// cancelled nor over the size limit) are they put in place. A file that is refused on its own (a bad name, a
    /// name that is taken with <see cref="ConflictPolicy.Fail"/>) is reported and the others are still saved.
    /// </summary>
    public async Task<BatchResult> SaveAsync(string? destination, HttpRequest request, ConflictPolicy policy, CancellationToken cancellation) {
        if (!Enum.IsDefined(policy)) {
            throw FileBrowserException.BadRequest("conflict must be one of: rename, overwrite, fail.");
        }
        var folder = PathResolver.Normalize(destination);
        var folderPhysical = _files.RequireDirectory(folder);

        var boundary = GetBoundary(request.ContentType);
        var reader = new MultipartReader(boundary, request.Body);
        var staged = new List<(string RelativeName, string Temp)>();
        var succeeded = new List<FileEntry>();
        var failed = new List<ItemError>();
        long received = 0;

        try {
            MultipartSection? section;
            while ((section = await reader.ReadNextSectionAsync(cancellation)) is not null) {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                    || !disposition.IsFileDisposition()) {
                    continue; // ordinary form fields are not used; the reader skips their bodies
                }

                var relativeName = HeaderUtilities.RemoveQuotes(
                    disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value ?? "";
                try {
                    Plan(folder, relativeName); // a bad name is refused before its bytes are stored anywhere
                } catch (FileBrowserException ex) {
                    failed.Add(new ItemError(relativeName, ex.Message));
                    continue;
                }

                var temp = Path.Combine(folderPhysical, $".upload-{Guid.NewGuid():N}.tmp");
                staged.Add((relativeName, temp)); // listed first, so the cleanup below finds it whatever happens
                await using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
                received = await CopyCountedAsync(section.Body, output, received, cancellation);
            }
        } catch {
            // Cancelled, cut off, or over the limit: keep nothing, so a retry starts from a clean folder.
            foreach (var (_, temp) in staged) TryDelete(temp);
            throw;
        }

        // The whole request has arrived: put each file in place.
        try {
            foreach (var (relativeName, temp) in staged) {
                try {
                    succeeded.Add(Commit(folder, relativeName, temp, policy));
                } catch (FileBrowserException ex) {
                    failed.Add(new ItemError(relativeName, ex.Message));
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    _logger.LogWarning(ex, "Upload of {Name} failed", relativeName);
                    failed.Add(new ItemError(relativeName, _paths.Scrub(ex.Message)));
                } finally {
                    if (File.Exists(temp)) TryDelete(temp);
                }
            }
        } finally {
            if (succeeded.Count > 0) {
                _sizes.Invalidate(folder);
            }
        }
        return new BatchResult(succeeded, failed);
    }

    /// <summary>Copies one file's bytes, counting them against the limit for the whole upload.</summary>
    private async Task<long> CopyCountedAsync(Stream body, Stream output, long received, CancellationToken cancellation) {
        var max = _options.MaxUploadBytes;
        var buffer = new byte[BufferSize];
        int read;
        while ((read = await body.ReadAsync(buffer, cancellation)) > 0) {
            received += read;
            if (received > max) {
                throw FileBrowserException.TooLarge($"The files add up to more than the {FormatBytes(max)} the server accepts per upload, so none were saved.");
            }
            await output.WriteAsync(buffer.AsMemory(0, read), cancellation);
        }
        return received;
    }

    /// <summary>
    /// Checks a part's relative name (name rules, sandbox, hidden) and works out the folders it needs, without
    /// creating anything, so a rejected name such as "photos/../../x" leaves nothing behind.
    /// </summary>
    private (string Parent, List<string> Directories, string FileName) Plan(string folder, string relativeName) {
        // Same separators as every other path: "\" is a folder separator only on Windows.
        var segments = relativeName.Split(OperatingSystem.IsWindows() ? ['/', '\\'] : ['/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) {
            throw FileBrowserException.BadRequest("An uploaded file has no name.");
        }
        var parent = folder;
        var directories = new List<string>();
        foreach (var directory in segments[..^1]) {
            parent = PathResolver.Combine(parent, directory);
            var physicalDirectory = _paths.ToPhysical(parent);
            if (File.Exists(physicalDirectory)) {
                throw FileBrowserException.Conflict($"'{parent}' is a file, so it cannot hold '{segments[^1]}'.");
            }
            directories.Add(physicalDirectory);
        }
        var fileName = segments[^1];
        try {
            _paths.ToPhysical(PathResolver.Combine(parent, fileName));
        } catch (FileBrowserException ex) when (ex.StatusCode == StatusCodes.Status404NotFound) {
            // Its folder is reachable, so a hidden item (or a link to one) has this name. Never replace it, and say
            // what copy and move say, rather than an odd "does not exist".
            throw FileBrowserException.Conflict($"'{fileName}' cannot be used in this folder.");
        }
        return (parent, directories, fileName);
    }

    /// <summary>Moves a fully received file from its temporary name to its place (creating its folders).</summary>
    private FileEntry Commit(string folder, string relativeName, string temp, ConflictPolicy policy) {
        var (parent, directories, fileName) = Plan(folder, relativeName); // again: the disk may have changed meanwhile

        // Create (or reuse) the sub folders of a folder upload, remembering the ones that are new.
        var created = new List<string>();
        try {
            foreach (var physicalDirectory in directories) {
                if (!Directory.Exists(physicalDirectory)) {
                    Directory.CreateDirectory(physicalDirectory);
                    created.Add(physicalDirectory);
                }
            }
            var parentPhysical = _paths.ToPhysical(parent);
            // Claim the final name only now (another upload may have taken it meanwhile); the claim is atomic.
            using var slot = _files.ReserveName(parentPhysical, fileName, incomingIsDirectory: false, policy);
            File.Move(temp, slot.Physical, overwrite: true); // replaces our placeholder, or the file Overwrite targets
            slot.Commit();
            return _files.Describe(PathResolver.Combine(parent, slot.Name));
        } catch {
            for (var i = created.Count - 1; i >= 0; i--) {
                TryRemoveEmptyFolder(created[i]);
            }
            throw;
        }
    }

    private static string FormatBytes(long bytes) {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} bytes" : $"{value:0.#} {units[unit]}";
    }

    private void TryRemoveEmptyFolder(string path) {
        try {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            _logger.LogWarning(ex, "Could not remove folder {Path} after a failed upload", path);
        }
    }

    private static string GetBoundary(string? contentType) {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType)
            || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)) {
            throw FileBrowserException.BadRequest("Uploads must be sent as multipart/form-data.");
        }
        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 200) {
            throw FileBrowserException.BadRequest("The multipart boundary is missing or too long.");
        }
        return boundary;
    }

    private void TryDelete(string path) {
        try {
            File.Delete(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            _logger.LogWarning(ex, "Could not remove temporary upload {Path}", path);
        }
    }
}
