using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Financeiro.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using static Financeiro.Api.IntegrationTests.ImportWorkbook;

namespace Financeiro.Api.IntegrationTests;

[Trait("Category", "Database")]
public class ImportMappingTests
{
    internal static ImportWorkbook AllFamilies() => new ImportWorkbook()
        .Sheet("Pessoas", Row((1, "Nome"), (2, "Descrição")), Row((1, "Ana"), (2, "Titular")), Row((1, "Bruno"), (2, "Dependente")))
        .Sheet("Categorias", Row((1, "Nome"), (2, "Descrição")), Row((1, "Moradia"), (2, "Casa")))
        .Sheet("Contas",
            Row((1, "Nome"), (2, "Banco"), (3, "Agência"), (4, "Conta"), (5, "Moeda"), (6, "Limite"), (7, "Saldo"), (8, "Data Posição")),
            Row((1, "Corrente"), (2, "Banco Azul"), (3, "0001"), (4, "12345-6"), (5, "BRL"), (6, 500), (7, 1200.5m), (8, "2026-01-31")))
        .Sheet("Cartões",
            Row((1, "Nome"), (2, "Banco"), (3, "Bandeira"), (4, "Dia Vencimento"), (5, "Dia Fechamento"), (6, "Limite")),
            Row((1, "Cartão Azul"), (2, "Banco Azul"), (3, "Visa"), (4, 10), (5, 3), (6, 5000)))
        .Sheet("Serviços",
            Row((1, "Descrição"), (2, "Valor"), (3, "Data Compra"), (4, "Responsável")),
            Row((1, "Internet"), (2, 120), (3, "2026-01-05"), (4, "Ana")))
        .Sheet("Viagem Chile",
            Row((1, "Item"), (2, "Moeda"), (3, "Valor"), (4, "Categoria")),
            Row((1, "Hotel"), (2, "CLP"), (3, 150000), (4, "Hospedagem")))
        .Installments("Parcelas 2026", "Notebook", "2025-12-10", "Cartão Azul", 10,
            (1, 1, 300, null, "Ana", null),
            (2, 2, 300, 300, "Ana", "Pago"))
        .Annual("2026",
            ("Aluguel", "Moradia", 1, 2000, null, "Bruno", null),
            ("Aluguel", "Moradia", 2, 2000, 2000, "Bruno", "P"));

