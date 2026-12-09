using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;

namespace TravelAgency.Tests.Api;

public class AuthAndAssistantTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    [Theory]
    [InlineData(ApiTestHost.ClientEmail, false)]   // wrong password
    [InlineData("nobody@test.local", true)]        // unknown account
    [InlineData(ApiTestHost.BlockedEmail, true)]   // blocked account
    public async Task Token_IsRefused_ForBadCredentialsOrBlockedAccount(string email, bool useCorrectPassword)
    {
        var password = useCorrectPassword ? ApiTestHost.Password : "not-" + ApiTestHost.Password;
        using var http = host.CreateClient();
        var response = await http.PostAsJsonAsync("/api/auth/token", new { email, password });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Token_EmailIsCaseInsensitive()
    {
        var token = await host.RequestTokenAsync(ApiTestHost.ClientEmail.ToUpperInvariant());
        Assert.False(string.IsNullOrWhiteSpace(token));
    }

    [Fact]
    public async Task Assistant_RequiresSignIn()
    {
        using var http = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/assistant/status")).StatusCode);
    }

    [Fact]
    public async Task Assistant_IsForClientsAndAgents_NotAdmins()
    {
        using var admin = host.CreateClient(await host.TokenAsync(ApiTestHost.AdminEmail));
        using var client = host.CreateClient(await host.TokenAsync(ApiTestHost.ClientEmail));

        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/assistant/status")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/assistant/status")).StatusCode);
    }

    [Fact]
    public async Task Assistant_RejectsEmptyAndOversizedMessages()
    {
        using var client = host.CreateClient(await host.TokenAsync(ApiTestHost.ClientEmail));

        var empty = await client.PostAsJsonAsync("/api/assistant/chat", new { message = "   " });
        var huge = await client.PostAsJsonAsync("/api/assistant/chat", new { message = new string('a', 2001) });

        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, huge.StatusCode);
    }

    [Fact]
    public async Task Token_StopsWorking_WhenAccountIsBlockedLater()
    {
        var token = await host.TokenAsync(ApiTestHost.OtherClientEmail);
        using var http = host.CreateClient(token);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/assistant/status")).StatusCode);

        await using (var db = host.CreateDbContext())
        {
            await db.Users.Where(u => u.Email == ApiTestHost.OtherClientEmail)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsBlocked, true));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/assistant/status")).StatusCode);
    }
}
