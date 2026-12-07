using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Financeiro.Infrastructure.Logging;

/// <summary>
/// <see cref="ILoggerProvider"/> of the MongoDB destination. Logging only builds a sanitized document and enqueues it; all I/O
/// happens in <see cref="MongoLogWriter"/>. It never throws to the caller.
/// </summary>
[ProviderAlias("MongoDB")]
public sealed class MongoLoggerProvider(LogEntryFactory factory, LogQueue queue, MongoLoggingOptions options, LogDiagnostics diagnostics)
    : ILoggerProvider, ISupportExternalScope
{
    private static readonly string[] ExcludedCategoryPrefixes = [typeof(MongoLoggerProvider).Namespace + ".", "MongoDB."];
    private readonly LogEntryFactory _factory = factory;
    private readonly LogQueue _queue = queue;
    private readonly MongoLoggingOptions _options = options;
    private readonly LogDiagnostics _diagnostics = diagnostics;
    private IExternalScopeProvider? _scopes;

    public static bool IsExcluded(string category) =>
        ExcludedCategoryPrefixes.Any(prefix => category.StartsWith(prefix, StringComparison.Ordinal));

    public ILogger CreateLogger(string categoryName) =>
        IsExcluded(categoryName) ? NullLogger.Instance : new MongoLogger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose() { }

    private sealed class MongoLogger(MongoLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes?.Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= owner._options.MinimumLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            try
            {
                owner._queue.TryEnqueue(owner._factory.Create(category, logLevel, eventId, state, exception, formatter, owner._scopes));
            }
            catch (Exception failure)
            {
                owner._queue.AddDropped(1);
                owner._diagnostics.Report("build", $"Could not build a log document ({failure.GetType().Name}); the event was dropped.");
            }
        }
    }
}
