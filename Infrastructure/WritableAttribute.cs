using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using TestProject.FileBrowser;

namespace TestProject.Infrastructure;

/// <summary>
/// Marks an action that changes the disk. When <see cref="FileBrowserOptions.ReadOnly"/> is on, the
/// action is refused with 403 before it runs, so read-only mode is enforced in one place instead of
/// in every method.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class WritableAttribute : Attribute, IResourceFilter {
    public void OnResourceExecuting(ResourceExecutingContext context) {
        var options = context.HttpContext.RequestServices.GetRequiredService<IOptions<FileBrowserOptions>>().Value;
        if (options.ReadOnly) {
            context.Result = new ObjectResult(new ProblemDetails {
                Status = StatusCodes.Status403Forbidden,
                Detail = "The file browser is in read-only mode.",
            }) { StatusCode = StatusCodes.Status403Forbidden };
        }
    }

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}
