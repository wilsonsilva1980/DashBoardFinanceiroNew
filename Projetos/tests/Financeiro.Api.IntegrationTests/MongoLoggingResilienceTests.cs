using System.Diagnostics;
using Financeiro.Api.Security;
using Financeiro.Infrastructure.Logging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Financeiro.Api.IntegrationTests;

/// <summary>An unreachable MongoDB log destination must not change any response.</summary>
public class MongoLoggingResilienceTests
{
    private static WebApplicationFactory<Program> Api(bool mongoEnabled) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Database:Provider", "PostgreSql")
            .UseSetting("ConnectionStrings:Financeiro", "Host=localhost;Port=1;Database=financeiro;Timeout=2");
        if (mongoEnabled)
            builder.UseSetting("MongoLogging:Enabled", "true")
                .UseSetting("MongoLogging:ServerSelectionTimeoutMs", "300")
                .UseSetting("MongoLogging:ConnectTimeoutMs", "300")
                .UseSetting("MongoLogging:FlushIntervalSeconds", "1")
                .UseSetting("ConnectionStrings:MongoLogging", "mongodb://writer:secret@localhost:1/financeiro_logs?authSource=financeiro_logs");
    });

    private static async Task<(int Status, string Body)> Send(HttpClient client, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(CorrelationMiddleware.HeaderName, "resilience-1");
        using var response = await client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ResponsesAreIdenticalWithUnreachableDestination()
    {
        string[] paths = ["/health", "/api/v1/auth/me", "/health?x=1"];
        await using var baseline = Api(mongoEnabled: false);
        await using var degraded = Api(mongoEnabled: true);
        using var baselineClient = baseline.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var degradedClient = degraded.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        var watch = Stopwatch.StartNew();
        foreach (var path in paths)
        {
            Assert.Equal(await Send(baselineClient, path), await Send(degradedClient, path));
        }
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"requests took {watch.Elapsed}");

        var queue = degraded.Services.GetRequiredService<LogQueue>();
        var deadline = Stopwatch.StartNew();
        while (queue.TotalDropped == 0 && deadline.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(100);
        Assert.True(queue.TotalDropped > 0, "events written while MongoDB is unreachable must be counted as dropped");
    }
}
