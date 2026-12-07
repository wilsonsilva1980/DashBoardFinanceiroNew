using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Financeiro.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Financeiro.Api.IntegrationTests;

[Trait("Category", "Database")]
public class ImportApiTests
{
    private static byte[] RentWorkbook(int months = 1) => new ImportWorkbook().Annual("2026",
        [.. Enumerable.Range(1, months).Select(m => ("Aluguel", (string?)null, m, (object)2000, (object?)null, (string?)null, (string?)null))]).Build();

    private static async Task AddMemberAsync(TestApi api, Guid tenantId, Guid spaceId, string email, string roleName)
    {
        await using var db = api.OpenMaintenance();
        var userId = (await db.Users.SingleAsync(x => x.Email == email)).Id;
        var role = await db.SpaceRoles.SingleAsync(x => x.Name == roleName);
        db.AddRange(new TenantMember { TenantId = tenantId, UserId = userId },
            new SpaceMember { TenantId = tenantId, SpaceId = spaceId, UserId = userId },
            new MemberRole { TenantId = tenantId, SpaceId = spaceId, UserId = userId, RoleId = role.Id });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task AnonymousRequestsAreRejected()
    {
        await using var api = await TestApi.CreateAsync();
        using var anonymous = api.Browser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/importacoes")).StatusCode);
        await using var db = api.OpenMaintenance();
        Assert.Equal(0, await db.ImportBatches.CountAsync());
    }

    [Theory]
    [InlineData("Leitor")]
    [InlineData("Operador")]
    public async Task RolesWithoutImportPermissionCannotReadOrMutate(string roleName)
    {
        await using var api = await TestApi.CreateAsync();
        using var owner = api.Browser();
        await TestApi.RegisterAndLoginAsync(owner, "owner@example.test");
        var (tenantId, spaceId) = await ImportApi.OnboardAsync(owner);
        var batchId = await ImportApi.UploadAsync(owner, RentWorkbook());

        using var member = api.Browser();
        await TestApi.RegisterAndLoginAsync(member, "member@example.test");
        await AddMemberAsync(api, tenantId, spaceId, "member@example.test", roleName);
        (await member.PostAsJsonAsync("/api/v1/context/select", new { tenantId, spaceId })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync("/api/v1/importacoes")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync($"/api/v1/importacoes/{batchId}/registros")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync($"/api/v1/importacoes/{batchId}/relatorio")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ImportApi.UploadRawAsync(member, RentWorkbook(2))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsync($"/api/v1/importacoes/{batchId}/confirmar?version=1", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsync($"/api/v1/importacoes/{batchId}/cancelar?version=1", null)).StatusCode);
        await using var db = api.OpenMaintenance();
        Assert.Equal(1, await db.ImportBatches.CountAsync());
        Assert.Equal(ImportState.Analyzed, (await db.ImportBatches.SingleAsync()).State);
    }

    [Fact]
    public async Task MutationsWithoutValidCsrfAreRejected()
    {
        await using var api = await TestApi.CreateAsync();
        using var browser = api.Browser();
        await TestApi.RegisterAndLoginAsync(browser, "owner@example.test");
        await ImportApi.OnboardAsync(browser);
        var batchId = await ImportApi.UploadAsync(browser, RentWorkbook());
        var row = Assert.Single(await ImportApi.RecordsAsync(browser, batchId));

        browser.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        Assert.Equal(HttpStatusCode.BadRequest, (await ImportApi.UploadRawAsync(browser, RentWorkbook(2))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync($"/api/v1/importacoes/{batchId}/registros/{row.GetProperty("id").GetGuid()}/decisao",
            new { decision = "Approved", version = row.GetProperty("version").GetInt64() })).StatusCode);
        browser.DefaultRequestHeaders.Add("X-CSRF-TOKEN", "invalid");
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync($"/api/v1/importacoes/{batchId}/cancelar?version=1", null)).StatusCode);

