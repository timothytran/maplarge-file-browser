using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace TestProject.FileBrowser;

/// <summary>
/// Streams a multipart/form-data upload straight to disk, one section at a time.
///
/// Model binding (<c>IFormFile</c>) would first buffer every file to a temp folder and only then hand
/// them over; reading the sections ourselves keeps memory flat and writes each byte once. A file
/// is written under a hidden temporary name and moved into place when complete, so a cancelled
/// or failed upload never leaves a half-written file that looks real.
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

    public UploadService(PathResolver paths, FileSystemService files, FolderSizeCache sizes, ILogger<UploadService> logger) {
        _paths = paths;
        _files = files;
        _sizes = sizes;
        _logger = logger;
    }

    public async Task<BatchResult> SaveAsync(string? destination, HttpRequest request, ConflictPolicy policy, CancellationToken cancellation) {
        var folder = PathResolver.Normalize(destination);
        _files.RequireDirectory(folder);

        var boundary = GetBoundary(request.ContentType);
        var reader = new MultipartReader(boundary, request.Body);
        var succeeded = new List<FileEntry>();
        var failed = new List<ItemError>();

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
                    succeeded.Add(await SaveSectionAsync(folder, relativeName, section.Body, policy, cancellation));
                } catch (FileBrowserException ex) {
                    failed.Add(new ItemError(relativeName, ex.Message));
                } catch (IOException ex) {
                    _logger.LogWarning(ex, "Upload of {Name} failed", relativeName);
                    failed.Add(new ItemError(relativeName, ex.Message));
                }
            }
        } finally {
            if (succeeded.Count > 0) {
                _sizes.Invalidate(folder);
            }
        }
        return new BatchResult(succeeded, failed);
    }

    private async Task<FileEntry> SaveSectionAsync(string folder, string relativeName, Stream body, ConflictPolicy policy, CancellationToken cancellation) {
        var segments = relativeName.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) {
            throw FileBrowserException.BadRequest("An uploaded file has no name.");
        }

        // Create (or reuse) the sub folders of a folder upload.
        var parent = folder;
        foreach (var directory in segments[..^1]) {
            parent = PathResolver.Combine(parent, directory);
            var physicalDirectory = _paths.ToPhysical(parent);
            if (File.Exists(physicalDirectory)) {
                throw FileBrowserException.Conflict($"'{parent}' is a file, so it cannot hold '{segments[^1]}'.");
            }
            Directory.CreateDirectory(physicalDirectory);
        }

        var fileName = segments[^1];
        PathResolver.ValidateName(fileName);
        var parentPhysical = _paths.ToPhysical(parent);
        var temp = Path.Combine(parentPhysical, $".upload-{Guid.NewGuid():N}.tmp");

        try {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true)) {
                await body.CopyToAsync(output, BufferSize, cancellation);
            }
            // Decide the final name only now: another upload may have taken it in the meantime.
            var finalName = _files.ResolveConflict(parentPhysical, fileName, incomingIsDirectory: false, policy);
            var target = PathResolver.Combine(parent, finalName);
            File.Move(temp, _paths.ToPhysical(target), overwrite: policy == ConflictPolicy.Overwrite);
            return _files.Describe(target);
        } catch {
            TryDelete(temp);
            throw;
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
        } catch (IOException ex) {
            _logger.LogWarning(ex, "Could not remove temporary upload {Path}", path);
        }
    }
}
