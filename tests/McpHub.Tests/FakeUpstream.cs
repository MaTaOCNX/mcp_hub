using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace McpHub.Tests;

/// <summary>A small MCP server over Streamable HTTP, on a free local port.</summary>
internal sealed class FakeUpstream : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string[] _tools;
    private readonly bool _useEventStream;
    private string _session = Guid.NewGuid().ToString("N");
    private int _initializeCount;

    private FakeUpstream(WebApplication app, string[] tools, bool useEventStream) =>
        (_app, _tools, _useEventStream) = (app, tools, useEventStream);

    public string Url => _app.Urls.First() + "/mcp";
    public int InitializeCount => _initializeCount;

    /// <summary>Tool names received by tools/call, as this server saw them.</summary>
    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>Authorization header of every POST ("" when there was none).</summary>
    public ConcurrentQueue<string> Authorizations { get; } = new();

    public static async Task<FakeUpstream> StartAsync(string[] tools, bool useEventStream = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var upstream = new FakeUpstream(app, tools, useEventStream);
        app.MapPost("/mcp", upstream.HandleAsync);
        app.MapDelete("/mcp", () => Results.Ok());
        await app.StartAsync();
        return upstream;
    }

    /// <summary>Forget the current session, as a restarted server would.</summary>
    public void ExpireSession() => _session = Guid.NewGuid().ToString("N");

    private async Task HandleAsync(HttpContext context)
    {
        Authorizations.Enqueue(context.Request.Headers.Authorization.ToString());
        var message = (await JsonNode.ParseAsync(context.Request.Body))!.AsObject();
        var method = (string?)message["method"];

        if (method == "initialize")
        {
            Interlocked.Increment(ref _initializeCount);
            context.Response.Headers["Mcp-Session-Id"] = _session;
        }
        else if (context.Request.Headers["Mcp-Session-Id"] != _session)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (message["id"] is not { } id)
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        var reply = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["result"] = Result(method, message["params"] as JsonObject),
        }.ToJsonString();

        if (_useEventStream)
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync($"event: message\ndata: {reply}\n\n");
        }
        else
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(reply);
        }
    }

    private JsonObject Result(string? method, JsonObject? parameters)
    {
        switch (method)
        {
            case "initialize":
                return new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1.0.0" },
                };
            case "tools/list":
                return new JsonObject
                {
                    ["tools"] = new JsonArray(_tools.Select(name => (JsonNode)new JsonObject
                    {
                        ["name"] = name,
                        ["inputSchema"] = new JsonObject { ["type"] = "object" },
                    }).ToArray()),
                };
            case "tools/call":
                var tool = (string)parameters!["name"]!;
                Calls.Enqueue(tool);
                return new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"ran {tool}" }),
                };
            default:
                return new JsonObject();
        }
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
