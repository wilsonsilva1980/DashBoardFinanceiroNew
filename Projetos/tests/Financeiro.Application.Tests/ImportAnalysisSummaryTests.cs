using Financeiro.Application.Importacao;
using Financeiro.Domain.Entities;

namespace Financeiro.Application.Tests;

public sealed class ImportAnalysisSummaryTests
{
    [Fact]
    public void CountsEligibleRowsByHighestSeverity()
    {
        ImportSourceRecord[] records =
        [
            Record(ImportRecordClass.Header, ImportIssueSeverity.Info),
            Record(ImportRecordClass.Total, ImportIssueSeverity.Error),
            Record(ImportRecordClass.Record, ImportIssueSeverity.Error),
            Record(ImportRecordClass.Record, ImportIssueSeverity.Error),
            Record(ImportRecordClass.Record, ImportIssueSeverity.Warning),
            Record(ImportRecordClass.Record, ImportIssueSeverity.Info)
        ];

        var summary = ImportAnalysisSummary.From(records);

        Assert.Equal(new ImportAnalysisSummary(6, 4, 2, 1, 1), summary);
    }

    [Fact]
    public void CountsAreNotTruncatedByTheIssueBudget()
    {
        // Regressão: as estatísticas eram calculadas sobre as 200 primeiras issues e podiam mostrar 0 erros.
        var records = Enumerable.Range(0, 300).Select(_ => Record(ImportRecordClass.Record, ImportIssueSeverity.Warning))
            .Concat(Enumerable.Range(0, 250).Select(_ => Record(ImportRecordClass.Record, ImportIssueSeverity.Error)));

        var result = ImportAnalysisSummary.From(records).ToResult(Guid.NewGuid(), ImportState.AwaitingReview);

        Assert.Equal(250, result.ErrorCount);
        Assert.Equal(300, result.WarningCount);
        Assert.Equal(0, result.InfoCount);
        Assert.Equal(550, result.EligibleRows);
    }

    private static ImportSourceRecord Record(ImportRecordClass classification, ImportIssueSeverity severity) =>
        new() { Classification = classification, Severity = severity };
}