        await using var db = api.OpenMaintenance();
        Assert.Equal(1, await db.ImportBatches.CountAsync());
        Assert.Equal(ImportState.Analyzed, (await db.ImportBatches.SingleAsync()).State);
        Assert.Equal(ImportDecision.Pending, (await db.ImportSourceRecords.SingleAsync(x => x.Classification == ImportRecordClass.Record)).Decision);
    }

    [Fact]
    public async Task BatchesOfAnotherSpaceAreNotFound()
    {
        await using var api = await TestApi.CreateAsync();
        using var owner = api.Browser();
        await TestApi.RegisterAndLoginAsync(owner, "owner@example.test");
        await ImportApi.OnboardAsync(owner);
        var batchId = await ImportApi.UploadAsync(owner, RentWorkbook());
        var row = Assert.Single(await ImportApi.RecordsAsync(owner, batchId));
        var rowId = row.GetProperty("id").GetGuid();

        using var stranger = api.Browser();
        await TestApi.RegisterAndLoginAsync(stranger, "stranger@example.test");
        await ImportApi.OnboardAsync(stranger, "stranger");

        string[] reads = [$"/api/v1/importacoes/{batchId}", $"/api/v1/importacoes/{batchId}/registros", $"/api/v1/importacoes/{batchId}/pendencias",
            $"/api/v1/importacoes/{batchId}/reconciliacao", $"/api/v1/importacoes/{batchId}/relatorio"];
        foreach (var path in reads)
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync($"/api/v1/importacoes/{batchId}/registros/{rowId}/decisao",
            new { decision = "Approved", version = row.GetProperty("version").GetInt64() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/v1/importacoes/{batchId}/confirmar?version=1", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/v1/importacoes/{batchId}/cancelar?version=1", null)).StatusCode);
        var list = await stranger.GetFromJsonAsync<JsonElement>("/api/v1/importacoes");
        Assert.Equal(0, list.GetProperty("total").GetInt32());

        // Uploading the same file in another space starts an independent batch.
        var strangerBatch = await ImportApi.UploadAsync(stranger, RentWorkbook());
        Assert.NotEqual(batchId, strangerBatch);
        await using var db = api.OpenMaintenance();
        Assert.Equal(ImportDecision.Pending, (await db.ImportSourceRecords.SingleAsync(x => x.Id == rowId)).Decision);
        Assert.Equal(ImportState.Analyzed, (await db.ImportBatches.SingleAsync(x => x.Id == batchId)).State);
    }

    [Fact]
    public async Task StaleVersionsAreConflicts()
    {
        await using var api = await TestApi.CreateAsync();
        using var browser = api.Browser();
        await TestApi.RegisterAndLoginAsync(browser, "owner@example.test");
        await ImportApi.OnboardAsync(browser);
        var batchId = await ImportApi.UploadAsync(browser, RentWorkbook());
        var row = Assert.Single(await ImportApi.RecordsAsync(browser, batchId));
        var path = $"/api/v1/importacoes/{batchId}/registros/{row.GetProperty("id").GetGuid()}/decisao";
        var version = row.GetProperty("version").GetInt64();

        (await browser.PostAsJsonAsync(path, new { decision = "Approved", version })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsJsonAsync(path, new { decision = "Rejected", version })).StatusCode);
        var batchVersion = (await ImportApi.BatchAsync(browser, batchId)).GetProperty("version").GetInt64();
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/api/v1/importacoes/{batchId}/confirmar?version={batchVersion + 7}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/api/v1/importacoes/{batchId}/cancelar?version={batchVersion + 7}", null)).StatusCode);

        await using var db = api.OpenMaintenance();
        Assert.Equal(ImportDecision.Approved, (await db.ImportSourceRecords.SingleAsync(x => x.Classification == ImportRecordClass.Record)).Decision);
        Assert.Equal(ImportState.Analyzed, (await db.ImportBatches.SingleAsync()).State);
        Assert.Equal(0, await db.Obligations.CountAsync());
    }

    [Fact]
    public async Task ReportExportsEveryFilteredRowBeyondTheFirstPage()
    {
        await using var api = await TestApi.CreateAsync();
        using var browser = api.Browser();
        await TestApi.RegisterAndLoginAsync(browser, "owner@example.test");
        await ImportApi.OnboardAsync(browser);
        var batchId = await ImportApi.UploadAsync(browser, RentWorkbook(12));

        var page = await browser.GetFromJsonAsync<JsonElement>($"/api/v1/importacoes/{batchId}/registros?page=1&pageSize=5");
        Assert.Equal(5, page.GetProperty("items").GetArrayLength());
        Assert.Equal(13, page.GetProperty("total").GetInt32());
        var second = await browser.GetFromJsonAsync<JsonElement>($"/api/v1/importacoes/{batchId}/registros?page=3&pageSize=5");
        Assert.Equal(3, second.GetProperty("items").GetArrayLength());

        var report = await browser.GetAsync($"/api/v1/importacoes/{batchId}/relatorio");
        report.EnsureSuccessStatusCode();
        Assert.Equal("text/csv", report.Content.Headers.ContentType?.MediaType);
        var lines = (await report.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("aba;linha;", lines[0]);
        Assert.Equal(14, lines.Length);

        await ImportApi.ApproveAllAsync(browser, batchId);
        var approved = (await (await browser.GetAsync($"/api/v1/importacoes/{batchId}/relatorio?decision=Approved")).Content.ReadAsStringAsync())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(13, approved.Length);
    }

    [Fact]
    public async Task CancelKeepsFinancialDataUntouchedAndAllowsAFreshImport()
    {
        await using var api = await TestApi.CreateAsync();
        using var browser = api.Browser();
        await TestApi.RegisterAndLoginAsync(browser, "owner@example.test");
        await ImportApi.OnboardAsync(browser);
        var workbook = RentWorkbook();
        var batchId = await ImportApi.UploadAsync(browser, workbook);
        Assert.Equal(batchId, await ImportApi.UploadAsync(browser, workbook));
        await ImportApi.ApproveAllAsync(browser, batchId);

        var version = (await ImportApi.BatchAsync(browser, batchId)).GetProperty("version").GetInt64();
        (await browser.PostAsync($"/api/v1/importacoes/{batchId}/cancelar?version={version}", null)).EnsureSuccessStatusCode();
        Assert.Equal("Cancelled", (await ImportApi.BatchAsync(browser, batchId)).GetProperty("state").GetString());
        var refused = await ImportApi.ConfirmRawAsync(browser, batchId);
        Assert.False(refused.IsSuccessStatusCode);

        var fresh = await ImportApi.UploadAsync(browser, workbook);
        Assert.NotEqual(batchId, fresh);
        await using var db = api.OpenMaintenance();
        Assert.Equal(0, await db.Obligations.CountAsync());
        Assert.Equal(0, await db.PayableTitles.CountAsync());
        Assert.Equal(0, await db.ImportLinks.CountAsync());
        Assert.Contains(await db.AuditRecords.Select(x => x.Action).ToArrayAsync(), x => x == "importacao.cancelada");
    }
}
