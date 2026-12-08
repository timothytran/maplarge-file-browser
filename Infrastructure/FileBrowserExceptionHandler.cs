using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using TestProject.FileBrowser;

namespace TestProject.Infrastructure;

/// <summary>
/// Maps expected failures to RFC 7807 ProblemDetails JSON so the client always gets the same error
/// shape: <see cref="FileBrowserException"/> keeps its status, a missing file is a 404, a permission
/// problem a 403 and an I/O clash (file in use, disk full...) a 409. Anything else falls through to
/// the default 500 handler.
/// </summary>
public sealed class FileBrowserExceptionHandler : IExceptionHandler {
    private readonly IProblemDetailsService _problemDetails;
    private readonly ILogger<FileBrowserExceptionHandler> _logger;

    public FileBrowserExceptionHandler(IProblemDetailsService problemDetails, ILogger<FileBrowserExceptionHandler> logger) {
        _problemDetails = problemDetails;
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellation) {
        var (status, detail) = exception switch {
            FileBrowserException e => (e.StatusCode, e.Message),
            FileNotFoundException or DirectoryNotFoundException => (StatusCodes.Status404NotFound, "The file or folder no longer exists."),
            UnauthorizedAccessException => (StatusCodes.Status403Forbidden, "The server is not allowed to access that file or folder."),
            IOException e => (StatusCodes.Status409Conflict, e.Message),
            OperationCanceledException when context.RequestAborted.IsCancellationRequested => (499, "The request was cancelled."),
            _ => (0, ""),
        };
        if (status == 0) {
            return false;
        }
        if (status >= 500 || exception is IOException or UnauthorizedAccessException) {
            _logger.LogWarning(exception, "{Method} {Path} failed", context.Request.Method, context.Request.Path);
        }
        if (context.Response.HasStarted || status == 499) {
            return true; // nothing useful can be written any more
        }

        context.Response.StatusCode = status;
        return await _problemDetails.TryWriteAsync(new ProblemDetailsContext {
            HttpContext = context,
            Exception = exception,
            ProblemDetails = new ProblemDetails { Status = status, Detail = detail },
        });
    }
}
