using Financeiro.Infrastructure.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace Financeiro.Infrastructure.IntegrationTests.Logging;

public class MongoLoggingConfigurationTests
{
    private const string Secret = "s3cr3t-Pa55";
    private const string Connection = "mongodb://writer:" + Secret + "@localhost:57017/financeiro_logs?authSource=financeiro_logs";

    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        var data = new Dictionary<string, string?>();
        foreach (var (key, value) in values) data[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    private static IServiceCollection Register(IConfiguration configuration, string environment = "Production") =>
        new ServiceCollection().AddMongoApplicationLogging(configuration, environment, "Financeiro.Api", "1.0.0");

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void DisabledDestinationRegistersNothing(string? enabled)
    {
        var services = Register(Config(("MongoLogging:Enabled", enabled), ("ConnectionStrings:MongoLogging", Connection)));
        Assert.Empty(services);
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IMongoClient) || d.ServiceType == typeof(ILoggerProvider));
    }

    [Fact]
    public void EnabledWithoutConnectionStringFailsAtStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Register(Config(("MongoLogging:Enabled", "true"))));
        Assert.Contains("ConnectionStrings:MongoLogging", error.Message);
    }

    [Fact]
    public void InvalidConnectionStringIsRejectedWithoutEchoingIt()
    {
        const string invalid = "nao-e-mongodb://" + Secret;
        var error = Assert.Throws<InvalidOperationException>(() => Register(Config(
            ("MongoLogging:Enabled", "true"), ("ConnectionStrings:MongoLogging", invalid))));
        Assert.DoesNotContain(Secret, error.Message);
        Assert.DoesNotContain(invalid, error.Message);
    }

    [Theory]
    [InlineData("QueueCapacity", "10")]
    [InlineData("BatchSize", "0")]
    [InlineData("FlushIntervalSeconds", "abc")]
    [InlineData("SocketTimeoutMs", "999999")]
    [InlineData("MaxPoolSize", "-1")]
    [InlineData("RetentionDays", "0")]
    [InlineData("MinimumLevel", "None")]
    [InlineData("DatabaseName", "logs.prod")]
    [InlineData("Enabled", "yes")]
    public void InvalidLimitsAreRejected(string key, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Register(Config(
            ("MongoLogging:Enabled", key == "Enabled" ? value : "true"), ("ConnectionStrings:MongoLogging", Connection), ($"MongoLogging:{key}", value))));
        Assert.Contains($"MongoLogging:{key}", error.Message);
        Assert.DoesNotContain(Secret, error.Message);
    }

    [Fact]
    public void BatchLargerThanQueueIsRejected()
    {
        Assert.Throws<InvalidOperationException>(() => Register(Config(("MongoLogging:Enabled", "true"), ("ConnectionStrings:MongoLogging", Connection),
            ("MongoLogging:QueueCapacity", "100"), ("MongoLogging:BatchSize", "101"))));
    }

    [Fact]
    public void EnabledDestinationRegistersValidatedOptionsWithoutConnecting()
    {
        var services = Register(Config(("MongoLogging:Enabled", "true"), ("ConnectionStrings:MongoLogging", Connection),
            ("MongoLogging:BatchSize", "50"), ("Database:Provider", "PostgreSql")));
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<MongoLoggingOptions>();
        Assert.Equal(50, options.BatchSize);
        Assert.Equal("financeiro_logs", options.DatabaseName);
        Assert.Equal(TimeSpan.FromSeconds(2), options.FlushInterval);
        Assert.Equal(new LogServiceInfo("Financeiro.Api", "1.0.0", "Production", "PostgreSql", Environment.MachineName),
            provider.GetRequiredService<LogServiceInfo>());
    }

    [Theory]
    [InlineData("Development", null, true)]
    [InlineData("Staging", null, true)]
    [InlineData("Production", null, false)]
    [InlineData("Production", "true", true)]
    [InlineData("Development", "false", false)]
    public void StackTraceDefaultsFollowEnvironmentUnlessConfigured(string environment, string? configured, bool expected)
    {
        var options = MongoLoggingConfiguration.Read(Config(("MongoLogging:Enabled", "true"), ("ConnectionStrings:MongoLogging", Connection),
            ("MongoLogging:IncludeStackTrace", configured)), environment);
        Assert.Equal(expected, options!.IncludeStackTrace);
    }

    [Fact]
    public void ClientSettingsUseShortTimeoutsAndSmallPool()
    {
        var options = MongoLoggingConfiguration.Read(Config(("MongoLogging:Enabled", "true"), ("ConnectionStrings:MongoLogging", Connection)), "Production")!;
        var settings = MongoLoggingConfiguration.CreateClientSettings(options);
        Assert.Equal(TimeSpan.FromSeconds(2), settings.ServerSelectionTimeout);
        Assert.Equal(TimeSpan.FromSeconds(3), settings.SocketTimeout);
        Assert.Equal(5, settings.MaxConnectionPoolSize);
    }
}
