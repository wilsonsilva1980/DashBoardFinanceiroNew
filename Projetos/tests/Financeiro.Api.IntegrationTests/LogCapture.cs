using System.Collections.Concurrent;
using Financeiro.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Financeiro.Api.IntegrationTests;

/// <summary>In-memory logger provider that stores each event as the document the MongoDB destination would write.</summary>
internal sealed class LogCapture : ILoggerProvider, ISupportExternalScope
{
    private readonly LogEntryFactory _factory = new(new MongoLoggingOptions { ConnectionString = "mongodb://unused" },
        new LogServiceInfo("Financeiro.Api", "test", "Development", "PostgreSql", "test-host"));
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private IExternalScopeProvider? _scopes;

    public IReadOnlyList<LogEntry> Entries => _entries.ToList();

    public IReadOnlyList<LogEntry> RequestCompletions(string correlationId) =>
        Entries.Where(e => e.EventId == LogEvents.RequestCompleted.Id && e.CorrelationId == correlationId).ToList();

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
    public void Dispose() { }

    private sealed class Logger(LogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes?.Push(state);
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) owner._entries.Enqueue(owner._factory.Create(category, logLevel, eventId, state, exception, formatter, owner._scopes));
        }
    }
}
