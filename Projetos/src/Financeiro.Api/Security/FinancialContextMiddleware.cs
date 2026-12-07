using System.Security.Claims;
using Financeiro.Infrastructure.Access;
using Financeiro.Infrastructure.Logging;

namespace Financeiro.Api.Security;

public sealed class FinancialContextMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ScopeResolver resolver, FinancialScope scope)
    {
        if (context.User.Identity?.IsAuthenticated == true &&
            Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) &&
            Guid.TryParse(context.User.FindFirstValue("sid"), out var sessionId))
        {
            await resolver.ResolveAsync(sessionId, userId, context.RequestAborted);
            // Enrich every later log event of this request with server-resolved, opaque identifiers only.
            if (context.Features.Get<RequestLogContext>() is { } logContext)
            {
                logContext.UserId = userId;
                logContext.TenantId = scope.TenantId;
                logContext.SpaceId = scope.SpaceId;
            }
        }
        await next(context);
    }
}
