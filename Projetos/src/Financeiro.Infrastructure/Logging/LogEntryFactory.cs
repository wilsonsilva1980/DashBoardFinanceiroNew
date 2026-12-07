using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using Financeiro.Infrastructure.Privacy;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;

namespace Financeiro.Infrastructure.Logging;

/// <summary>
/// Builds sanitized <see cref="LogEntry"/> documents: sensitive names redacted at any depth, bounded sizes, exception message
/// never read, and only primitive values or key/value structures stored (arbitrary objects are reduced to their bounded text).
/// </summary>
public sealed partial class LogEntryFactory(MongoLoggingOptions options, LogServiceInfo service, TimeProvider? clock = null)
{
    public const int MaxMessageLength = 2048;
    public const int MaxStringValueLength = 1024;
    public const int MaxStackTraceLength = 8192;
    public const int MaxProperties = 32;
    public const int MaxDepth = 4;
    public const string TruncatedMarker = "…[truncated]";
    private const string OriginalFormatKey = "{OriginalFormat}";
    private static readonly string[] RequestKeys = ["Method", "Path", "StatusCode", "DurationMs"];

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SensitiveDataRedactor _redactor = SensitiveDataRedactor.Logs;
    private readonly LogServiceDocument _service = new()
    {
        Name = service.Name,
        Version = service.Version,
        Environment = service.Environment,
        Provider = service.Provider,
        Instance = service.Instance
    };

    public LogEntry Create<TState>(string category, LogLevel level, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter, IExternalScopeProvider? scopes)
    {
        var values = state as IEnumerable<KeyValuePair<string, object?>>;
        var pairs = values?.ToList() ?? [];
        var template = pairs.FirstOrDefault(p => p.Key == OriginalFormatKey).Value as string;
        var isRequest = eventId.Id == LogEvents.RequestCompleted.Id;

        var properties = new BsonDocument();
        var sensitiveInState = false;
        foreach (var (key, value) in pairs)
        {
            if (key == OriginalFormatKey || (isRequest && RequestKeys.Contains(key))) continue;
            if (_redactor.IsSensitive(key)) sensitiveInState = true;
            if (properties.ElementCount >= MaxProperties) { properties["_truncatedProperties"] = true; break; }
            properties[key] = ConvertNamed(key, value, 1);
        }

        string? correlationId = null, traceId = null;
        RequestLogContext? context = null;
        scopes?.ForEachScope((scope, _) =>
        {
            switch (scope)
            {
                case RequestLogContext requestContext:
                    context = requestContext;
                    break;
                case IEnumerable<KeyValuePair<string, object?>> scopeValues:
                    foreach (var (key, value) in scopeValues)
                    {
                        if (key == "CorrelationId" && value is string correlation) correlationId = Truncate(correlation, 128);
                        else if (key == "TraceId" && value is string trace) traceId = Truncate(trace, 128);
                        else if (key == nameof(RequestLogContext) && value is RequestLogContext nested) context = nested;
                    }
                    break;
            }
        }, (object?)null);

        var message = sensitiveInState || formatter is null
            ? RenderRedacted(template ?? string.Empty, pairs)
            : SafeFormat(formatter, state);

        return new LogEntry
        {
            TimestampUtc = _clock.GetUtcNow().UtcDateTime,
            Level = level.ToString(),
            Category = Truncate(category, 256),
            EventId = eventId.Id == 0 ? null : eventId.Id,
            EventName = string.IsNullOrEmpty(eventId.Name) ? null : Truncate(eventId.Name, 128),
            MessageTemplate = Truncate(template ?? string.Empty, MaxMessageLength),
            Message = Truncate(message, MaxMessageLength),
            Properties = properties.ElementCount == 0 ? null : properties,
            CorrelationId = correlationId,
            TraceId = traceId,
            Request = isRequest ? CreateRequest(pairs) : null,
            Scope = CreateScope(context),
            Exception = CreateException(exception),
            Service = _service
        };
    }

    private LogExceptionInfo? CreateException(Exception? exception)
    {
        if (exception is null) return null;
        // Exception.Message (and Exception.ToString, which embeds it) may carry SQL parameters or personal data: never read them.
        return new LogExceptionInfo
        {
            Type = exception.GetType().FullName ?? exception.GetType().Name,
            StackTrace = options.IncludeStackTrace && exception.StackTrace is { } stack ? Truncate(stack, MaxStackTraceLength) : null
        };
    }

