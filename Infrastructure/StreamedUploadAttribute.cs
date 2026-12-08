using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace TestProject.Infrastructure;

/// <summary>
/// For actions that read a multipart body themselves (see <see cref="FileBrowser.UploadService"/>).
/// MVC's form value providers would otherwise read, and buffer, the whole body while binding the
/// action's other parameters, leaving nothing for the streaming reader. Removing them keeps the
/// body untouched until the action runs.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class StreamedUploadAttribute : Attribute, IResourceFilter {
    public void OnResourceExecuting(ResourceExecutingContext context) {
        var factories = context.ValueProviderFactories;
        factories.RemoveType<FormValueProviderFactory>();
        factories.RemoveType<FormFileValueProviderFactory>();
        factories.RemoveType<JQueryFormValueProviderFactory>();
    }

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}
