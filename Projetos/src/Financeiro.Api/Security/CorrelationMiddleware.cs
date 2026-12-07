using System.Diagnostics;
using System.Text.RegularExpressions;
using Financeiro.Infrastructure.Logging;

namespace Financeiro.Api.Security;

public sealed partial class CorrelationMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Correlation-Id";
    public const int MaxLength = 128;

    public async Task InvokeAsync(HttpContext context, ILogger<CorrelationMiddleware> logger)
    {
        // An invalid incoming value is discarded and never logged (log injection, unbounded index cardinality).
        var incoming = context.Request.Headers[HeaderName].ToString();
        var correlationId = IsValid(incoming) ? incoming : context.TraceIdentifier;

        context.TraceIdentifier = correlationId;
        // Set when the response starts: UseExceptionHandler clears headers before writing the error response.
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = correlationId;
            return Task.CompletedTask;
        });

        var logContext = new RequestLogContext();
        context.Features.Set(logContext);
        var method = context.Request.Method;
        var path = context.Request.Path.Value ?? string.Empty; // PathString never includes the query string.
        var started = Stopwatch.GetTimestamp();

        using (logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = correlationId,
            ["TraceId"] = context.TraceIdentifier,
            ["RequestPath"] = path,
            [nameof(RequestLogContext)] = logContext
        }))
        {
            var failed = false;
            try
            {
                await next(context);
            }
            catch
            {
                failed = true;
                throw;
            }
            finally
            {
                // UseExceptionHandler runs after this middleware, so the status here is final; an exception that still escapes
                // becomes a 500 from the server unless the response had already started.
                var status = failed && !context.Response.HasStarted ? StatusCodes.Status500InternalServerError : context.Response.StatusCode;
                logger.Log(LogLevel.Information, LogEvents.RequestCompleted, "Request completed with {StatusCode} {Method} {Path} in {DurationMs} ms",
                    status, method, path, Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 3));
            }
        }
    }

    public static bool IsValid(string? value) => !string.IsNullOrEmpty(value) && AllowedPattern().IsMatch(value);

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$")]
    private static partial Regex AllowedPattern();
}