    [Fact]
    public async Task ConfirmMapsEveryApprovedFamilyThroughTheFinancialUseCases()
    {
        await using var api = await TestApi.CreateAsync();
        using var browser = api.Browser();
        await TestApi.RegisterAndLoginAsync(browser, "owner@example.test");
        await ImportApi.OnboardAsync(browser);

        var batchId = await ImportApi.UploadAsync(browser, AllFamilies().Build());
        var records = await ImportApi.RecordsAsync(browser, batchId);
        Assert.Equal(11, records.Length);
        Assert.Empty(await ImportApi.ReconciliationAsync(browser, batchId));
        await ImportApi.ApproveAllAsync(browser, batchId);
        var result = await ImportApi.ConfirmAsync(browser, batchId);

        Assert.Equal("Confirmed", result.GetProperty("state").GetString());
        Assert.Equal(11, result.GetProperty("created").GetInt32());
        Assert.Equal(0, result.GetProperty("reused").GetInt32());
        await using var db = api.OpenMaintenance();
        Assert.Equal(["Ana", "Bruno"], await db.Persons.OrderBy(x => x.Name).Select(x => x.Name).ToArrayAsync());
        Assert.Equal(["Hospedagem", "Moradia"], await db.Categorys.OrderBy(x => x.Name).Select(x => x.Name).ToArrayAsync());
        var bank = await db.Institutions.SingleAsync();
        Assert.Equal("Banco Azul", bank.Name);
        var account = await db.BankAccounts.SingleAsync();
        Assert.Equal(("0001", "12345-6", "BRL", 500m, bank.Id), (account.Agency, account.Number, account.Currency, account.OverdraftLimit, account.InstitutionId));
        var position = await db.AccountPositions.SingleAsync();
        Assert.Equal((new DateOnly(2026, 1, 31), (decimal?)1200.50m), (position.PositionDate, position.Balance));
        var card = await db.CreditCards.SingleAsync();
        Assert.Equal(("Cartão Azul", 10, 3, (decimal?)5000m, bank.Id), (card.Name, card.DueDay!.Value, card.ClosingDay!.Value, card.CreditLimit, card.InstitutionId));
        Assert.Equal("Visa", await db.CardBrands.Where(x => x.Id == card.BrandId).Select(x => x.Name).SingleAsync());

        var notebook = await db.Obligations.SingleAsync(x => x.Description == "Notebook");
        Assert.Equal(("Installment", (DateOnly?)new DateOnly(2025, 12, 10), (int?)10, "BRL"), (notebook.Kind, notebook.PurchaseDate, notebook.InstallmentCount, notebook.Currency));
        var notebookTitles = await db.PayableTitles.Where(x => x.ObligationId == notebook.Id).OrderBy(x => x.Period).ToArrayAsync();
        Assert.Equal([new DateOnly(2026, 1, 1), new DateOnly(2026, 2, 1)], notebookTitles.Select(x => x.Period));
        Assert.Equal([1, 2], notebookTitles.Select(x => x.InstallmentNumber!.Value));
        Assert.All(notebookTitles, x => Assert.Equal((300m, card.Id, TitleState.Effective), (x.OriginalAmount, x.CardId!.Value, x.State)));

        var rent = await db.Obligations.SingleAsync(x => x.Description == "Aluguel");
        Assert.Equal("Single", rent.Kind);
        Assert.Null(rent.PurchaseDate);
        Assert.Equal("Moradia", await db.Categorys.Where(x => x.Id == rent.CategoryId).Select(x => x.Name).SingleAsync());
        Assert.Equal(2, await db.PayableTitles.CountAsync(x => x.ObligationId == rent.Id && x.OriginalAmount == 2000m));

        var internet = await db.Obligations.SingleAsync(x => x.Description == "Internet");
        var recurrence = await db.Recurrences.SingleAsync(x => x.ObligationId == internet.Id);
        Assert.Equal((new DateOnly(2026, 1, 5), 5), (recurrence.AnchorDate, recurrence.NominalDay));
        var price = await db.RecurrencePrices.SingleAsync(x => x.RecurrenceId == recurrence.Id);
        Assert.Equal((120m, "BRL", 1), (price.CycleAmount, price.Currency, price.IntervalMonths));
        Assert.Equal(0, await db.PayableTitles.CountAsync(x => x.ObligationId == internet.Id));

        var budget = await db.TravelBudgets.SingleAsync();
        Assert.Equal("Viagem Chile", budget.Name);
        var item = await db.TravelItems.SingleAsync();
        Assert.Equal(("Hotel", "CLP", (decimal?)150000m, budget.Id), (item.Description, item.Currency, item.BaseAmount, item.TravelId));

        var settlements = await db.HistoricalSettlements.OrderBy(x => x.Amount).ToArrayAsync();
        Assert.Equal([300m, 2000m], settlements.Select(x => x.Amount));
        Assert.All(settlements, x => Assert.Null(x.EffectiveDate));
        Assert.Equal(0, await db.Payments.CountAsync());
        Assert.Equal(4, await db.PlanningEntrys.CountAsync());
        Assert.Equal(11, await db.ImportLinks.CountAsync(x => x.ImportBatchId == batchId));
        Assert.Contains(await db.AuditRecords.Select(x => x.Action).ToArrayAsync(), x => x == "importacao.confirmada");
    }

