using Seance.Core;
using Seance.Mcp;

// stdio (default):   dotnet run --project src/Seance.Mcp
// HTTP + SSE:        dotnet run --project src/Seance.Mcp -- --http [--urls http://127.0.0.1:5280]
var http = args.Contains("--http");

if (!http)
{
    var builder = Host.CreateApplicationBuilder(args);
    // stdout carries the protocol; every log line must go to stderr.
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Services.AddSeanceCore();
    builder.Services.AddMcpServer()
        .WithStdioServerTransport()
        .WithTools<SeanceTools>();
    await builder.Build().RunAsync();
}
else
{
    var builder = WebApplication.CreateBuilder(args.Where(a => a != "--http").ToArray());
    // Bind to loopback unless the operator says otherwise: the MCP endpoint has no authentication.
    if (builder.Configuration["urls"] is null && Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is null)
        builder.WebHost.UseUrls("http://127.0.0.1:5280");
    builder.Services.AddSeanceCore();
    builder.Services.AddMcpServer()
        .WithHttpTransport()
        .WithTools<SeanceTools>();
    var app = builder.Build();
    app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
    app.MapMcp("/mcp");
    await app.RunAsync();
}
