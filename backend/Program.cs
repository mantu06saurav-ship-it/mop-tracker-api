using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.FileProviders;
using MopTracker.Api.Data;
using MopTracker.Api.Endpoints;
using MopTracker.Api.Infrastructure;
using MopTracker.Api.Services;

// MOP Tracker API (ASP.NET Core). One app serves both:
//   /backend/...  the JSON API (and uploaded avatars at /backend/uploads/...)
//   everything else: the Next.js frontend, exported as static files into wwwroot/
// Scraping is not done here: it is the separate scraper/ app, run by Windows Task Scheduler.

var builder = WebApplication.CreateBuilder(args);
if (builder.Environment.IsDevelopment())
{
    // Local runs use the same (uncommitted) settings file as the server, if present.
    builder.Configuration.AddJsonFile("appsettings.Production.json", optional: true);
}

var settings = builder.Configuration.Get<AppSettings>() ?? new AppSettings();
settings.Validate();

const long maxUploadBytes = 100L * 1024 * 1024;
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = maxUploadBytes);
builder.Services.Configure<IISServerOptions>(o => o.MaxRequestBodySize = maxUploadBytes);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = maxUploadBytes);
builder.Services.ConfigureHttpJsonOptions(o => Json.Configure(o.SerializerOptions));

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<UploadsFolder>();
builder.Services.AddSingleton<Schema>();
builder.Services.AddSingleton<DashboardService>();
builder.Services.AddSingleton<AuditService>();
builder.Services.AddSingleton<EmailService>();
builder.Services.AddSingleton<SnapshotService>();
builder.Services.AddHostedService<EmailScheduler>();

var corsOrigins = settings.CorsOriginList;
if (corsOrigins.Length > 0)
{
    builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
        p.WithOrigins(corsOrigins).AllowCredentials().AllowAnyMethod().AllowAnyHeader()));
}

var app = builder.Build();

await app.Services.GetRequiredService<Schema>().EnsureAllTablesAsync();

if (corsOrigins.Length > 0) app.UseCors();
app.UseMiddleware<ApiErrorMiddleware>();

var uploads = app.Services.GetRequiredService<UploadsFolder>();
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(uploads.RootPath),
    RequestPath = "/backend/uploads",
});

// Frontend: /dashboard → /dashboard/ → wwwroot/dashboard/index.html
var webRoot = app.Environment.WebRootFileProvider;
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "/";
    if (path == "/") { context.Response.Redirect("/dashboard/"); return; }

    // Next.js prefetch files: the browser asks for ".../__next.A.B.__PAGE__.txt", the static
    // export stores it as ".../__next.A/B/__PAGE__.txt".
    var slash = path.LastIndexOf('/');
    var name = path[(slash + 1)..];
    if (name.StartsWith("__next.", StringComparison.Ordinal) && name.EndsWith(".txt", StringComparison.Ordinal)
        && !webRoot.GetFileInfo(path).Exists)
    {
        var parts = name[7..^4].Split('.');
        if (parts.Length > 1)
        {
            var rewritten = path[..(slash + 1)] + "__next." + parts[0] + "/" + string.Join('/', parts[1..]) + ".txt";
            if (webRoot.GetFileInfo(rewritten).Exists) context.Request.Path = rewritten;
        }
    }
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();

// Routing after the static files: otherwise the catch-all 404 routes below match first and
// static files (pages, avatars) are never served.
app.UseRouting();

var api = app.MapGroup("/backend");
api.MapGet("/health", () => Results.Json(new { status = "ok" }, Json.Options));
AuthEndpoints.Map(api);
AdminEndpoints.Map(api);
DataEndpoints.Map(api);
ReportEndpoints.Map(api);

app.MapFallback("/backend/{**path}", () => Results.Json(new { detail = "Not Found" }, Json.Options, statusCode: 404));
app.MapFallback(async context =>
{
    // Any other unknown path: the frontend's own 404 page.
    var notFound = app.Environment.WebRootFileProvider.GetFileInfo("404.html");
    context.Response.StatusCode = 404;
    if (notFound.Exists)
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(notFound);
    }
});

app.Logger.LogInformation("MOP Tracker API started.");
app.Run();
