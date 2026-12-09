namespace TestProject.Infrastructure;

/// <summary>
/// Blocks cross-site requests that change files (CSRF). Any web page can make the browser send a
/// multipart upload or form POST to this server without asking, so every write must prove it comes from
/// this app: it carries the <c>X-File-Browser</c> header, which a cross-site page cannot add without a CORS
/// preflight that this server never approves. As a second line, a write whose Origin or Sec-Fetch-Site says
/// another site is refused even with the header. POST api/download only reads, so it is exempt: a
/// cross-site page can make the browser download a zip, but never see what is in it.
/// </summary>
public sealed class SameOriginWritesMiddleware {
    public const string HeaderName = "X-File-Browser";

    private readonly RequestDelegate _next;

    public SameOriginWritesMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext context) {
        var request = context.Request;
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method)
            || !request.Path.StartsWithSegments("/api")
            || request.Path.Equals("/api/download", StringComparison.OrdinalIgnoreCase)) { // a read: a form POST of a long selection

            return _next(context);
        }
        if (!request.Headers.ContainsKey(HeaderName) || IsCrossSite(request)) {
            return Results.Problem(
                detail: "Changes must come from the file browser itself (cross-site request refused).",
                statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
        }
        return _next(context);
    }

    private static bool IsCrossSite(HttpRequest request) {
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site is "cross-site" or "same-site") {
            return true;
        }
        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0 || origin == "null") {
            return origin == "null";
        }
        return !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
