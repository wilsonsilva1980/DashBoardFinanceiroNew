using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Financeiro.Api.Security;
using Financeiro.Infrastructure.Logging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Financeiro.Api.IntegrationTests;

/// <summary>Request correlation and completion logging, without a database (port 1 refuses connections quickly).</summary>
public sealed class RequestLoggingTests : IAsyncLifetime
{
    private readonly LogCapture _logs = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public Task InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("Database:Provider", "PostgreSql")
            .UseSetting("ConnectionStrings:Financeiro", "Host=localhost;Port=1;Database=financeiro;Timeout=2")
            .ConfigureLogging(logging => logging.AddProvider(_logs)));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string? correlationId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (correlationId is not null) request.Headers.TryAddWithoutValidation(CorrelationMiddleware.HeaderName, correlationId);
        return await _client.SendAsync(request);
    }

    private static string ResponseCorrelation(HttpResponseMessage response) =>
        Assert.Single(response.Headers.GetValues(CorrelationMiddleware.HeaderName));

    [Fact]
    public async Task ValidCorrelationHeaderIsPreservedInResponseAndLogs()
    {
        const string correlation = "pedido-2026_12.07:a1";
        var response = await GetAsync("/health", correlation);

        Assert.Equal(correlation, ResponseCorrelation(response));
        var completion = Assert.Single(_logs.RequestCompletions(correlation));
        Assert.Equal(correlation, completion.TraceId);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(-1)]
    [InlineData(-2)]
    public async Task InvalidCorrelationHeaderIsReplacedAndNeverLogged(int kind)
    {
        var invalid = kind switch { 300 => new string('a', 300), -1 => "valor com espaco", _ => "abc<script>" };
        var response = await GetAsync("/health", invalid);

        var effective = ResponseCorrelation(response);
        Assert.NotEqual(invalid, effective);
        Assert.True(CorrelationMiddleware.IsValid(effective));
        Assert.Single(_logs.RequestCompletions(effective));
        Assert.DoesNotContain(_logs.Entries, entry => System.Text.Json.JsonSerializer.Serialize(entry.Message + entry.CorrelationId + entry.TraceId + entry.Properties).Contains(invalid));
    }

    [Theory]
    [InlineData("linha\nquebrada")]
    [InlineData("linha\r\nquebrada")]
    public async Task CorrelationWithLineBreakIsReplaced(string invalid)
    {
        // Line breaks cannot travel through HttpClient, so the middleware is exercised directly.
        var context = new DefaultHttpContext { TraceIdentifier = "server-generated:1" };
        var response = new StartableResponseFeature();
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(response);
        context.Request.Headers[CorrelationMiddleware.HeaderName] = invalid;
        var middleware = new CorrelationMiddleware(_ => Task.CompletedTask);
        await middleware.InvokeAsync(context, NullLogger<CorrelationMiddleware>.Instance);
        await response.StartAsync();

        Assert.Equal("server-generated:1", context.TraceIdentifier);
        Assert.Equal("server-generated:1", context.Response.Headers[CorrelationMiddleware.HeaderName].ToString());
    }

    [Fact]
    public async Task HandledErrorReturnsEffectiveCorrelationInProblemDetails()
    {
        using var csrfRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/csrf");
        var csrf = await (await _client.SendAsync(csrfRequest)).Content.ReadFromJsonAsync<JsonElement>();
        using var login = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new { email = "ninguem@example.com", password = "SenhaQualquer123!" })
        };
        login.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        login.Headers.TryAddWithoutValidation(CorrelationMiddleware.HeaderName, "valor invalido com espaco");

        var response = await _client.SendAsync(login);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var effective = ResponseCorrelation(response);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(effective, problem.GetProperty("correlationId").GetString());
        Assert.Equal(effective, problem.GetProperty("traceId").GetString());
        var completion = Assert.Single(_logs.RequestCompletions(effective));
        Assert.Equal(500, completion.Request!.StatusCode);
        Assert.Equal("POST", completion.Request.Method);
    }

    [Fact]
    public async Task SuccessfulRequestEmitsOneCompletionWithDuration()
    {
        var response = await GetAsync("/health", "health-1");
        response.EnsureSuccessStatusCode();

        var completion = Assert.Single(_logs.RequestCompletions("health-1"));
        Assert.Equal(LogEvents.RequestCompleted.Id, completion.EventId);
        Assert.Equal("GET", completion.Request!.Method);
        Assert.Equal("/health", completion.Request.Path);
        Assert.Equal(200, completion.Request.StatusCode);
        Assert.True(completion.Request.DurationMs >= 0);
        Assert.Null(completion.Scope);
    }

    [Fact]
    public async Task ClientErrorEmitsOneCompletionWithFinalStatus()
    {
        var response = await GetAsync("/api/v1/auth/me", "anon-401");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        var completion = Assert.Single(_logs.RequestCompletions("anon-401"));
        Assert.Equal(401, completion.Request!.StatusCode);
        Assert.Null(completion.Scope);
    }

    [Fact]
    public async Task QueryStringIsNeverLogged()
    {
        await GetAsync("/health?token=segredo-na-query&x=1", "query-1");

        var completion = Assert.Single(_logs.RequestCompletions("query-1"));
        Assert.Equal("/health", completion.Request!.Path);
        Assert.DoesNotContain(_logs.Entries, entry => entry.Message.Contains("segredo-na-query") || (entry.Properties?.ToString() ?? "").Contains("segredo-na-query"));
    }

    private sealed class StartableResponseFeature : Microsoft.AspNetCore.Http.Features.HttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _starting = [];
        public override void OnStarting(Func<object, Task> callback, object state) => _starting.Add((callback, state));
        public async Task StartAsync()
        {
            foreach (var (callback, state) in Enumerable.Reverse(_starting)) await callback(state);
        }
    }
}
