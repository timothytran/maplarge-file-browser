namespace TestProject.FileBrowser;

/// <summary>
/// An expected failure the client should hear about (bad path, missing file, name clash...).
/// <see cref="Infrastructure.FileBrowserExceptionHandler"/> turns it into a ProblemDetails response
/// with <see cref="StatusCode"/>; anything else is a 500.
/// </summary>
public sealed class FileBrowserException : Exception {
    public int StatusCode { get; }

    private FileBrowserException(int statusCode, string message) : base(message) {
        StatusCode = statusCode;
    }

    public static FileBrowserException BadRequest(string message) => new(StatusCodes.Status400BadRequest, message);
    public static FileBrowserException Forbidden(string message) => new(StatusCodes.Status403Forbidden, message);
    public static FileBrowserException NotFound(string virtualPath) =>
        new(StatusCodes.Status404NotFound, $"'{Display(virtualPath)}' does not exist.");
    public static FileBrowserException Conflict(string message) => new(StatusCodes.Status409Conflict, message);
    public static FileBrowserException TooLarge(string message) => new(StatusCodes.Status413PayloadTooLarge, message);

    internal static string Display(string virtualPath) => virtualPath.Length == 0 ? "/" : virtualPath;
}
