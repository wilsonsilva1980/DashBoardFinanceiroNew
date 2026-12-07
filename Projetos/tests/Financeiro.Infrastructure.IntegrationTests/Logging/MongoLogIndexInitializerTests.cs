using System.Diagnostics;
using Financeiro.Infrastructure.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace Financeiro.Infrastructure.IntegrationTests.Logging;

public class MongoLogIndexInitializerTests
{
    // Port 1 is never a MongoDB server: every operation fails after the short server-selection timeout.
    private const string Unreachable = "mongodb://localhost:1/?serverSelectionTimeoutMS=300&connectTimeoutMS=300";

    private static MongoLoggingOptions Options() => new()
    {
        ConnectionString = Unreachable,
        ServerSelectionTimeout = TimeSpan.FromMilliseconds(300),
        ConnectTimeout = TimeSpan.FromMilliseconds(300)
    };

    [Fact]
    public async Task UnreachableServerIsReportedWithoutThrowingOrBlockingStartup()
    {
        var options = Options();
        var console = new StringWriter();
        var initializer = new MongoLogIndexInitializer(new MongoClient(MongoLoggingConfiguration.CreateClientSettings(options)), options,
            new LogDiagnostics(console));

        var watch = Stopwatch.StartNew();
        await initializer.StartAsync(CancellationToken.None);
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(200), $"StartAsync blocked for {watch.Elapsed}");

        Assert.False(await initializer.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("Could not prepare the log collection", console.ToString());
        Assert.Contains("TimeoutException", console.ToString());
        await initializer.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task EnabledDestinationStartsAndStopsWithUnreachableServer()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MongoLogging:Enabled"] = "true",
            ["MongoLogging:ServerSelectionTimeoutMs"] = "300",
            ["MongoLogging:ConnectTimeoutMs"] = "300",
            ["ConnectionStrings:MongoLogging"] = Unreachable
        }).Build();
        var services = new ServiceCollection().AddLogging().AddMongoApplicationLogging(configuration, "Production", "api", "1");
        await using var provider = services.BuildServiceProvider();

        Assert.Contains(provider.GetServices<ILoggerProvider>(), p => p is MongoLoggerProvider);
        var hosted = provider.GetServices<IHostedService>().ToList();
        Assert.Equal([typeof(MongoLogIndexInitializer), typeof(MongoLogWriter)], hosted.Select(h => h.GetType()));

        var watch = Stopwatch.StartNew();
        foreach (var service in hosted) await service.StartAsync(CancellationToken.None);
        provider.GetRequiredService<ILoggerFactory>().CreateLogger("Financeiro.Api.Sample").LogWarning("while unreachable");
        Assert.False(await provider.GetRequiredService<MongoLogIndexInitializer>().Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        foreach (var service in Enumerable.Reverse(hosted)) await service.StopAsync(CancellationToken.None);
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"start/stop took {watch.Elapsed}");
        Assert.Equal(1, provider.GetRequiredService<LogQueue>().TotalDropped);
    }
}
