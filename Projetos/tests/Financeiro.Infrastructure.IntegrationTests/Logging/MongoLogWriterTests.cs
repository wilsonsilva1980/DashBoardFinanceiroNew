using System.Collections.Concurrent;
using System.Diagnostics;
using Financeiro.Infrastructure.Logging;

namespace Financeiro.Infrastructure.IntegrationTests.Logging;

public class MongoLogWriterTests
{
    private static readonly LogServiceDocument Service = new() { Name = "api", Version = "1", Environment = "Test", Provider = "PostgreSql", Instance = "host" };

    private static MongoLoggingOptions Options(int batchSize = 10, double flushSeconds = 30, int attempts = 3, double pauseSeconds = 0.2) => new()
    {
        ConnectionString = "mongodb://localhost",
        QueueCapacity = 1_000,
        BatchSize = batchSize,
        FlushInterval = TimeSpan.FromSeconds(flushSeconds),
        MaxBatchAttempts = attempts,
        RetryBaseDelay = TimeSpan.FromMilliseconds(10),
        PauseBase = TimeSpan.FromSeconds(pauseSeconds),
        PauseMax = TimeSpan.FromSeconds(pauseSeconds * 4),
        ShutdownTimeout = TimeSpan.FromMilliseconds(500),
        DroppedReportInterval = TimeSpan.Zero
    };

    private static LogEntry Entry(int i) => new()
    {
        Level = "Information",
        Category = "test",
        MessageTemplate = "e",
        Message = $"e{i}",
        Service = Service,
        TimestampUtc = DateTime.UtcNow
    };

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5_000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Condition not reached.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task WritesFullBatchWhenBatchSizeIsReached()
    {
        var options = Options(batchSize: 10, flushSeconds: 30);
        var queue = new LogQueue(options);
        var sink = new FakeSink();
        using var writer = new MongoLogWriter(queue, sink, options, new LogDiagnostics(new StringWriter()));
        await writer.StartAsync(CancellationToken.None);

        for (var i = 0; i < 25; i++) queue.TryEnqueue(Entry(i));
        await WaitUntil(() => sink.Batches.Count >= 2);

        Assert.All(sink.Batches.Take(2), batch => Assert.Equal(10, batch.Count));
        await writer.StopAsync(CancellationToken.None);
        Assert.Equal(25, sink.Batches.Sum(b => b.Count));
    }

    [Fact]
    public async Task WritesPartialBatchAfterFlushInterval()
    {
        var options = Options(batchSize: 100, flushSeconds: 0.3);
        var queue = new LogQueue(options);
        var sink = new FakeSink();
        using var writer = new MongoLogWriter(queue, sink, options, new LogDiagnostics(new StringWriter()));
        await writer.StartAsync(CancellationToken.None);

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 3; i++) queue.TryEnqueue(Entry(i));
        await WaitUntil(() => sink.Batches.Count == 1);
        watch.Stop();

        Assert.Equal(3, Assert.Single(sink.Batches).Count);
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(3));
        await writer.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ShutdownFlushesPendingEventsWithinTimeout()
    {
        var options = Options(batchSize: 100, flushSeconds: 30);
        var queue = new LogQueue(options);
        var sink = new FakeSink();
        using var writer = new MongoLogWriter(queue, sink, options, new LogDiagnostics(new StringWriter()));
        await writer.StartAsync(CancellationToken.None);
        for (var i = 0; i < 5; i++) queue.TryEnqueue(Entry(i));
        await Task.Delay(50);

        await writer.StopAsync(CancellationToken.None);
        Assert.Equal(5, sink.Batches.Sum(b => b.Count));
    }

    [Fact]
    public async Task ShutdownCompletesWithinTimeoutWhenSinkHangs()
    {
        var options = Options(batchSize: 100, flushSeconds: 30);
        var queue = new LogQueue(options);
        var console = new StringWriter();
        var sink = new FakeSink { Hang = true };
        using var writer = new MongoLogWriter(queue, sink, options, new LogDiagnostics(console));
        await writer.StartAsync(CancellationToken.None);
        for (var i = 0; i < 5; i++) queue.TryEnqueue(Entry(i));
        await Task.Delay(50);

        var watch = Stopwatch.StartNew();
        await writer.StopAsync(CancellationToken.None);
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"shutdown took {watch.Elapsed}");
        Assert.Equal(5, queue.TotalDropped);
        Assert.Contains("were not stored", console.ToString());
    }

    [Fact]
    public async Task DropsBatchAfterRetriesPausesAndResumesWhenSinkRecovers()
    {
        var options = Options(batchSize: 2, flushSeconds: 0.05, attempts: 3, pauseSeconds: 0.3);
        var queue = new LogQueue(options);
        var console = new StringWriter();
        var sink = new FakeSink { Failing = true };
        using var writer = new MongoLogWriter(queue, sink, options, new LogDiagnostics(console, interval: TimeSpan.FromHours(1)));
        await writer.StartAsync(CancellationToken.None);

        queue.TryEnqueue(Entry(1));
        queue.TryEnqueue(Entry(2));
        await WaitUntil(() => writer.PauseLevel == 1);
        Assert.Equal(3, sink.Attempts);
        Assert.Equal(2, queue.TotalDropped);

        sink.Failing = false;
        queue.TryEnqueue(Entry(3));
        queue.TryEnqueue(Entry(4));
        await WaitUntil(() => sink.Batches.Count == 1);
        Assert.Equal(0, writer.PauseLevel);
        Assert.Equal(["e3", "e4"], sink.Batches.Single().Select(e => e.Message));

        await writer.StopAsync(CancellationToken.None);
        var lines = console.ToString();
        Assert.Single(lines.Split(Environment.NewLine), line => line.Contains("attempt"));
        Assert.Contains("writing paused", lines);
        Assert.Contains("2 log events were dropped", lines);
        Assert.Contains("recovered", lines);
        Assert.DoesNotContain("boom-secret", lines);
    }

    private sealed class FakeSink : ILogDocumentSink
    {
        private int _attempts;
        public ConcurrentQueue<IReadOnlyList<LogEntry>> BatchesQueue { get; } = new();
        public IReadOnlyList<IReadOnlyList<LogEntry>> Batches => BatchesQueue.ToList();
        public int Attempts => Volatile.Read(ref _attempts);
        public volatile bool Failing;
        public bool Hang { get; init; }

        public async Task WriteAsync(IReadOnlyList<LogEntry> batch, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            if (Hang) await Task.Delay(Timeout.Infinite, CancellationToken.None);
            if (Failing) throw new TimeoutException("boom-secret");
            BatchesQueue.Enqueue(batch.ToList());
        }
    }
}