    private static async Task<Guid> SeedRentTitleAsync(HttpClient browser)
    {
        var obligation = await browser.PostAsJsonAsync("/api/v1/obrigacoes", new { description = "Aluguel", kind = "Single", currency = "BRL" });
        obligation.EnsureSuccessStatusCode();
        var obligationId = (await obligation.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var title = await browser.PostAsJsonAsync("/api/v1/titulos",
            new { obligationId, period = "2026-01-01", occurrenceKey = "manual-aluguel-jan", originalAmount = "1800.00", state = "Effective" });
        title.EnsureSuccessStatusCode();
        return (await title.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    [Theory]
    [InlineData("Linked", 1800.00, false)]
    [InlineData("LinkedWithChanges", 2000.00, true)]
    public async Task ExistingEntityChangesOnlyAfterExplicitApproval(string decision, double expectedAmount, bool responsibleSet)
    {
        await using var api = await TestApi.CreateAsync();
        using var browser = api.Browser();
        await TestApi.RegisterAndLoginAsync(browser, "owner@example.test");
        await ImportApi.OnboardAsync(browser);
        var titleId = await SeedRentTitleAsync(browser);

        var batchId = await ImportApi.UploadAsync(browser,
            new ImportWorkbook().Annual("2026", ("Aluguel", null, 1, 2000, null, "Bruno", null)).Build());
        var candidate = Assert.Single(await ImportApi.ReconciliationAsync(browser, batchId));
        Assert.Equal("PayableTitle", candidate.GetProperty("targetEntityType").GetString());
        Assert.Equal(titleId, candidate.GetProperty("targetEntityId").GetGuid());
        var differences = candidate.GetProperty("differences").EnumerateArray()
            .Select(x => (x.GetProperty("field").GetString(), x.GetProperty("current").ToString(), x.GetProperty("proposed").GetString()))
            .ToArray();
        Assert.Contains(("Valor", "1800.00", "2000.00"), differences);
        Assert.Contains(differences, x => x.Item1 == "Responsável" && x.Item3 == "Bruno");

        await ImportApi.ApproveAllAsync(browser, batchId);
        var refused = await ImportApi.ConfirmRawAsync(browser, batchId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.NotEqual("Failed", (await ImportApi.BatchAsync(browser, batchId)).GetProperty("state").GetString());
        await using (var db = api.OpenMaintenance())
            Assert.Equal(1800m, (await db.PayableTitles.SingleAsync()).OriginalAmount);

        await ImportApi.DecideReconciliationAsync(browser, batchId, candidate, decision);
        var result = await ImportApi.ConfirmAsync(browser, batchId);

        Assert.Equal((0, 1), (result.GetProperty("created").GetInt32(), result.GetProperty("reused").GetInt32()));
        await using var verify = api.OpenMaintenance();
        var title = await verify.PayableTitles.SingleAsync();
        Assert.Equal(titleId, title.Id);
        Assert.Equal((decimal)expectedAmount, title.OriginalAmount);
        Assert.Equal(responsibleSet, title.ResponsibleId is not null);
        Assert.Equal(1, await verify.Obligations.CountAsync());
        Assert.Equal(responsibleSet ? 1 : 0, await verify.Persons.CountAsync());
        Assert.Equal(titleId, (await verify.ImportLinks.SingleAsync(x => x.ImportBatchId == batchId)).EntityId);
    }

    [Fact]
    public async Task RejectingTheExistingCandidateCreatesASeparateObligation()
    {
        await using var api = await TestApi.CreateAsync();
        using var browser = api.Browser();
        await TestApi.RegisterAndLoginAsync(browser, "owner@example.test");
        await ImportApi.OnboardAsync(browser);
        var titleId = await SeedRentTitleAsync(browser);

        var batchId = await ImportApi.UploadAsync(browser,
            new ImportWorkbook().Annual("2026", ("Aluguel", null, 1, 2000, null, null, null)).Build());
        await ImportApi.ApproveAllAsync(browser, batchId);
        await ImportApi.DecideReconciliationAsync(browser, batchId, Assert.Single(await ImportApi.ReconciliationAsync(browser, batchId)), "Rejected");
        var result = await ImportApi.ConfirmAsync(browser, batchId);

        Assert.Equal(1, result.GetProperty("created").GetInt32());
        await using var db = api.OpenMaintenance();
        Assert.Equal(2, await db.Obligations.CountAsync(x => x.Description == "Aluguel"));
        Assert.Equal(1800m, (await db.PayableTitles.SingleAsync(x => x.Id == titleId)).OriginalAmount);
    }

    [Fact]
    public async Task ReimportReusesProvenLinksAndAsksOnlyAboutChangedOccurrences()
    {
        await using var api = await TestApi.CreateAsync();
        using var browser = api.Browser();
        await TestApi.RegisterAndLoginAsync(browser, "owner@example.test");
        await ImportApi.OnboardAsync(browser);
        var first = await ImportApi.UploadAsync(browser, new ImportWorkbook().Annual("2026",
            ("Aluguel", null, 1, 2000, null, null, null),
            ("Luz", null, 1, 150, null, null, null)).Build());
        await ImportApi.ApproveAllAsync(browser, first);
        await ImportApi.ConfirmAsync(browser, first);

        // Same facts in another order, with the rent amount changed.
        var second = await ImportApi.UploadAsync(browser, new ImportWorkbook().Annual("2026",
            ("Luz", null, 1, 150, null, null, null),
            ("Aluguel", null, 1, 2100, null, null, null)).Build());
        Assert.NotEqual(first, second);
        var candidate = Assert.Single(await ImportApi.ReconciliationAsync(browser, second));
        Assert.Equal(1m, candidate.GetProperty("confidence").GetDecimal());
        Assert.Contains(candidate.GetProperty("differences").EnumerateArray(),
            x => x.GetProperty("field").GetString() == "Valor" && x.GetProperty("proposed").GetString() == "2100.00");
        await ImportApi.ApproveAllAsync(browser, second);
        await ImportApi.DecideReconciliationAsync(browser, second, candidate, "Linked");
        var result = await ImportApi.ConfirmAsync(browser, second);

        Assert.Equal((0, 2), (result.GetProperty("created").GetInt32(), result.GetProperty("reused").GetInt32()));
        await using var db = api.OpenMaintenance();
        Assert.Equal(2, await db.Obligations.CountAsync());
        Assert.Equal(2, await db.PayableTitles.CountAsync());
        Assert.Equal(2000m, (await db.PayableTitles.Join(db.Obligations.Where(o => o.Description == "Aluguel"), t => t.ObligationId, o => o.Id, (t, o) => t).SingleAsync()).OriginalAmount);
    }

    [Fact]
    public async Task FailureWhileApplyingRollsBackEveryFinancialChange()
    {
        await using var api = await TestApi.CreateAsync();
        using var browser = api.Browser();
        await TestApi.RegisterAndLoginAsync(browser, "owner@example.test");
        await ImportApi.OnboardAsync(browser);
        var batchId = await ImportApi.UploadAsync(browser, new ImportWorkbook()
            .Sheet("Pessoas", Row((1, "Nome"), (2, "Descrição")), Row((1, "Ana"), (2, "Titular")))
            .Installments("Parcelas 2026", "Notebook", "2025-12-10", "Cartão inexistente", 10, (1, 1, 300, null, "Ana", null))
            .Build());
        await ImportApi.ApproveAllAsync(browser, batchId);

        var response = await ImportApi.ConfirmRawAsync(browser, batchId);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var detail = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString();
        Assert.Contains("Parcelas 2026, linha 2", detail);
        Assert.Contains("cartão", detail, StringComparison.OrdinalIgnoreCase);
        await using var db = api.OpenMaintenance();
        Assert.Equal(0, await db.Persons.CountAsync());
        Assert.Equal(0, await db.Obligations.CountAsync());
        Assert.Equal(0, await db.PayableTitles.CountAsync());
        Assert.Equal(0, await db.ImportLinks.CountAsync());
        Assert.NotEqual(ImportState.Confirmed, (await db.ImportBatches.SingleAsync()).State);
    }
}
