using System.Collections.Concurrent;

namespace Financeiro.Infrastructure.Logging;

/// <summary>
/// Internal diagnostics of the MongoDB log destination, written straight to the console error stream (never through
/// <c>ILogger</c>, to avoid recursion) and rate-limited per key. Messages carry only exception types, never exception
/// messages or connection details.
/// </summary>
public sealed class LogDiagnostics(TextWriter? output = null, TimeProvider? clock = null, TimeSpan? interval = null)
{
    private readonly TextWriter _output = output ?? Console.Error;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastWritten = new();

    /// <summary>Writes the message without rate limiting (callers control their own cadence).</summary>
    public void Write(string message)
    {
        try
        {
            lock (_output) _output.WriteLine($"[MongoLogging] {message}");
        }
        catch (Exception)
        {
            // Diagnostics must never fail the caller.
        }
    }

    /// <summary>Writes the message unless the same key was written less than the configured interval ago.</summary>
    public bool Report(string key, string message)
    {
        var now = _clock.GetUtcNow();
        var written = false;
        _lastWritten.AddOrUpdate(key,
            _ => { written = true; return now; },
            (_, last) =>
            {
                if (now - last < _interval) return last;
                written = true;
                return now;
            });
        if (!written) return false;
        Write(message);
        return true;
    }
}