    private static LogScopeInfo? CreateScope(RequestLogContext? context)
    {
        if (context is null || (context.UserId is null && context.TenantId is null && context.SpaceId is null)) return null;
        return new LogScopeInfo
        {
            UserId = context.UserId?.ToString("D"),
            TenantId = context.TenantId?.ToString("D"),
            SpaceId = context.SpaceId?.ToString("D")
        };
    }

    private static LogRequestInfo? CreateRequest(List<KeyValuePair<string, object?>> pairs)
    {
        object? Get(string key) => pairs.FirstOrDefault(p => p.Key == key).Value;
        var path = Get("Path")?.ToString() ?? string.Empty;
        var query = path.IndexOf('?');
        if (query >= 0) path = path[..query];
        return new LogRequestInfo
        {
            Method = Truncate(Get("Method")?.ToString() ?? string.Empty, 16),
            Path = Truncate(path, MaxStringValueLength),
            StatusCode = Get("StatusCode") is { } status ? Convert.ToInt32(status, CultureInfo.InvariantCulture) : 0,
            DurationMs = Get("DurationMs") is { } duration ? Math.Round(Convert.ToDouble(duration, CultureInfo.InvariantCulture), 3) : 0
        };
    }

    private BsonValue ConvertNamed(string key, object? value, int depth) =>
        _redactor.IsSensitive(key) ? SensitiveDataRedactor.Redacted : ToBson(value, depth);

    private BsonValue ToBson(object? value, int depth)
    {
        switch (value)
        {
            case null: return BsonNull.Value;
            case string text: return Truncate(text, MaxStringValueLength);
            case bool flag: return flag;
            case int or short or byte or sbyte or ushort: return System.Convert.ToInt32(value, CultureInfo.InvariantCulture);
            case long or uint: return System.Convert.ToInt64(value, CultureInfo.InvariantCulture);
            case ulong unsigned: return unsigned <= long.MaxValue ? (long)unsigned : unsigned.ToString(CultureInfo.InvariantCulture);
            case double or float: return System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
            case decimal number: return new BsonDecimal128(number);
            case Guid id: return id.ToString("D");
            case DateTime date: return new BsonDateTime(date.ToUniversalTime());
            case DateTimeOffset offset: return new BsonDateTime(offset.UtcDateTime);
            case TimeSpan span: return span.TotalMilliseconds;
            case Enum enumValue: return enumValue.ToString();
        }

        if (depth >= MaxDepth) return "[depth-limit]";
        switch (value)
        {
            case IEnumerable<KeyValuePair<string, object?>> pairs:
                {
                    var document = new BsonDocument();
                    foreach (var (key, item) in pairs)
                    {
                        if (document.ElementCount >= MaxProperties) { document["_truncatedProperties"] = true; break; }
                        document[key] = ConvertNamed(key, item, depth + 1);
                    }
                    return document;
                }
            case IDictionary dictionary:
                {
                    var document = new BsonDocument();
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        if (document.ElementCount >= MaxProperties) { document["_truncatedProperties"] = true; break; }
                        var key = entry.Key.ToString() ?? string.Empty;
                        document[key] = ConvertNamed(key, entry.Value, depth + 1);
                    }
                    return document;
                }
            case IEnumerable sequence:
                {
                    var array = new BsonArray();
                    foreach (var item in sequence)
                    {
                        if (array.Count >= MaxProperties) { array.Add(TruncatedMarker); break; }
                        array.Add(ToBson(item, depth + 1));
                    }
                    return array;
                }
            default:
                return Truncate(SafeToString(value), MaxStringValueLength);
        }
    }

    private string RenderRedacted(string template, List<KeyValuePair<string, object?>> pairs) =>
        Placeholder().Replace(template, match =>
        {
            var name = match.Groups["name"].Value;
            if (_redactor.IsSensitive(name)) return SensitiveDataRedactor.Redacted;
            var found = pairs.FirstOrDefault(p => p.Key == name);
            return found.Key is null ? match.Value : SafeToString(found.Value);
        });

    private static string SafeFormat<TState>(Func<TState, Exception?, string> formatter, TState state)
    {
        try { return formatter(state, null); }
        catch (Exception) { return "[unformattable message]"; }
    }

    private static string SafeToString(object? value)
    {
        try { return System.Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty; }
        catch (Exception) { return "[unformattable value]"; }
    }

    internal static string Truncate(string value, int max) =>
        value.Length <= max ? value : string.Concat(value.AsSpan(0, max - TruncatedMarker.Length), TruncatedMarker);

    [GeneratedRegex(@"\{[@$]?(?<name>[A-Za-z0-9_]+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();
}
