using Microsoft.Extensions.Logging;

namespace Financeiro.Infrastructure.Logging;

/// <summary>Validated settings of the optional MongoDB log destination (section <c>MongoLogging</c>).</summary>
public sealed class MongoLoggingOptions
{
    public required string ConnectionString { get; init; }
    public string DatabaseName { get; init; } = "financeiro_logs";
    public string CollectionName { get; init; } = "application_logs";
    public LogLevel MinimumLevel { get; init; } = LogLevel.Information;
    public int QueueCapacity { get; init; } = 10_000;
    public int BatchSize { get; init; } = 100;
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan ServerSelectionTimeout { get; init; } = TimeSpan.FromMilliseconds(2000);
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromMilliseconds(2000);
    public TimeSpan SocketTimeout { get; init; } = TimeSpan.FromMilliseconds(3000);
    public TimeSpan WaitQueueTimeout { get; init; } = TimeSpan.FromMilliseconds(2000);
    public int MaxPoolSize { get; init; } = 5;
    public int RetentionDays { get; init; } = 30;
    public bool IncludeStackTrace { get; init; }
    public int MaxBatchAttempts { get; init; } = 3;
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMilliseconds(200);
    public TimeSpan PauseBase { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan PauseMax { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan DroppedReportInterval { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>Identifies the process that produced a log document.</summary>
public sealed record LogServiceInfo(string Name, string Version, string Environment, string Provider, string Instance);
