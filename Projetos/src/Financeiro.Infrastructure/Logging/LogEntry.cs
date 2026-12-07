using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Financeiro.Infrastructure.Logging;

/// <summary>A sanitized log event as stored in the <c>application_logs</c> collection (schema version 1).</summary>
public sealed class LogEntry
{
    public const int CurrentSchemaVersion = 1;

    [BsonId] public ObjectId Id { get; set; }
    [BsonElement("timestampUtc"), BsonDateTimeOptions(Kind = DateTimeKind.Utc)] public DateTime TimestampUtc { get; init; }
    [BsonElement("level")] public required string Level { get; init; }
    [BsonElement("category")] public required string Category { get; init; }
    [BsonElement("eventId"), BsonIgnoreIfNull] public int? EventId { get; init; }
    [BsonElement("eventName"), BsonIgnoreIfNull] public string? EventName { get; init; }
    [BsonElement("messageTemplate")] public required string MessageTemplate { get; init; }
    [BsonElement("message")] public required string Message { get; init; }
    [BsonElement("properties"), BsonIgnoreIfNull] public BsonDocument? Properties { get; init; }
    [BsonElement("correlationId"), BsonIgnoreIfNull] public string? CorrelationId { get; init; }
    [BsonElement("traceId"), BsonIgnoreIfNull] public string? TraceId { get; init; }
    [BsonElement("request"), BsonIgnoreIfNull] public LogRequestInfo? Request { get; init; }
    [BsonElement("scope"), BsonIgnoreIfNull] public LogScopeInfo? Scope { get; init; }
    [BsonElement("exception"), BsonIgnoreIfNull] public LogExceptionInfo? Exception { get; init; }
    [BsonElement("service")] public required LogServiceDocument Service { get; init; }
    [BsonElement("schemaVersion")] public int SchemaVersion { get; init; } = CurrentSchemaVersion;
}

public sealed class LogRequestInfo
{
    [BsonElement("method")] public required string Method { get; init; }
    [BsonElement("path")] public required string Path { get; init; }
    [BsonElement("statusCode")] public int StatusCode { get; init; }
    [BsonElement("durationMs")] public double DurationMs { get; init; }
}

/// <summary>Opaque identifiers of the server-resolved context; never names, e-mails or financial data.</summary>
public sealed class LogScopeInfo
{
    [BsonElement("tenantId"), BsonIgnoreIfNull] public string? TenantId { get; init; }
    [BsonElement("spaceId"), BsonIgnoreIfNull] public string? SpaceId { get; init; }
    [BsonElement("userId"), BsonIgnoreIfNull] public string? UserId { get; init; }
}

/// <summary>Exception details; the exception message is never stored.</summary>
public sealed class LogExceptionInfo
{
    [BsonElement("type")] public required string Type { get; init; }
    [BsonElement("stackTrace"), BsonIgnoreIfNull] public string? StackTrace { get; init; }
}

public sealed class LogServiceDocument
{
    [BsonElement("name")] public required string Name { get; init; }
    [BsonElement("version")] public required string Version { get; init; }
    [BsonElement("environment")] public required string Environment { get; init; }
    [BsonElement("provider")] public required string Provider { get; init; }
    [BsonElement("instance")] public required string Instance { get; init; }
}

/// <summary>Event ids with a dedicated mapping in the stored document.</summary>
public static class LogEvents
{
    /// <summary>Completion of an HTTP request; properties <c>Method</c>, <c>Path</c>, <c>StatusCode</c> and <c>DurationMs</c> map to <c>request</c>.</summary>
    public static readonly EventId RequestCompleted = new(1000, "RequestCompleted");
}

/// <summary>
/// Per-request, mutable log context. Created at the start of the pipeline and placed in the logging scope, then filled once the
/// server resolves the authenticated context, so every later event of the request (including completion) carries the identifiers.
/// </summary>
public sealed class RequestLogContext
{
    public Guid? UserId { get; set; }
    public Guid? TenantId { get; set; }
    public Guid? SpaceId { get; set; }
}
