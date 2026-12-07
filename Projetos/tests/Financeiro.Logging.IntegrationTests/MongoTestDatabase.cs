using Financeiro.Infrastructure.Logging;
using MongoDB.Driver;

namespace Financeiro.Logging.IntegrationTests;

/// <summary>Disposable database on the server named by FINANCEIRO_TEST_MONGO_CONNECTION; dropped when the test ends.</summary>
public sealed class MongoTestDatabase : IAsyncDisposable
{
    public const string ConnectionVariable = "FINANCEIRO_TEST_MONGO_CONNECTION";

    public MongoTestDatabase(int retentionDays = 30)
    {
        var connection = Environment.GetEnvironmentVariable(ConnectionVariable);
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException($"Set {ConnectionVariable} for MongoDB log integration tests (see Projetos/README.md).");
        Options = With(connection, "financeiro_logs_test_" + Guid.NewGuid().ToString("N"), retentionDays);
        Client = new MongoClient(MongoLoggingConfiguration.CreateClientSettings(Options));
    }

    public MongoLoggingOptions Options { get; }
    public IMongoClient Client { get; }
    public IMongoDatabase Database => Client.GetDatabase(Options.DatabaseName);

    public MongoLoggingOptions WithRetention(int retentionDays) => With(Options.ConnectionString, Options.DatabaseName, retentionDays);

    private static MongoLoggingOptions With(string connection, string database, int retentionDays) => new()
    {
        ConnectionString = connection,
        DatabaseName = database,
        RetentionDays = retentionDays,
        ServerSelectionTimeout = TimeSpan.FromSeconds(5)
    };

    public async ValueTask DisposeAsync() => await Client.DropDatabaseAsync(Options.DatabaseName);
}
