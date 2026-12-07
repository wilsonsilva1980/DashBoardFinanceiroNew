using System.Net.Http.Json;
using System.Text.Json;
using Financeiro.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Financeiro.Api.IntegrationTests;

[Trait("Category", "Database")]
public class RequestLogScopeTests
{
    private static async Task<string> GetWithCorrelation(HttpClient client, string path, string correlation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(CorrelationMiddleware.HeaderName, correlation);
        (await client.SendAsync(request)).EnsureSuccessStatusCode();
        return correlation;
    }

    [Fact]
    public async Task CompletionCarriesOnlyIdentifiersResolvedByTheServer()
    {
        await using var api = await TestApi.CreateAsync();
        using var client = api.Browser();

        var anonymous = await GetWithCorrelation(client, "/api/v1/auth/csrf", "scope-anon");
        Assert.Null(Assert.Single(api.Logs.RequestCompletions(anonymous)).Scope);

        await TestApi.RegisterAndLoginAsync(client, "scope@example.test");
        Guid userId;
        await using (var db = api.OpenMaintenance()) userId = (await db.Users.SingleAsync(x => x.Email == "scope@example.test")).Id;

        var withoutSpace = await GetWithCorrelation(client, "/api/v1/auth/me", "scope-user");
        var userScope = Assert.Single(api.Logs.RequestCompletions(withoutSpace)).Scope!;
        Assert.Equal(userId.ToString("D"), userScope.UserId);
        Assert.Null(userScope.TenantId);
        Assert.Null(userScope.SpaceId);

        var onboarding = await client.PostAsJsonAsync("/api/v1/context/onboarding", new { tenantName = "Family", spaceName = "Main", currency = "BRL", requestKey = "scope" });
        onboarding.EnsureSuccessStatusCode();
        var context = await onboarding.Content.ReadFromJsonAsync<JsonElement>();

        var withSpace = await GetWithCorrelation(client, "/api/v1/auth/me", "scope-space");
        var fullScope = Assert.Single(api.Logs.RequestCompletions(withSpace)).Scope!;
        Assert.Equal(userId.ToString("D"), fullScope.UserId);
        Assert.Equal(context.GetProperty("tenantId").GetGuid().ToString("D"), fullScope.TenantId);
        Assert.Equal(context.GetProperty("spaceId").GetGuid().ToString("D"), fullScope.SpaceId);

        // Only opaque identifiers: no e-mail or display name in any captured log document.
        Assert.DoesNotContain(api.Logs.Entries, entry => entry.ToString()!.Contains("scope@example.test")
            || (entry.Properties?.ToString() ?? string.Empty).Contains("scope@example.test") || entry.Message.Contains("scope@example.test"));
    }
}
