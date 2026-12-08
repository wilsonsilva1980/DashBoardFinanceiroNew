using Financeiro.Domain.Entities;

namespace Financeiro.Application.Importacao;

/// <summary>
/// Batch analysis counts. Severity counts are eligible rows by their highest issue severity
/// (Info = no issue), the same meaning as the review severity filter, and are never truncated.
/// </summary>
public sealed record ImportAnalysisSummary(
    int TotalRows,
    int EligibleRows,
    int ErrorRows,
    int WarningRows,
    int InfoRows)
{
    public static ImportAnalysisSummary From(IEnumerable<ImportSourceRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        int total = 0, eligible = 0, errors = 0, warnings = 0, info = 0;
        foreach (var record in records)
        {
            total++;
            if (record.Classification != ImportRecordClass.Record) continue;
            eligible++;
            switch (record.Severity)
            {
                case ImportIssueSeverity.Error: errors++; break;
                case ImportIssueSeverity.Warning: warnings++; break;
                default: info++; break;
            }
        }

        return new(total, eligible, errors, warnings, info);
    }

    public ImportAnalysisResult ToResult(Guid batchId, ImportState state) =>
        new(batchId, state, TotalRows, EligibleRows, ErrorRows, WarningRows, InfoRows);
}
