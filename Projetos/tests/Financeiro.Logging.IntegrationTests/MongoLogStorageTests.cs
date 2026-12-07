using Financeiro.Infrastructure.Logging;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Financeiro.Logging.IntegrationTests;

[Trait("Category", "Database")]
public class MongoLogStorageTests
{
    private static readonly LogServiceInfo Service = new("Financeiro.Api", "1.2.3", "Development", "PostgreSql", "test-host");

    private static LogEntry RequestEntry(MongoLoggingOptions options)
    {
        var factory = new LogEntryFactory(options, Service);
        var scopes = new LoggerExternalScopeProvider();
        var context = new RequestLogContext { UserId = Guid.NewGuid(), TenantId = Guid.NewGuid(), SpaceId = Guid.NewGuid() };
        using var _ = scopes.Push(new Dictionary<string, object?> { ["CorrelationId"] = "mongo-it-1", ["TraceId"] = "mongo-it-1", ["RequestLogContext"] = context });
        var state = new Dictionary<string, object?>
        {
            ["StatusCode"] = 201,
            ["Method"] = "POST",
            ["Path"] = "/api/v1/obligations",
            ["DurationMs"] = 12.5,
            ["{OriginalFormat}"] = "Request completed with {StatusCode} {Method} {Path} in {DurationMs} ms"
        };
        return factory.Create("Financeiro.Api.Security.CorrelationMiddleware", LogLevel.Information, LogEvents.RequestCompleted, state,
            null, (s, _) => "Request completed with 201 POST /api/v1/obligations in 12.5 ms", scopes);
    }

    [Fact]
    public async Task StoredDocumentHasEveryRequiredField()
    {
        await using var mongo = new MongoTestDatabase();
        var sink = new MongoLogDocumentSink(mongo.Client, mongo.Options);

        await sink.WriteAsync([RequestEntry(mongo.Options)], CancellationToken.None);

        var stored = await mongo.Database.GetCollection<BsonDocument>(mongo.Options.CollectionName).Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
        foreach (var field in new[] { "_id", "timestampUtc", "level", "category", "messageTemplate", "message", "correlationId", "request", "scope", "service", "schemaVersion" })
            Assert.True(stored.Contains(field), $"missing {field}");
        Assert.Equal(BsonType.DateTime, stored["timestampUtc"].BsonType);
        Assert.Equal("mongo-it-1", stored["correlationId"].AsString);
        Assert.Equal(new BsonDocument { { "method", "POST" }, { "path", "/api/v1/obligations" }, { "statusCode", 201 }, { "durationMs", 12.5 } }, stored["request"]);
        Assert.Equal(3, stored["scope"].AsBsonDocument.ElementCount);
        Assert.Equal("PostgreSql", stored["service"]["provider"].AsString);
        Assert.Equal(LogEntry.CurrentSchemaVersion, stored["schemaVersion"].AsInt32);
    }

    [Fact]
    public async Task RetriedBatchDoesNotDuplicateOrFail()
    {
        await using var mongo = new MongoTestDatabase();
        var sink = new MongoLogDocumentSink(mongo.Client, mongo.Options);
        var batch = new[] { RequestEntry(mongo.Options), RequestEntry(mongo.Options) };

        await sink.WriteAsync(batch, CancellationToken.None);
        await sink.WriteAsync(batch, CancellationToken.None);

        Assert.Equal(2, await mongo.Database.GetCollection<BsonDocument>(mongo.Options.CollectionName).CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    private static async Task<List<BsonDocument>> IndexesAsync(MongoTestDatabase mongo) =>
        await (await mongo.Database.GetCollection<BsonDocument>(mongo.Options.CollectionName).Indexes.ListAsync()).ToListAsync();

    [Fact]
    public async Task RepeatedInitializationConvergesOnTheSameIndexes()
    {
        await using var mongo = new MongoTestDatabase(retentionDays: 30);
        var console = new StringWriter();
        var initializer = new MongoLogIndexInitializer(mongo.Client, mongo.Options, new LogDiagnostics(console));

        Assert.True(await initializer.EnsureAsync(CancellationToken.None), console.ToString());
        Assert.True(await initializer.EnsureAsync(CancellationToken.None), console.ToString());

        var indexes = await IndexesAsync(mongo);
        Assert.Equal(["_id_", "ix_correlationId", "ix_level_timestamp", "ix_tenant_timestamp", "ttl_timestampUtc"],
            indexes.Select(i => i["name"].AsString).Order());
        var ttl = indexes.Single(i => i["name"] == MongoLogIndexInitializer.TtlIndexName);
        Assert.Equal(30 * 86_400L, ttl["expireAfterSeconds"].ToInt64());
        Assert.Equal(new BsonDocument("timestampUtc", 1), ttl["key"]);
    }

    [Fact]
    public async Task ChangedRetentionUpdatesTheExistingTtlIndex()
    {
        await using var mongo = new MongoTestDatabase(retentionDays: 30);
        var diagnostics = new LogDiagnostics(new StringWriter());
        Assert.True(await new MongoLogIndexInitializer(mongo.Client, mongo.Options, diagnostics).EnsureAsync(CancellationToken.None));

        Assert.True(await new MongoLogIndexInitializer(mongo.Client, mongo.WithRetention(7), diagnostics).EnsureAsync(CancellationToken.None));

        var ttl = (await IndexesAsync(mongo)).Single(i => i["name"] == MongoLogIndexInitializer.TtlIndexName);
        Assert.Equal(7 * 86_400L, ttl["expireAfterSeconds"].ToInt64());
        Assert.Equal(5, (await IndexesAsync(mongo)).Count);
    }

    [Fact]
    public async Task WriterStoresQueuedEventsEndToEnd()
    {
        await using var mongo = new MongoTestDatabase();
        var options = mongo.Options;
        var queue = new LogQueue(options);
        var diagnostics = new LogDiagnostics(new StringWriter());
        var provider = new MongoLoggerProvider(new LogEntryFactory(options, Service), queue, options, diagnostics);
        using var writer = new MongoLogWriter(queue, new MongoLogDocumentSink(mongo.Client, options), options, diagnostics);
        await writer.StartAsync(CancellationToken.None);

        var logger = provider.CreateLogger("Financeiro.Api.Sample");
        for (var i = 0; i < 5; i++) logger.LogWarning("Event {Index} {Password}", i, "not-stored");
        await writer.StopAsync(CancellationToken.None);

        var stored = await mongo.Database.GetCollection<BsonDocument>(options.CollectionName).Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        Assert.Equal(5, stored.Count);
        Assert.All(stored, document => Assert.DoesNotContain("not-stored", document.ToJson()));
    }
}
