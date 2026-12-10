using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace TravelAgency.Tests.Api;

/// <summary>The MCP server must expose only what the signed-in role may see, whoever the MCP client is.</summary>
public class McpServerTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    [Fact]
    public async Task WithoutToken_McpIsRejected()
    {
        using var http = host.CreateClient();
        var response = await http.PostAsync("/mcp", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Client_SeesClientToolsOnly()
    {
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.ClientEmail));
        var names = (await mcp.ListToolsAsync()).Select(t => t.Name).ToHashSet();

        Assert.Equal(new HashSet<string> { "search_packages", "get_package_details", "get_my_bookings", "propose_booking", "propose_cancel_booking", "propose_payment" }, names);
    }

    [Fact]
    public async Task Agent_SeesBackOfficeTools_ButNotClientOnes()
    {
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.AgentEmail));
        var names = (await mcp.ListToolsAsync()).Select(t => t.Name).ToHashSet();

        Assert.Equal(new HashSet<string> { "search_packages", "get_package_details", "list_bookings", "get_agency_overview", "propose_approve_booking", "propose_reject_booking", "propose_refund_booking" }, names);
    }

    [Fact]
    public async Task Admin_GetsNoAssistantTools()
    {
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.AdminEmail));
        Assert.Empty(await mcp.ListToolsAsync());
    }

    [Fact]
    public async Task Client_CannotCallAgentTool()
    {
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.ClientEmail));

        var denied = await CallOrErrorAsync(mcp, "list_bookings");
        Assert.True(denied.IsError, "A client must not be able to run an agent-only tool.");
        Assert.DoesNotContain("other", denied.Text); // no other client's data leaks into the error
    }

    [Fact]
    public async Task Client_SearchHidesDrafts_AgentSeesThem()
    {
        await using var client = await host.McpAsync(await host.TokenAsync(ApiTestHost.ClientEmail));
        await using var agent = await host.McpAsync(await host.TokenAsync(ApiTestHost.AgentEmail));

        var clientIds = PackageIds(await CallAsync(client, "search_packages"));
        var agentIds = PackageIds(await CallAsync(agent, "search_packages"));

        Assert.Equal([1], clientIds);
        Assert.Equal([1, 2], agentIds.Order());
    }

    [Fact]
    public async Task Client_CannotOpenDraftById()
    {
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.ClientEmail));
        using var doc = JsonDocument.Parse(await CallAsync(mcp, "get_package_details", new() { ["packageId"] = 2 }));
        Assert.True(doc.RootElement.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task SearchFilters_AndSeatsLeftCountPendingRequests()
    {
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.ClientEmail));

        Assert.Empty(PackageIds(await CallAsync(mcp, "search_packages", new() { ["maxPrice"] = 500 })));
        Assert.Empty(PackageIds(await CallAsync(mcp, "search_packages", new() { ["month"] = 1 })));

        using var doc = JsonDocument.Parse(await CallAsync(mcp, "search_packages", new() { ["country"] = "greece", ["month"] = 7 }));
        var package = doc.RootElement.GetProperty("packages")[0];
        Assert.Equal(1, package.GetProperty("id").GetInt32());
        Assert.Equal(3, package.GetProperty("seatsLeft").GetInt32()); // 5 seats minus 2 pending requests
    }

    [Fact]
    public async Task Client_SeesOnlyOwnBookings()
    {
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.ClientEmail));
        using var doc = JsonDocument.Parse(await CallAsync(mcp, "get_my_bookings"));

        Assert.Equal(2, doc.RootElement.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Agent_ListsAllBookings_FilteredByStatus()
    {
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.AgentEmail));
        using var doc = JsonDocument.Parse(await CallAsync(mcp, "list_bookings", new() { ["status"] = "pending" }));

        var clients = doc.RootElement.GetProperty("bookings").EnumerateArray()
            .Select(b => b.GetProperty("client").GetString()).Order().ToList();
        Assert.Equal(["client", "other"], clients);
    }

    [Fact]
    public async Task Agent_Overview_GroupsAndCountsLowSeatPackages()
    {
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.AgentEmail));
        using var doc = JsonDocument.Parse(await CallAsync(mcp, "get_agency_overview"));
        var root = doc.RootElement;

        var low = root.GetProperty("almostSoldOut");
        Assert.Equal(1, low.GetProperty("count").GetInt32());
        var group = low.GetProperty("bySeatsLeft")[0];
        Assert.Equal(3, group.GetProperty("seatsLeft").GetInt32()); // package 1: 5 seats, 2 pending
        Assert.Equal(1, group.GetProperty("count").GetInt32());

        Assert.Equal(1, root.GetProperty("drafts").GetProperty("count").GetInt32());
    }

    private static async Task<string> CallAsync(McpClient mcp, string tool, Dictionary<string, object?>? args = null)
    {
        var result = await mcp.CallToolAsync(tool, args ?? new());
        Assert.NotEqual(true, result.IsError);
        return string.Join("", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
    }

    // Depending on where authorization stops the call, the SDK reports it as an error result or throws.
    private static async Task<(bool IsError, string Text)> CallOrErrorAsync(McpClient mcp, string tool)
    {
        try
        {
            var result = await mcp.CallToolAsync(tool, new Dictionary<string, object?>());
            return (result.IsError == true, string.Join("", result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        }
        catch (McpException ex)
        {
            return (true, ex.Message);
        }
    }

    private static List<int> PackageIds(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("packages").EnumerateArray().Select(p => p.GetProperty("id").GetInt32()).ToList();
    }
}
