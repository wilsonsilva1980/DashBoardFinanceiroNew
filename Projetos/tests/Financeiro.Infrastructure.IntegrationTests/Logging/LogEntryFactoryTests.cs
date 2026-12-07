using Financeiro.Infrastructure.Logging;
using Financeiro.Infrastructure.Privacy;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace Financeiro.Infrastructure.IntegrationTests.Logging;

public class LogEntryFactoryTests
{
    private static readonly LogServiceInfo Service = new("Financeiro.Api", "1.0.0", "Production", "PostgreSql", "host-1");

    internal static LogEntryFactory Factory(bool includeStackTrace = false) =>
        new(new MongoLoggingOptions { ConnectionString = "mongodb://localhost", IncludeStackTrace = includeStackTrace }, Service);

    /// <summary>Logs through a real <see cref="ILogger"/> pipeline so state, template and formatter are the framework's own.</summary>
    internal static LogEntry Capture(Action<ILogger> log, LogEntryFactory? factory = null, Action<ILogger>? withScope = null)
    {
        var capture = new CapturingProvider(factory ?? Factory());
        using (var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(capture)))
        {
            var logger = loggerFactory.CreateLogger("Financeiro.Tests");
            log(logger);
        }
        return Assert.Single(capture.Entries);
    }

    [Fact]
    public void StoresRequiredFieldsAndServiceIdentity()
    {
        var entry = Capture(logger => logger.LogInformation(new EventId(7, "Sample"), "Processed {Count} rows", 3));
        Assert.Equal("Information", entry.Level);
        Assert.Equal("Financeiro.Tests", entry.Category);
        Assert.Equal(7, entry.EventId);
        Assert.Equal("Sample", entry.EventName);
        Assert.Equal("Processed {Count} rows", entry.MessageTemplate);
        Assert.Equal("Processed 3 rows", entry.Message);
        Assert.Equal(3, entry.Properties!["Count"].AsInt32);
        Assert.Equal("PostgreSql", entry.Service.Provider);
        Assert.Equal(LogEntry.CurrentSchemaVersion, entry.SchemaVersion);
        Assert.True((DateTime.UtcNow - entry.TimestampUtc).Duration() < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void RedactsSensitivePropertyAtAnyDepthAndInRenderedMessage()
    {
        var payload = new Dictionary<string, object?>
        {
            ["safe"] = "ok",
            ["nested"] = new Dictionary<string, object?> { ["password"] = "hunter2", ["inner"] = new Dictionary<string, object?> { ["accountNumber"] = "123-4" } }
        };
        var entry = Capture(logger => logger.LogInformation("Login {UserName} {Password} {Payload}", "ana", "hunter2", payload));

        Assert.Equal(SensitiveDataRedactor.Redacted, entry.Properties!["Password"].AsString);
        var nested = entry.Properties["Payload"]["nested"].AsBsonDocument;
        Assert.Equal(SensitiveDataRedactor.Redacted, nested["password"].AsString);
        Assert.Equal(SensitiveDataRedactor.Redacted, nested["inner"]["accountNumber"].AsString);
        Assert.Equal("ok", entry.Properties["Payload"]["safe"].AsString);
        Assert.DoesNotContain("hunter2", entry.Message);
        Assert.DoesNotContain("hunter2", entry.ToBsonDocument().ToJson());
        Assert.DoesNotContain("123-4", entry.ToBsonDocument().ToJson());
    }

    [Fact]
    public void EveryAuditSensitiveNameIsAlsoSensitiveInLogs()
    {
        foreach (var name in SensitiveDataRedactor.Audit.Names)
            Assert.True(SensitiveDataRedactor.Logs.IsSensitive(name), name);
        foreach (var name in new[] { "Authorization", "X-CSRF-TOKEN", "ConnectionString", "cpf", "CNPJ" })
            Assert.True(SensitiveDataRedactor.Logs.IsSensitive(name), name);
        Assert.False(SensitiveDataRedactor.Audit.IsSensitive("authorization"));
    }

    [Fact]
    public void LongMessageIsTruncatedWithMarker()
    {
        var entry = Capture(logger => logger.LogInformation("Value {Text}", new string('x', 5000)));
        Assert.Equal(LogEntryFactory.MaxMessageLength, entry.Message.Length);
        Assert.EndsWith(LogEntryFactory.TruncatedMarker, entry.Message);
        var stored = entry.Properties!["Text"].AsString;
        Assert.Equal(LogEntryFactory.MaxStringValueLength, stored.Length);
        Assert.EndsWith(LogEntryFactory.TruncatedMarker, stored);
    }

    [Fact]
    public void PropertyCountAndDepthAreBounded()
    {
        var wide = Enumerable.Range(0, 100).ToDictionary(i => $"k{i}", i => (object?)i);
        object deep = "leaf";
        for (var i = 0; i < 10; i++) deep = new Dictionary<string, object?> { ["d"] = deep };
        var entry = Capture(logger => logger.LogInformation("{Wide} {Deep}", wide, deep));

        var storedWide = entry.Properties!["Wide"].AsBsonDocument;
        Assert.True(storedWide["_truncatedProperties"].AsBoolean);
        Assert.Equal(LogEntryFactory.MaxProperties + 1, storedWide.ElementCount);
        Assert.Contains("[depth-limit]", entry.Properties["Deep"].ToJson());
        Assert.DoesNotContain("leaf", entry.Properties["Deep"].ToJson());
    }

    [Fact]
    public void ArbitraryObjectsAreStoredAsBoundedTextNotSerializedGraphs()
    {
        var entry = Capture(logger => logger.LogInformation("{Value}", new Opaque()));
        Assert.Equal("opaque", entry.Properties!["Value"].AsString);
    }

    [Fact]
    public void RequestCompletionMapsRequestFieldsWithoutQueryString()
    {
        var entry = Capture(logger => logger.Log(LogLevel.Information, LogEvents.RequestCompleted,
            "Request completed with {StatusCode} {Method} {Path} in {DurationMs} ms", 404, "GET", "/api/v1/x?token=abc", 12.34567));
        Assert.NotNull(entry.Request);
        Assert.Equal("GET", entry.Request!.Method);
        Assert.Equal("/api/v1/x", entry.Request.Path);
        Assert.Equal(404, entry.Request.StatusCode);
        Assert.Equal(12.346, entry.Request.DurationMs);
        Assert.Null(entry.Properties);
    }

    [Fact]
    public void ScopeProvidesCorrelationAndAuthenticatedContext()
    {
        var context = new RequestLogContext();
        var capture = new CapturingProvider(Factory());
        using (var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(capture)))
        {
            var logger = loggerFactory.CreateLogger("Financeiro.Tests");
            using (logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = "abc-1", ["TraceId"] = "abc-1", ["RequestLogContext"] = context }))
            {
                logger.LogInformation("anonymous");
                context.UserId = Guid.Parse("11111111-1111-1111-1111-111111111111");
                context.TenantId = Guid.Parse("22222222-2222-2222-2222-222222222222");
                context.SpaceId = Guid.Parse("33333333-3333-3333-3333-333333333333");
                logger.LogInformation("authenticated");
            }
        }

        Assert.Equal("abc-1", capture.Entries[0].CorrelationId);
        Assert.Null(capture.Entries[0].Scope);
        var scope = capture.Entries[1].Scope!;
        Assert.Equal("11111111-1111-1111-1111-111111111111", scope.UserId);
        Assert.Equal("22222222-2222-2222-2222-222222222222", scope.TenantId);
        Assert.Equal("33333333-3333-3333-3333-333333333333", scope.SpaceId);
    }

    [Fact]
    public void DocumentRoundTripsThroughBson()
    {
        var entry = Capture(logger => logger.LogWarning("Value {Amount}", 10.5m));
        var restored = BsonSerializer.Deserialize<LogEntry>(entry.ToBsonDocument());
        Assert.Equal(entry.Message, restored.Message);
        Assert.Equal(new BsonDecimal128(10.5m), restored.Properties!["Amount"]);
        Assert.Equal("timestampUtc", entry.ToBsonDocument().Names.ElementAt(1));
    }

    private sealed class Opaque
    {
        public string Secret => "should-not-be-serialized";
        public override string ToString() => "opaque";
    }
}

