using System.Text.Json;
using Financeiro.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Financeiro.Api.IntegrationTests;

/// <summary>
/// End-to-end homologation with a fictitious workbook: counts and amounts per sheet, month and currency,
/// scenario sheets kept out of effective totals, idempotent reimport and audit trail. Runs on whichever
/// provider FINANCEIRO_TEST_PROVIDER selects (PostgreSql or SqlServer).
/// </summary>
[Trait("Category", "Database")]
public class ImportHomologationTests
{
    private static ImportWorkbook Fixture() => ImportMappingTests.AllFamilies()
        .Installments("2027", "Sofá", "2026-11-20", "Cartão Azul", 3, (1, 1, 2500, null, "Bruno", null));

    [Fact]
    public async Task FictitiousWorkbookMatchesExpectedTotalsAndReimportsIdempotently()
    {
        await using var api = await TestApi.CreateAsync();
        using var browser = api.Browser();
        await TestApi.RegisterAndLoginAsync(browser, "owner@example.test");
        await ImportApi.OnboardAsync(browser);

        var batchId = await ImportApi.UploadAsync(browser, Fixture().Build());
        var records = await ImportApi.RecordsAsync(browser, batchId);
        var perSheet = records.GroupBy(x => x.GetProperty("sheetName").GetString()!).ToDictionary(x => x.Key, x => x.Count());
        Assert.Equal(new Dictionary<string, int>
        {
            ["Pessoas"] = 2,
            ["Categorias"] = 1,
            ["Contas"] = 1,
            ["Cartões"] = 1,
            ["Serviços"] = 1,
            ["Viagem Chile"] = 1,
            ["Parcelas 2026"] = 2,
            ["2026"] = 2,
            ["2027"] = 1
        }, perSheet);
        await ImportApi.ApproveAllAsync(browser, batchId);
        var first = await ImportApi.ConfirmAsync(browser, batchId);
        Assert.Equal((12, 0), (first.GetProperty("created").GetInt32(), first.GetProperty("reused").GetInt32()));

        var expectedCounts = await CountsAsync(api);
        await using (var db = api.OpenMaintenance())
        {
            var titles = await db.PayableTitles.Join(db.Obligations, t => t.ObligationId, o => o.Id, (t, o) => new { t.Period, t.State, t.OriginalAmount, o.Currency })
                .ToArrayAsync();
            var effective = titles.Where(x => x.State == TitleState.Effective).ToArray();
            Assert.Equal(new Dictionary<DateOnly, decimal> { [new(2026, 1, 1)] = 2300m, [new(2026, 2, 1)] = 2300m },
                effective.GroupBy(x => x.Period).ToDictionary(x => x.Key, x => x.Sum(t => t.OriginalAmount)));
            Assert.Equal(new Dictionary<string, decimal> { ["BRL"] = 4600m },
                effective.GroupBy(x => x.Currency).ToDictionary(x => x.Key, x => x.Sum(t => t.OriginalAmount)));
            var forecast = Assert.Single(titles, x => x.State == TitleState.Forecast);
            Assert.Equal((new DateOnly(2027, 1, 1), 2500m), (forecast.Period, forecast.OriginalAmount));
            Assert.Equal(new Dictionary<string, decimal> { ["CLP"] = 150000m },
                (await db.TravelItems.ToArrayAsync()).GroupBy(x => x.Currency ?? "?").ToDictionary(x => x.Key, x => x.Sum(i => i.BaseAmount ?? 0m)));
            Assert.Equal(2300m, await db.HistoricalSettlements.SumAsync(x => x.Amount));
            Assert.Equal(0, await db.Payments.CountAsync());
        }

        // Same facts, different file (sheet order changed): everything is proven, nothing new is created.
        var second = await ImportApi.UploadAsync(browser, Fixture().Reversed().Build());
        Assert.NotEqual(batchId, second);
        Assert.Empty(await ImportApi.ReconciliationAsync(browser, second));
        await ImportApi.ApproveAllAsync(browser, second);
        var reimport = await ImportApi.ConfirmAsync(browser, second);
        Assert.Equal((0, 12), (reimport.GetProperty("created").GetInt32(), reimport.GetProperty("reused").GetInt32()));
        Assert.Equal(expectedCounts, await CountsAsync(api));

        await using var audit = api.OpenMaintenance();
        var actions = await audit.AuditRecords.Where(x => x.Action.StartsWith("importacao.")).Select(x => x.Action).ToArrayAsync();
        Assert.Equal(2, actions.Count(x => x == "importacao.analisada"));
        Assert.Equal(2, actions.Count(x => x == "importacao.confirmada"));
        Assert.Equal(2, actions.Count(x => x == "importacao.decisao_lote"));
        var details = await audit.AuditRecords.Where(x => x.Action.StartsWith("importacao.")).Select(x => x.ChangesJson).ToArrayAsync();
        Assert.DoesNotContain(details, x => (x.Contains("12345-6") || x.Contains("Aluguel")));
    }

    private static async Task<string> CountsAsync(TestApi api)
    {
        await using var db = api.OpenMaintenance();
        return JsonSerializer.Serialize(new[]
        {
            await db.Persons.CountAsync(), await db.Categorys.CountAsync(), await db.Institutions.CountAsync(),
            await db.BankAccounts.CountAsync(), await db.AccountPositions.CountAsync(), await db.CreditCards.CountAsync(),
            await db.Obligations.CountAsync(), await db.PayableTitles.CountAsync(), await db.Recurrences.CountAsync(),
            await db.RecurrencePrices.CountAsync(), await db.TravelBudgets.CountAsync(), await db.TravelItems.CountAsync(),
            await db.HistoricalSettlements.CountAsync(), await db.PlanningEntrys.CountAsync(), await db.Payments.CountAsync()
        });
    }
}
