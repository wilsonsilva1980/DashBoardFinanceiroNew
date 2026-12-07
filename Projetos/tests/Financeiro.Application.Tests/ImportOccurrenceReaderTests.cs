using Financeiro.Application.Importacao;
using Financeiro.Domain.Entities;

namespace Financeiro.Application.Tests;

public class ImportOccurrenceReaderTests
{
    private static Dictionary<string, string?> Values(params (string Key, string? Value)[] pairs) =>
        pairs.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);

    [Theory]
    [InlineData(ImportSourceType.Annual, "2026", ImportFamily.Obligation)]
    [InlineData(ImportSourceType.Installments, "Controle Pagamentos - 2026", ImportFamily.Obligation)]
    [InlineData(ImportSourceType.Recurrence, "Serviços", ImportFamily.Recurrence)]
    [InlineData(ImportSourceType.Travel, "Viagem Chile", ImportFamily.Travel)]
    [InlineData(ImportSourceType.Catalog, "Cartões", ImportFamily.Card)]
    [InlineData(ImportSourceType.Catalog, "Contas bancárias", ImportFamily.Account)]
    [InlineData(ImportSourceType.Catalog, "Pessoas", ImportFamily.Person)]
    [InlineData(ImportSourceType.Catalog, "Categorias", ImportFamily.Category)]
    [InlineData(ImportSourceType.Catalog, "Cadastro", ImportFamily.Unknown)]
    public void FamilyFollowsSheetNature(ImportSourceType sourceType, string sheet, ImportFamily expected) =>
        Assert.Equal(expected, ImportOccurrenceReader.Read(sourceType, sheet, Values(("nome", "x")), Values()).Family);

    [Fact]
    public void CorrectionWinsEvenWhenItClearsTheOriginalValue()
    {
        var occurrence = ImportOccurrenceReader.Read(ImportSourceType.Catalog, "Contas",
            Values(("banco", "Banco A"), ("saldo", "10.00"), ("moeda", "BRL")),
            Values(("saldo", ""), ("moeda", "USD")));

        Assert.Null(occurrence.Balance);
        Assert.Equal("USD", occurrence.ResolveCurrency("BRL"));
    }

    [Fact]
    public void CompetenceIsNeverUsedAsPurchaseDate()
    {
        var occurrence = ImportOccurrenceReader.Read(ImportSourceType.Installments, "Parcelas 2026",
            Values(("divida", "Notebook"), ("valorparcela", "100.00")),
            Values(("competencia", "2026-03-01"), ("numero_parcela", "2")));

        Assert.Equal(new DateOnly(2026, 3, 1), occurrence.Period);
        Assert.Null(occurrence.PurchaseDate);
        Assert.Equal(2, occurrence.InstallmentNumber);
        Assert.Equal(100.00m, occurrence.Amount);
    }

    [Fact]
    public void MissingCurrencyColumnUsesTheSpaceCurrencyButUnknownTextDoesNot()
    {
        var withoutColumn = ImportOccurrenceReader.Read(ImportSourceType.Annual, "2026", Values(("divida", "Luz")), Values());
        var unknown = ImportOccurrenceReader.Read(ImportSourceType.Annual, "2026", Values(("divida", "Luz"), ("moeda", "moeda X")), Values());

        Assert.Equal("BRL", withoutColumn.ResolveCurrency("BRL"));
        Assert.Null(unknown.ResolveCurrency("BRL"));
        Assert.Contains(ImportOccurrenceReader.Validate(unknown, "BRL"), x => x.Code == "aplicacao_moeda_desconhecida");
    }

    [Fact]
    public void ObligationNeedsCompetenceAndAmountBeforeApproval()
    {
        var occurrence = ImportOccurrenceReader.Read(ImportSourceType.Annual, "Anual", Values(("divida", "Luz")), Values());

        var codes = ImportOccurrenceReader.Validate(occurrence, "BRL").Select(x => x.Code).ToArray();

        Assert.Contains("aplicacao_sem_competencia", codes);
        Assert.Contains("aplicacao_sem_valor", codes);
        Assert.All(ImportOccurrenceReader.Validate(occurrence, "BRL"), x => Assert.Equal(ImportIssueSeverity.Error, x.Severity));
    }

    [Fact]
    public void AccountBalanceWithoutDateAndMissingLimitAreBlocking()
    {
        var occurrence = ImportOccurrenceReader.Read(ImportSourceType.Catalog, "Contas",
            Values(("nome", "Corrente"), ("banco", "Banco A"), ("saldo", "50.00")), Values());

        var codes = ImportOccurrenceReader.Validate(occurrence, "BRL").Select(x => x.Code).ToArray();

        Assert.Contains("posicao_sem_data", codes);
        Assert.Contains("aplicacao_sem_limite", codes);
    }

    [Fact]
    public void PaidMarkerRequiresAProvenAmount()
    {
        var paid = ImportOccurrenceReader.Read(ImportSourceType.Annual, "2026",
            Values(("divida", "Luz"), ("status", "Pago")), Values(("competencia", "2026-01-01")));

        Assert.True(paid.IsPaidMarker);
        Assert.Contains(ImportOccurrenceReader.Validate(paid, "BRL"), x => x.Code == "pagamento_sem_valor");
    }

    [Fact]
    public void IdentityKeyIgnoresRowPositionAndFitsTheLinkColumn()
    {
        var first = ImportOccurrenceReader.Read(ImportSourceType.Annual, "2026",
            Values(("divida", new string('x', 300))), Values(("competencia", "2026-01-01")));
        var moved = ImportOccurrenceReader.Read(ImportSourceType.Annual, "2026",
            Values(("divida", new string('x', 300))), Values(("competencia", "2026-01-01")));

        Assert.Equal(first.IdentityKey, moved.IdentityKey);
        Assert.True(first.IdentityKey.Length <= 100);
    }

    [Theory]
    [InlineData("1234.56", 1234.56)]
    [InlineData("1.234,56", 1234.56)]
    [InlineData("R$ 10,50", 10.50)]
    public void AmountsAcceptInvariantAndBrazilianFormats(string text, double expected) =>
        Assert.Equal((decimal)expected, ImportOccurrenceReader.ParseDecimal(text));
}
