using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using YamlDotNet.Core;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
var studio = new Workspace(builder.Configuration["config"], builder.Configuration["draft"], builder.Configuration["published"]);
var port = builder.Configuration.GetValue<int>("port");
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
var app = builder.Build();
app.Use(async (context, next) =>
{
    var request = context.Request;
    if (request.Host.Host != "127.0.0.1" && request.Host.Host != "localhost")
    {
        context.Response.StatusCode = 403;
        return;
    }

    if (request.Headers.TryGetValue("Origin", out var origin) &&
        origin.ToString() != $"http://{request.Host}")
    {
        context.Response.StatusCode = 403;
        return;
    }

    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/workspace", () => new { path = studio.Entrypoint });
app.MapGet("/api/sections/{key}", (string key) => Handle(() => studio.Read(key)));
app.MapPut("/api/sections/{key}", (string key, SectionUpdate update) => Handle(() => studio.Save(key, update)));
app.MapPost("/api/sections/{key}/review", (string key, SectionUpdate update) => Handle(() => studio.Review(key, update)));
app.MapPost("/api/sections/skills/preview", (SkillRequest request) => Handle(() =>
    SkillPreview.RunAsync(studio.Preview("skills", new(request.Version, request.Data)), request.Scene, request.Target, request.Level, request.RangeCheck)
        .GetAwaiter().GetResult()));
app.MapPost("/api/sections/quests/preview", (QuestRequest request) => Handle(() =>
    QuestPreview.RunAsync(studio.Preview("quests", new(request.Version, request.Data)), request).GetAwaiter().GetResult()));
app.MapPost("/api/sections/quests/compatibility", (SectionUpdate update) => Handle(() => studio.Compatibility(update)));
app.Lifetime.ApplicationStarted.Register(() =>
{
    var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
    Console.WriteLine($"内容制作台 {string.Join(", ", addresses!.Addresses)}   配置 {studio.Entrypoint}");
});
app.Run();

static IResult Handle(Func<object> action)
{
    try
    {
        return Results.Ok(action());
    }
    catch (KeyNotFoundException)
    {
        return Results.NotFound();
    }
    catch (WorkspaceConflict error)
    {
        return Results.Conflict(new { error = error.Message });
    }
    catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or YamlException or InvalidOperationException or UnauthorizedAccessException)
    {
        return Results.UnprocessableEntity(new { error = error.GetBaseException().Message });
    }
}

record SectionUpdate(string Version, JsonObject Data);
record SkillRequest(string Version, JsonObject Data, string Scene, string Target, int Level, bool RangeCheck = false);
sealed class WorkspaceConflict(string message) : Exception(message);
