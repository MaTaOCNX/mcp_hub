using Xunit;

namespace McpHub.Tests;

public class HubTests
{
    // Port 9 (discard) on this machine: nothing listens there, so connecting fails at once.
    private const string DownUrl = "http://127.0.0.1:9/mcp";

    [Fact]
    public async Task Tools_from_all_upstreams_are_listed_with_their_prefix()
    {
        await using var alpha = await FakeUpstream.StartAsync(["ping", "status"]);
        await using var beta = await FakeUpstream.StartAsync(["ping"]);
        await using var hub = HubProcess.Start([$"a={alpha.Url}", $"b={beta.Url}"]);

        Assert.Equal(["a_ping", "a_status", "b_ping"], await hub.ListToolNamesAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_call_goes_only_to_the_matching_upstream_without_the_prefix(bool useEventStream)
    {
        await using var alpha = await FakeUpstream.StartAsync(["get_status"], useEventStream);
        await using var beta = await FakeUpstream.StartAsync(["get_status"], useEventStream);
        await using var hub = HubProcess.Start([$"a={alpha.Url}", $"b={beta.Url}"]);

        var reply = await hub.CallToolAsync("b_get_status");

        Assert.Equal("ran get_status", (string?)reply["result"]!["content"]![0]!["text"]);
        Assert.Equal(["get_status"], beta.Calls);
        Assert.Empty(alpha.Calls);
    }

    [Fact]
    public async Task An_unavailable_upstream_does_not_hide_the_others()
    {
        await using var alpha = await FakeUpstream.StartAsync(["ping"]);
        await using var hub = HubProcess.Start([$"a={alpha.Url}", $"down={DownUrl}"]);

        Assert.Equal(["a_ping"], await hub.ListToolNamesAsync());
    }

    [Fact]
    public async Task Calling_an_unavailable_upstream_returns_a_tool_error()
    {
        await using var hub = HubProcess.Start([$"down={DownUrl}"]);

        var reply = await hub.CallToolAsync("down_ping");

        Assert.True((bool)reply["result"]!["isError"]!);
        Assert.Contains("unreachable", (string?)reply["result"]!["content"]![0]!["text"]);
    }

    [Fact]
    public async Task An_expired_session_is_renewed_and_the_call_succeeds_once()
    {
        await using var alpha = await FakeUpstream.StartAsync(["ping"]);
        await using var hub = HubProcess.Start([$"a={alpha.Url}"]);
        await hub.CallToolAsync("a_ping");

        alpha.ExpireSession();
        var reply = await hub.CallToolAsync("a_ping");

        Assert.Equal("ran ping", (string?)reply["result"]!["content"]![0]!["text"]);
        Assert.Equal(2, alpha.InitializeCount);
        Assert.Equal(2, alpha.Calls.Count);
    }

    [Fact]
    public async Task An_unknown_prefix_is_rejected()
    {
        await using var alpha = await FakeUpstream.StartAsync(["ping"]);
        await using var hub = HubProcess.Start([$"a={alpha.Url}"]);

        var reply = await hub.CallToolAsync("nope_ping");

        Assert.Equal(-32602, (int)reply["error"]!["code"]!);
    }

    [Fact]
    public async Task A_token_is_sent_only_to_its_own_upstream()
    {
        await using var alpha = await FakeUpstream.StartAsync(["ping"]);
        await using var beta = await FakeUpstream.StartAsync(["ping"]);
        await using var hub = HubProcess.Start(
            [$"a={alpha.Url}", $"b={beta.Url}"],
            new() { ["MCPHUB_TOKEN_A"] = "test-token" });

        await hub.ListToolNamesAsync();

        Assert.NotEmpty(alpha.Authorizations);
        Assert.All(alpha.Authorizations, value => Assert.Equal("Bearer test-token", value));
        Assert.NotEmpty(beta.Authorizations);
        Assert.All(beta.Authorizations, value => Assert.Equal("", value));
    }

    [Fact]
    public async Task The_hub_refuses_to_send_a_token_over_plain_http_to_another_machine()
    {
        await using var hub = HubProcess.Start(
            ["a=http://192.0.2.1:3001/mcp"], // TEST-NET address, never a real host
            new() { ["MCPHUB_TOKEN_A"] = "test-token" });

        Assert.Equal(2, await hub.WaitForExitAsync());
        Assert.Contains("not HTTPS", hub.Errors);
        Assert.DoesNotContain("test-token", hub.Errors);
    }

    [Theory]
    [InlineData]
    [InlineData("no-url")]
    [InlineData("bad_prefix=http://127.0.0.1:9/mcp")]
    [InlineData("a=http://127.0.0.1:9/mcp", "a=http://127.0.0.1:9/other")]
    public async Task Invalid_arguments_stop_the_hub(params string[] args)
    {
        await using var hub = HubProcess.Start(args);

        Assert.Equal(2, await hub.WaitForExitAsync());
    }
}
