using System.Threading.Channels;

namespace Financeiro.Infrastructure.Logging;

/// <summary>
/// Bounded in-memory queue between request threads and the background writer. Enqueueing is O(1) and never blocks: when
/// the queue is full the event is discarded and counted.
/// </summary>
public sealed class LogQueue
{
    private readonly Channel<LogEntry> _channel;
    private long _dropped;
    private long _totalDropped;

    public LogQueue(MongoLoggingOptions options)
    {
        // Wait + TryWrite: TryWrite returns false when full, which lets us count the discard (DropWrite would hide it).
        _channel = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(options.QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public ChannelReader<LogEntry> Reader => _channel.Reader;

    /// <summary>Events discarded and not yet reported.</summary>
    public long PendingDropped => Interlocked.Read(ref _dropped);

    /// <summary>Events discarded since the process started.</summary>
    public long TotalDropped => Interlocked.Read(ref _totalDropped);

    public bool TryEnqueue(LogEntry entry)
    {
        if (_channel.Writer.TryWrite(entry)) return true;
        AddDropped(1);
        return false;
    }

    public void AddDropped(long count)
    {
        if (count <= 0) return;
        Interlocked.Add(ref _dropped, count);
        Interlocked.Add(ref _totalDropped, count);
    }

    /// <summary>Returns the discards not yet reported and resets that counter.</summary>
    public long TakeDropped() => Interlocked.Exchange(ref _dropped, 0);

    public void Complete() => _channel.Writer.TryComplete();
}
