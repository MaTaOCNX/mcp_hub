using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace McpHub.Tests;

/// <summary>Runs the real McpHub program and talks to it over stdio, as an MCP client does.</summary>
internal sealed class HubProcess : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly Process _process;
    private readonly ConcurrentQueue<string> _errors = new();
    private int _nextId;

    private HubProcess(Process process) => _process = process;

    /// <summary>Everything the hub wrote to stderr. Complete once the process has exited.</summary>
    public string Errors => string.Join('\n', _errors);

    public static HubProcess Start(string[] args, Dictionary<string, string>? environment = null)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "McpHub.dll"));
        foreach (var arg in args) info.ArgumentList.Add(arg);
        foreach (var (name, value) in environment ?? []) info.Environment[name] = value;

        var hub = new HubProcess(new Process { StartInfo = info });
        hub._process.ErrorDataReceived += (_, e) => { if (e.Data is not null) hub._errors.Enqueue(e.Data); };
        hub._process.Start();
        hub._process.BeginErrorReadLine();
        return hub;
    }

    /// <summary>Sends a request and returns the whole reply (with "result" or "error").</summary>
    public async Task<JsonObject> RequestAsync(string method, JsonObject? parameters = null)
    {
        var id = ++_nextId;
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null) request["params"] = parameters;
        await _process.StandardInput.WriteLineAsync(request.ToJsonString());
        await _process.StandardInput.FlushAsync();

        using var cts = new CancellationTokenSource(Timeout);
        while (await _process.StandardOutput.ReadLineAsync(cts.Token) is { } line)
        {
            var message = JsonNode.Parse(line)!.AsObject(); // stdout must carry JSON-RPC only
            if (message["id"] is { } got && (int)got == id) return message;
        }
        throw new InvalidOperationException($"The hub exited without answering {method}. stderr:\n{Errors}");
    }

    public Task<JsonObject> CallToolAsync(string name) =>
        RequestAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = new JsonObject() });

    public async Task<string[]> ListToolNamesAsync()
    {
        var reply = await RequestAsync("tools/list");
        return reply["result"]!["tools"]!.AsArray().Select(t => (string)t!["name"]!).ToArray();
    }

    public async Task<int> WaitForExitAsync()
    {
        using var cts = new CancellationTokenSource(Timeout);
        await _process.WaitForExitAsync(cts.Token);
        return _process.ExitCode;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.StandardInput.Close(); // the hub ends when its client goes away
            try
            {
                await WaitForExitAsync();
            }
            catch (OperationCanceledException)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        _process.Dispose();
    }
}
