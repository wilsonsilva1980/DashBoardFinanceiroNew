using System.Globalization;
using Microsoft.Extensions.Hosting;

namespace Financeiro.Infrastructure.Logging;

/// <summary>
/// Drains <see cref="LogQueue"/> and writes batches by size or by time. A failing batch is retried with exponential backoff;
/// after the last attempt it is dropped (and counted) and writing pauses for a growing interval, then resumes on its own.
/// On shutdown the remaining events get one bounded attempt.
/// </summary>
public sealed class MongoLogWriter(LogQueue queue, ILogDocumentSink sink, MongoLoggingOptions options, LogDiagnostics diagnostics,
    TimeProvider? clock = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private List<LogEntry>? _inFlight;
    private int _pauseLevel;
    private DateTimeOffset _lastDropReport = DateTimeOffset.MinValue;

    /// <summary>Consecutive failed batches; zero while the destination is healthy.</summary>
    public int PauseLevel => Volatile.Read(ref _pauseLevel);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var batch = await ReadBatchAsync(stoppingToken);
                if (batch is null) break;
                if (batch.Count > 0) await WriteWithRetryAsync(batch, stoppingToken);
                _inFlight = null;
                ReportDropped(force: false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown: StopAsync drains what is left, including the batch in flight.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        queue.Complete();

        var pending = _inFlight ?? [];
        _inFlight = null;
        while (queue.Reader.TryRead(out var entry)) pending.Add(entry);

        var written = 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.ShutdownTimeout);
        try
        {
            foreach (var chunk in pending.Chunk(options.BatchSize))
            {
                await sink.WriteAsync(chunk, deadline.Token).WaitAsync(deadline.Token);
                written += chunk.Length;
            }
        }
        catch (Exception exception)
        {
            queue.AddDropped(pending.Count - written);
            diagnostics.Write($"Shutdown flush stopped ({exception.GetType().Name}); {pending.Count - written} log events were not stored.");
        }
        ReportDropped(force: true);
    }

    private async Task<List<LogEntry>?> ReadBatchAsync(CancellationToken stoppingToken)
    {
        if (!await queue.Reader.WaitToReadAsync(stoppingToken)) return null;

        var batch = new List<LogEntry>(options.BatchSize);
        _inFlight = batch;
        using var flush = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        flush.CancelAfter(options.FlushInterval);
        while (true)
        {
            while (batch.Count < options.BatchSize && queue.Reader.TryRead(out var entry)) batch.Add(entry);
            if (batch.Count >= options.BatchSize) break;
            try
            {
                if (!await queue.Reader.WaitToReadAsync(flush.Token)) break;
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                break; // Flush interval elapsed: write the partial batch.
            }
        }
        return batch;
    }

    private async Task WriteWithRetryAsync(List<LogEntry> batch, CancellationToken stoppingToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await sink.WriteAsync(batch, stoppingToken).WaitAsync(stoppingToken);
                if (Interlocked.Exchange(ref _pauseLevel, 0) > 0)
                    diagnostics.Write("MongoDB log destination recovered; writing resumed.");
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                diagnostics.Report("write", $"Writing {batch.Count} log events failed ({exception.GetType().Name}), attempt {attempt}/{options.MaxBatchAttempts}.");
                if (attempt >= options.MaxBatchAttempts) break;
                await Task.Delay(options.RetryBaseDelay * Math.Pow(2, attempt - 1), _clock, stoppingToken);
            }
        }

        queue.AddDropped(batch.Count);
        _inFlight = null;
        var level = Interlocked.Increment(ref _pauseLevel);
        var pause = TimeSpan.FromTicks(Math.Min(options.PauseMax.Ticks, (long)(options.PauseBase.Ticks * Math.Pow(2, Math.Min(level - 1, 30)))));
        diagnostics.Report("pause", $"MongoDB log destination unavailable; batch dropped and writing paused for {pause.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s.");
        ReportDropped(force: false);
        await Task.Delay(pause, _clock, stoppingToken);
    }

    private void ReportDropped(bool force)
    {
        if (queue.PendingDropped == 0) return;
        var now = _clock.GetUtcNow();
        if (!force && now - _lastDropReport < options.DroppedReportInterval) return;
        _lastDropReport = now;
        var dropped = queue.TakeDropped();
        if (dropped > 0)
            diagnostics.Write($"{dropped} log events were dropped since the last report ({queue.TotalDropped} since start).");
    }
}
