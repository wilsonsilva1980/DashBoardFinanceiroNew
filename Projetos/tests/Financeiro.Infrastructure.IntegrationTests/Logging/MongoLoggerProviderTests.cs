using System.Diagnostics;
using Financeiro.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Financeiro.Infrastructure.IntegrationTests.Logging;

public class MongoLoggerProviderTests
{
    private static (MongoLoggerProvider Provider, LogQueue Queue, StringWriter Console) Create(int capacity = 100, LogLevel minimum = LogLevel.Information)
    {
        var options = new MongoLoggingOptions { ConnectionString = "mongodb://localhost", QueueCapacity = capacity, MinimumLevel = minimum };
        var queue = new LogQueue(options);
        var console = new StringWriter();
        var factory = new LogEntryFactory(options, new LogServiceInfo("api", "1", "Test", "PostgreSql", "host"));
        return (new MongoLoggerProvider(factory, queue, options, new LogDiagnostics(console)), queue, console);
    }

    [Fact]
    public void EnqueuesSanitizedEntriesAtOrAboveMinimumLevel()
    {
        var (provider, queue, _) = Create(minimum: LogLevel.Warning);
        var logger = provider.CreateLogger("Financeiro.Api.Sample");
        logger.LogInformation("ignored");
        logger.LogWarning("kept {Token}", "abc");
        Assert.True(queue.Reader.TryRead(out var entry));
        Assert.Equal("Warning", entry!.Level);
        Assert.Equal("[REDACTED]", entry.Properties!["Token"].AsString);
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public void FullQueueNeverBlocksAndCountsDiscards()
    {
        var (provider, queue, _) = Create(capacity: 100);
        var logger = provider.CreateLogger("Financeiro.Api.Sample");
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 1_000; i++) logger.LogInformation("event {Index}", i);
        watch.Stop();

        Assert.Equal(900, queue.TotalDropped);
        Assert.Equal(900, queue.TakeDropped());
        Assert.Equal(0, queue.PendingDropped);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"logging took {watch.Elapsed}");
    }

    [Theory]
    [InlineData("Financeiro.Infrastructure.Logging.MongoLogWriter")]
    [InlineData("Financeiro.Infrastructure.Logging.MongoLogIndexInitializer")]
    [InlineData("MongoDB.Driver.Core.Connection")]
    public void OwnAndDriverCategoriesProduceNoEvents(string category)
    {
        var (provider, queue, _) = Create();
        var logger = provider.CreateLogger(category);
        logger.LogError("failure");
        Assert.False(logger.IsEnabled(LogLevel.Critical));
        Assert.False(queue.Reader.TryRead(out _));
        Assert.Equal(0, queue.TotalDropped);
    }

    [Fact]
    public void FailureToBuildDocumentIsSwallowedAndCounted()
    {
        var (provider, queue, console) = Create();
        var logger = provider.CreateLogger("Financeiro.Api.Sample");
        logger.Log<object>(LogLevel.Error, default, new ThrowingState(), null, (_, _) => "x");
        Assert.Equal(1, queue.TotalDropped);
        Assert.Contains("NotSupportedException", console.ToString());
    }

    [Fact]
    public void ParticipatesInFrameworkScopes()
    {
        var (provider, queue, _) = Create();
        using (var factory = LoggerFactory.Create(builder => builder.AddProvider(provider)))
        {
            var logger = factory.CreateLogger("Financeiro.Api.Sample");
            using (logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = "c-1" }))
                logger.LogInformation("inside");
        }
        Assert.True(queue.Reader.TryRead(out var entry));
        Assert.Equal("c-1", entry!.CorrelationId);
    }

    private sealed class ThrowingState : IEnumerable<KeyValuePair<string, object?>>
    {
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => throw new NotSupportedException("secret detail");
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

public class LogDiagnosticsTests
{
    [Fact]
    public void ReportsAtMostOncePerIntervalPerKey()
    {
        var clock = new ManualClock();
        var output = new StringWriter();
        var diagnostics = new LogDiagnostics(output, clock, TimeSpan.FromMinutes(1));
        Assert.True(diagnostics.Report("write", "first"));
        Assert.False(diagnostics.Report("write", "second"));
        Assert.True(diagnostics.Report("other", "independent"));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(diagnostics.Report("write", "third"));
        Assert.Equal(["[MongoLogging] first", "[MongoLogging] independent", "[MongoLogging] third"],
            output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }
}

internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}
