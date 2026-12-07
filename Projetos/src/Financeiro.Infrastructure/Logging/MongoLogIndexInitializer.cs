using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Financeiro.Infrastructure.Logging;

/// <summary>
/// Ensures, idempotently and in the background, the log collection with its TTL and query indexes. Any failure is reported on
/// the console and never prevents the API from starting or serving requests.
/// </summary>
public sealed class MongoLogIndexInitializer(IMongoClient client, MongoLoggingOptions options, LogDiagnostics diagnostics) : IHostedService
{
    public const string TtlIndexName = "ttl_timestampUtc";
    private const int NamespaceExists = 48;
    private const int Unauthorized = 13;
    // Not disposed on purpose: hosts may call StopAsync after the container disposed its singletons, and a
    // CancellationTokenSource without timers holds no unmanaged resources.
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>Background preparation started by <see cref="StartAsync"/>; true when every step succeeded.</summary>
    public Task<bool> Completion { get; private set; } = Task.FromResult(false);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Completion = Task.Run(() => EnsureAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    public async Task<bool> EnsureAsync(CancellationToken cancellationToken)
    {
        try
        {
            var database = client.GetDatabase(options.DatabaseName);
            try
            {
                await database.CreateCollectionAsync(options.CollectionName, cancellationToken: cancellationToken);
            }
            catch (MongoCommandException exception) when (exception.Code == NamespaceExists)
            {
                // Already created (by a previous start or by the local init script).
            }

            var collection = database.GetCollection<BsonDocument>(options.CollectionName);
            var existing = await (await collection.Indexes.ListAsync(cancellationToken)).ToListAsync(cancellationToken);
            var retentionSeconds = options.RetentionDays * 86_400L;
            var models = new List<CreateIndexModel<BsonDocument>>();

            var ttl = existing.FirstOrDefault(index => index.GetValue("name", BsonNull.Value) == TtlIndexName);
            if (ttl is null)
                models.Add(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("timestampUtc"),
                    new CreateIndexOptions { Name = TtlIndexName, ExpireAfter = TimeSpan.FromSeconds(retentionSeconds) }));
            else if (!ttl.TryGetValue("expireAfterSeconds", out var current) || current.ToInt64() != retentionSeconds)
                await UpdateRetentionAsync(database, retentionSeconds, cancellationToken);

            models.Add(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("correlationId"),
                new CreateIndexOptions { Name = "ix_correlationId" }));
            models.Add(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("level").Descending("timestampUtc"),
                new CreateIndexOptions { Name = "ix_level_timestamp" }));
            models.Add(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("scope.tenantId").Descending("timestampUtc"),
                new CreateIndexOptions { Name = "ix_tenant_timestamp" }));

            // Creating an index identical to an existing one is a no-op, so repeated starts converge on the same set.
            await collection.Indexes.CreateManyAsync(models, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            diagnostics.Report("indexes", $"Could not prepare the log collection and indexes ({exception.GetType().Name}); logging continues and preparation will be retried on the next start.");
            return false;
        }
    }

    private async Task UpdateRetentionAsync(IMongoDatabase database, long retentionSeconds, CancellationToken cancellationToken)
    {
        var command = new BsonDocument
        {
            { "collMod", options.CollectionName },
            { "index", new BsonDocument { { "name", TtlIndexName }, { "expireAfterSeconds", retentionSeconds } } }
        };
        try
        {
            await database.RunCommandAsync<BsonDocument>(command, cancellationToken: cancellationToken);
        }
        catch (MongoCommandException exception) when (exception.Code == Unauthorized)
        {
            diagnostics.Report("retention", "The log user may not change the TTL retention (collMod denied); the existing retention was kept.");
        }
    }
}
