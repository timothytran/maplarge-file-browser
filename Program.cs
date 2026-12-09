using System.Text.Json.Serialization;
using TestProject.FileBrowser;
using TestProject.Infrastructure;

namespace TestProject {
    public class Program {
        public static void Main(string[] args) {
            var builder = WebApplication.CreateBuilder(args);

            // The home directory and limits come from the "FileBrowser" section (appsettings.json),
            // which environment variables (FileBrowser__HomeDirectory) and command line switches override.
            builder.Services.Configure<FileBrowserOptions>(builder.Configuration.GetSection(FileBrowserOptions.SectionName));
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<PathResolver>();
            builder.Services.AddSingleton<FolderSizeCache>();
            builder.Services.AddSingleton<FileSystemService>();
            builder.Services.AddSingleton<UploadService>();

            builder.Services.AddProblemDetails();
            builder.Services.AddExceptionHandler<FileBrowserExceptionHandler>();
            builder.Services.AddControllers(o => o.Filters.Add<FileBrowserExceptionFilter>())
                // Enums travel as names only: "conflict": 7 is a 400, not a silent Rename.
                .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));

            var app = builder.Build();

            // Resolve the home directory now so a bad setting fails at startup, not on the first request.
            var home = app.Services.GetRequiredService<PathResolver>();
            app.Logger.LogInformation("Serving files from {Home}", home.Root);

            app.UseExceptionHandler();
            app.UseMiddleware<SameOriginWritesMiddleware>();
            app.UseDefaultFiles();
            app.UseStaticFiles(new StaticFileOptions {
                // In development, always revalidate (cheap with ETags) so an edited script is never served stale.
                OnPrepareResponse = ctx => {
                    if (app.Environment.IsDevelopment()) ctx.Context.Response.Headers.CacheControl = "no-cache";
                },
            });
            app.MapControllers();
            // An unknown API route gets the same ProblemDetails shape as every other error.
            app.Map("api/{**rest}", () => Results.Problem(detail: "There is no such API endpoint.", statusCode: StatusCodes.Status404NotFound));
            // Deep links such as /browse/docs/2024?q=report load the single page app, which reads the URL.
            app.MapFallbackToFile("browse/{**path}", "index.html");

            app.Run();
        }
    }
}
