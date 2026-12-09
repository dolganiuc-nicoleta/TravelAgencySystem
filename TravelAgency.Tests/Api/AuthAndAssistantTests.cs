using System.Net;
using System.Net.Http.Json;

namespace TravelAgency.Tests.Api;

public class AuthAndAssistantTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    [Theory]
    [InlineData(ApiTestHost.ClientEmail, "wrong-password")]
    [InlineData("nobody@test.local", ApiTestHost.Password)]
    [InlineData(ApiTestHost.BlockedEmail, ApiTestHost.Password)]
    public async Task Token_IsRefused_ForBadCredentialsOrBlockedAccount(string email, string password)
    {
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
}
