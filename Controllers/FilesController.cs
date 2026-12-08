using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Options;
using TestProject.FileBrowser;
using TestProject.Infrastructure;

namespace TestProject.Controllers;

/// <summary>
/// The file browser's JSON API. Every path parameter is a virtual path relative to the home
/// directory ("" = home). The controller stays thin: validation and disk access live in the
/// FileBrowser services, and failures become ProblemDetails in <see cref="FileBrowserExceptionHandler"/>.
/// </summary>
[ApiController]
[Route("api")]
public sealed class FilesController : ControllerBase {
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    // Shown inline (preview) as themselves; every other type is previewed as plain text. Notably not
    // SVG or HTML: those could run script in this origin.
    private static readonly HashSet<string> InlineImageTypes = new(StringComparer.OrdinalIgnoreCase) {
        "image/png", "image/jpeg", "image/gif", "image/webp", "image/bmp", "image/x-icon",
    };

    private readonly FileSystemService _files;
    private readonly FolderSizeCache _sizes;
    private readonly UploadService _uploads;
    private readonly PathResolver _paths;
    private readonly FileBrowserOptions _options;

    public FilesController(FileSystemService files, FolderSizeCache sizes, UploadService uploads, PathResolver paths, IOptions<FileBrowserOptions> options) {
        _files = files;
        _sizes = sizes;
        _uploads = uploads;
        _paths = paths;
        _options = options.Value;
    }

    /// <summary>What the client needs to know about this server before it starts.</summary>
    [HttpGet("info")]
    public ServerInfo Info() => new(_paths.RootName, _options.ReadOnly, _options.MaxUploadBytes, _options.SearchResultLimit);

    /// <summary>GET api/files?path=docs/2024 — the folder's entries and their counts and sizes.</summary>
    [HttpGet("files")]
    public DirectoryListing List(string? path) => _files.List(path);

    /// <summary>GET api/search?path=docs&amp;q=*.pdf report — recursive name search under a folder.</summary>
    [HttpGet("search")]
    public SearchResponse Search(string? path, string? q, int? limit) =>
        _files.Search(path, q, limit, HttpContext.RequestAborted);

    /// <summary>GET api/sizes?path=docs — recursive size of the folder and of each subfolder (one scan).</summary>
    [HttpGet("sizes")]
    public Task<FolderSizes> Sizes(string? path) => _sizes.GetAsync(path ?? "", HttpContext.RequestAborted);

    /// <summary>
    /// GET api/download?path=a.txt — one file, with HTTP range support (resumable, seekable media).
    /// GET api/download?path=dir or ?path=a&amp;path=b — a zip, streamed as it is built.
    /// &amp;inline=true serves a file for preview instead of as an attachment.
    /// </summary>
    [HttpGet("download")]
    public async Task<IActionResult> Download([FromQuery(Name = "path")] string[] paths, bool inline = false) {
        if (paths.Length == 0) {
            throw FileBrowserException.BadRequest("Choose at least one file or folder to download.");
        }

        var physical = paths.Select(p => _paths.ToPhysical(p)).ToArray();
        if (physical.Length == 1 && System.IO.File.Exists(physical[0])) {
            return inline ? Preview(physical[0]) : PhysicalFile(physical[0], ContentTypeOf(physical[0]), Path.GetFileName(physical[0]), enableRangeProcessing: true);
        }

        foreach (var (virtualPath, p) in paths.Zip(physical)) {
            if (!Path.Exists(p)) throw FileBrowserException.NotFound(PathResolver.Normalize(virtualPath));
        }

        var zipName = physical.Length == 1 ? $"{FileNameOrHome(physical[0])}.zip" : $"{_paths.RootName}-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
        Response.ContentType = "application/zip";
        Response.Headers.ContentDisposition = new System.Net.Mime.ContentDisposition { FileName = zipName }.ToString();
        // ZipArchive writes its headers synchronously; allow that for this response only.
        HttpContext.Features.Get<IHttpBodyControlFeature>()!.AllowSynchronousIO = true;
        await ZipStreamer.WriteAsync(Response.Body, physical, HttpContext.RequestAborted);
        return new EmptyResult();
    }

    /// <summary>POST api/upload?path=docs&amp;conflict=rename — multipart/form-data, streamed to disk.</summary>
    [HttpPost("upload")]
    [Writable]
    [StreamedUpload]
    public Task<BatchResult> Upload([FromQuery] string? path, [FromQuery] ConflictPolicy conflict = ConflictPolicy.Rename) {
        var limit = HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) {
            limit.MaxRequestBodySize = _options.MaxUploadBytes;
        }
        return _uploads.SaveAsync(path, Request, conflict, HttpContext.RequestAborted);
    }

    [HttpPost("folders")]
    [Writable]
    public FileEntry CreateFolder(CreateFolderRequest request) => _files.CreateFolder(request.Parent, request.Name);

    [HttpPost("rename")]
    [Writable]
    public FileEntry Rename(RenameRequest request) => _files.Rename(request.Path, request.NewName);

    [HttpPost("move")]
    [Writable]
    public BatchResult Move(TransferRequest request) => _files.Transfer(request, TransferMode.Move);

    [HttpPost("copy")]
    [Writable]
    public BatchResult Copy(TransferRequest request) => _files.Transfer(request, TransferMode.Copy);

    /// <summary>POST rather than DELETE with a body: several paths at once, and proxies treat DELETE bodies poorly.</summary>
    [HttpPost("delete")]
    [Writable]
    public BatchResult Delete(DeleteRequest request) => _files.Delete(request.Paths);

    private IActionResult Preview(string physical) {
        var type = ContentTypeOf(physical);
        if (!InlineImageTypes.Contains(type)) {
            type = "text/plain; charset=utf-8";
        }
        // Even a mislabelled file must never be run as a page: no sniffing, and a sandbox if it is opened directly.
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        return PhysicalFile(physical, type, enableRangeProcessing: true);
    }

    private string FileNameOrHome(string physical) => Path.GetFileName(physical) is { Length: > 0 } n && physical != _paths.Root ? n : _paths.RootName;

    private static string ContentTypeOf(string physical) =>
        ContentTypes.TryGetContentType(physical, out var type) ? type : "application/octet-stream";
}
