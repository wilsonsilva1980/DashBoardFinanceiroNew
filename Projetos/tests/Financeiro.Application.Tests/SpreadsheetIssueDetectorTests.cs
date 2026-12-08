using Financeiro.Application.Importacao;
using Financeiro.Domain.Entities;

namespace Financeiro.Application.Tests;

public sealed class SpreadsheetIssueDetectorTests
{
    [Fact]
    public void DuplicateIssuesAttachOnlyToRowsOfTheirOwnGroup()
    {
        var aluguelA = Row(2, "Aluguel", "2026-01", "1500.00");
        var aluguelB = Row(3, "Aluguel", "2026-01", "1500.00");
        var luzA = Row(4, "Luz", "2026-01", "200.00");
        var luzB = Row(5, "Luz", "2026-01", "200.00");
        var luzC = Row(6, "Luz", "2026-01", "200.00");
        var internet = Row(7, "Internet", "2026-01", "100.00");
        ParsedSpreadsheetRow[] rows = [aluguelA, aluguelB, luzA, luzB, luzC, internet];

        var byRow = SpreadsheetIssueDetector.DetectDuplicatesByRow(rows);

        Assert.Equal(5, byRow.Count);
        Assert.False(byRow.ContainsKey(internet));
        Assert.Equal("A ocorrência aparece 2 vezes na origem.", byRow[aluguelA].Message);
        Assert.Equal("A ocorrência aparece 2 vezes na origem.", byRow[aluguelB].Message);
        Assert.All([luzA, luzB, luzC], row => Assert.Equal("A ocorrência aparece 3 vezes na origem.", byRow[row].Message));
        Assert.All(byRow.Values, issue => Assert.Equal("registro_duplicado", issue.Code));
        Assert.Equal(2, SpreadsheetIssueDetector.DetectDuplicates(rows).Count);
    }

    [Fact]
    public void ManyDuplicateGroupsKeepOneIssuePerRow()
    {
        // Regressão: cada linha recebia as issues de duplicidade de todos os grupos (linhas × grupos).
        var rows = Enumerable.Range(0, 1_000)
            .Select(index => Row(index + 2, $"Dívida {index / 2}", "2026-01", "10.00"))
            .ToArray();

        var byRow = SpreadsheetIssueDetector.DetectDuplicatesByRow(rows);

        Assert.Equal(500, SpreadsheetIssueDetector.DetectDuplicates(rows).Count);
        Assert.Equal(rows.Length, byRow.Count);
    }

    [Fact]
    public void NonRecordRowsAreNotReportedAsDuplicates()
    {
        var header = Row(1, "Aluguel", "2026-01", "1500.00") with { Classification = ImportRecordClass.Header };
        var record = Row(2, "Aluguel", "2026-01", "1500.00");

        Assert.Empty(SpreadsheetIssueDetector.DetectDuplicatesByRow([header, record]));
    }

    private static ParsedSpreadsheetRow Row(int rowNumber, string divida, string competencia, string valor) =>
        new(
            "2026",
            false,
            ImportSourceType.Annual,
            rowNumber,
            1,
            $"A{rowNumber}",
            ImportRecordClass.Record,
            new Dictionary<string, string?> { ["divida"] = divida },
            new Dictionary<string, string?> { ["competencia"] = competencia, ["valor_original"] = valor });
}
