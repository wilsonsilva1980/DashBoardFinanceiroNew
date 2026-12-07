using MongoDB.Driver;

namespace Financeiro.Infrastructure.Logging;

/// <summary>Durable destination of a batch of log documents.</summary>
public interface ILogDocumentSink
{
    Task WriteAsync(IReadOnlyList<LogEntry> batch, CancellationToken cancellationToken);
}

public sealed class MongoLogDocumentSink(IMongoClient client, MongoLoggingOptions options) : ILogDocumentSink
{
    private readonly IMongoCollection<LogEntry> _collection =
        client.GetDatabase(options.DatabaseName).GetCollection<LogEntry>(options.CollectionName);

    public async Task WriteAsync(IReadOnlyList<LogEntry> batch, CancellationToken cancellationToken)
    {
        try
        {
            await _collection.InsertManyAsync(batch, new InsertManyOptions { IsOrdered = false }, cancellationToken);
        }
        catch (MongoBulkWriteException<LogEntry> exception)
            when (exception.WriteConcernError is null && exception.WriteErrors.All(error => error.Category == ServerErrorCategory.DuplicateKey))
        {
            // A retried batch keeps the ids assigned on the first attempt: documents already stored are duplicates and the
            // remaining ones were inserted by this unordered call, so the batch is complete.
        }
    }
}