public class LogExceptionPolicyTests
{
    private const string SensitiveMessage = "SELECT * FROM users WHERE password = 'hunter2'";

    private static Exception Thrown()
    {
        try { throw new InvalidOperationException(SensitiveMessage); }
        catch (InvalidOperationException exception) { return exception; }
    }

    [Theory]
    [InlineData("Production", null, false)]
    [InlineData("Development", null, true)]
    [InlineData("Staging", null, true)]
    [InlineData("Production", "true", true)]
    [InlineData("Development", "false", false)]
    public void TypeAlwaysStackTraceByPolicyMessageNever(string environment, string? configured, bool expectStack)
    {
        var include = configured is null ? MongoLoggingConfiguration.DefaultIncludeStackTrace(environment) : bool.Parse(configured);
        var entry = LogEntryFactoryTests.Capture(logger => logger.LogError(Thrown(), "Request failed"), LogEntryFactoryTests.Factory(include));

        Assert.Equal(typeof(InvalidOperationException).FullName, entry.Exception!.Type);
        Assert.Equal(expectStack, entry.Exception.StackTrace is not null);
        if (expectStack) Assert.Contains(nameof(Thrown), entry.Exception.StackTrace);
        var json = entry.ToBsonDocument().ToJson();
        Assert.DoesNotContain("hunter2", json);
        Assert.DoesNotContain(SensitiveMessage, json);
    }
}

/// <summary>Test provider that turns every event into a <see cref="LogEntry"/> using the production factory.</summary>
internal sealed class CapturingProvider(LogEntryFactory factory) : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider? _scopes;
    private readonly LogEntryFactory _factory = factory;
    public List<LogEntry> Entries { get; } = [];
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
    public void Dispose() { }

    private sealed class Logger(CapturingProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes?.Push(state);
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Entries.Add(owner._factory.Create(category, logLevel, eventId, state, exception, formatter, owner._scopes));
    }
}
