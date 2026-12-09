using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using TestProject.FileBrowser;

namespace TestProject.Infrastructure;

/// <summary>
/// Maps expected failures to RFC 7807 ProblemDetails JSON so the client always gets the same error
/// shape: <see cref="FileBrowserException"/> keeps its status, a request Kestrel rejected (body too large...)
/// keeps Kestrel's status, a missing file is a 404, a permission problem a 403 and an I/O clash
/// (file in use, disk full...) a 409. Server paths are removed from every message. Anything else is a 500.
/// </summary>
public static class FileBrowserErrors {
    /// <summary>Status and client-facing message for <paramref name="exception"/>, or status 0 when it is not an expected failure.</summary>
    public static (int Status, string Detail) Describe(Exception exception, HttpContext context, PathResolver paths) => exception switch {
        FileBrowserException e => (e.StatusCode, e.Message),
        BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } =>
            (StatusCodes.Status413PayloadTooLarge, "The upload is larger than the server allows."),
        BadHttpRequestException e => (e.StatusCode, "The request could not be read."),
        FileNotFoundException or DirectoryNotFoundException => (StatusCodes.Status404NotFound, "The file or folder no longer exists."),
        UnauthorizedAccessException => (StatusCodes.Status403Forbidden, "The server is not allowed to access that file or folder."),
        IOException e => (StatusCodes.Status409Conflict, paths.Scrub(e.Message)),
        OperationCanceledException when context.RequestAborted.IsCancellationRequested => (499, "The request was cancelled."),
        _ => (0, ""),
    };

    /// <summary>
    /// Writes the problem response. Returns false when nothing could be written (the response had already
    /// started, e.g. halfway through a zip): the connection is then aborted so the client sees a failed
    /// download instead of a truncated file that looks complete.
    /// </summary>
    public static async Task<bool> WriteAsync(HttpContext context, Exception exception, int status, string detail, ILogger logger) {
        if (status >= 500 || exception is IOException and not BadHttpRequestException or UnauthorizedAccessException) {
            logger.LogWarning(exception, "{Method} {Path} failed", context.Request.Method, context.Request.Path);
        }
        if (status == 499) {
            return true;
        }
        if (context.Response.HasStarted) {
            context.Abort();
            return true;
        }
        context.Response.StatusCode = status;
        var problems = context.RequestServices.GetRequiredService<IProblemDetailsService>();
        await problems.TryWriteAsync(new ProblemDetailsContext {
            HttpContext = context,
            Exception = exception,
            ProblemDetails = new ProblemDetails { Status = status, Detail = detail },
        });
        return true;
    }
}

/// <summary>
/// Handles expected failures thrown by controller actions before they reach the exception middleware,
/// which would otherwise log every 400/404 as "An unhandled exception has occurred" with a stack trace.
/// </summary>
public sealed class FileBrowserExceptionFilter : IAsyncExceptionFilter {
    private readonly PathResolver _paths;
    private readonly ILogger<FileBrowserExceptionFilter> _logger;

    public FileBrowserExceptionFilter(PathResolver paths, ILogger<FileBrowserExceptionFilter> logger) {
        _paths = paths;
        _logger = logger;
    }

    public async Task OnExceptionAsync(ExceptionContext context) {
        var (status, detail) = FileBrowserErrors.Describe(context.Exception, context.HttpContext, _paths);
        if (status == 0) {
            return; // a real bug: let the middleware log it and answer 500
        }
        context.ExceptionHandled = await FileBrowserErrors.WriteAsync(context.HttpContext, context.Exception, status, detail, _logger);
        if (context.ExceptionHandled) {
            context.Result = new EmptyResult();
        }
    }
}

/// <summary>The same mapping for failures outside MVC (middleware, model binding of the request body...).</summary>
public sealed class FileBrowserExceptionHandler : IExceptionHandler {
    private readonly PathResolver _paths;
    private readonly ILogger<FileBrowserExceptionHandler> _logger;

    public FileBrowserExceptionHandler(PathResolver paths, ILogger<FileBrowserExceptionHandler> logger) {
        _paths = paths;
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellation) {
        var (status, detail) = FileBrowserErrors.Describe(exception, context, _paths);
        return status != 0 && await FileBrowserErrors.WriteAsync(context, exception, status, detail, _logger);
    }
}
