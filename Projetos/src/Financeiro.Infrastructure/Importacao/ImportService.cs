using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Financeiro.Application.Access;
using Financeiro.Application.Catalogs;
using Financeiro.Application.Importacao;
using Financeiro.Domain.Entities;
using Financeiro.Infrastructure.Access;
using Financeiro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using Financeiro.Domain;

namespace Financeiro.Infrastructure.Importacao;

public sealed class ImportService(
    FinanceiroDbContext db,
    FinancialScope scope,
    IRequestActor actor,
    PermissionEvaluator permissions,
    ISpreadsheetReader reader,
    IAuditWriter auditWriter,
    ImportEntityMapper mapper) : IImportService
{
    private const string ParserVersion = "2026.11.2";

    public async Task<PageResult<ImportBatchEntry>> ListBatchesAsync(
        int page = 1,
        int pageSize = 25,
        CancellationToken cancellationToken = default)
    {
        await DemandViewAsync(cancellationToken);
        if (page < 1 || pageSize is < 1 or > 100)
            throw new ImportValidationException("Paginação de importação inválida.");
        var query = db.ImportBatches.AsNoTracking().OrderByDescending(x => x.CreatedAt);
        var total = await query.CountAsync(cancellationToken);
        var batches = await query.Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(cancellationToken);
        return new(batches.Select(batch => new ImportBatchEntry(
            batch.Id,
            batch.OriginalFileName,
            batch.SizeBytes,
            batch.ParserVersion,
            batch.State,
            batch.StatisticsJson,
            batch.Version,
            batch.CreatedAt)).ToArray(), total, page, pageSize);
    }

    // The scope query filter hides batches of other spaces; report them as not found instead of empty lists.
    private async Task EnsureBatchAsync(Guid batchId, CancellationToken cancellationToken)
    {
        if (!await db.ImportBatches.AnyAsync(x => x.Id == batchId, cancellationToken))
            throw new CatalogNotFoundException();
    }

    public async Task<ImportBatchEntry> GetAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        await DemandViewAsync(cancellationToken);
        var batch = await db.ImportBatches.AsNoTracking().SingleOrDefaultAsync(x => x.Id == batchId, cancellationToken)
            ?? throw new CatalogNotFoundException();
        return new(batch.Id, batch.OriginalFileName, batch.SizeBytes, batch.ParserVersion, batch.State,
            batch.StatisticsJson, batch.Version, batch.CreatedAt);
    }

    public async Task<IReadOnlyList<ImportReconciliationEntry>> ListReconciliationAsync(
        Guid batchId,
        CancellationToken cancellationToken = default)
    {
        await DemandViewAsync(cancellationToken);
        await EnsureBatchAsync(batchId, cancellationToken);
        var candidates = await db.ImportReconciliationCandidates.AsNoTracking()
            .Where(x => x.ImportBatchId == batchId)
            .Join(db.ImportSourceRecords.AsNoTracking(), c => c.SourceRecordId, r => r.Id, (c, r) => new { Candidate = c, r.Decision })
            .Where(x => x.Decision == ImportDecision.Pending || x.Decision == ImportDecision.Approved)
            .Select(x => x.Candidate)
            .OrderBy(x => x.SourceRecordId).ThenBy(x => x.CandidateRecordId).ThenBy(x => x.Id)
            .ToArrayAsync(cancellationToken);
        return candidates.Select(Reconciliation).ToArray();
    }

    private static ImportReconciliationEntry Reconciliation(ImportReconciliationCandidate x) =>
        new(x.Id, x.SourceRecordId, x.CandidateRecordId, x.MatchKind, x.Confidence, x.Reason, x.Decision.ToString(),
            x.Version, x.TargetEntityType, x.TargetEntityId, ImportEntityMapper.Differences(x));

    public async Task<ImportReconciliationEntry> DecideReconciliationAsync(
        Guid batchId,
        Guid candidateId,
        ImportReconciliationDecisionInput input,
        CancellationToken cancellationToken = default)
    {
        await DemandAsync(cancellationToken);
        if (!Enum.TryParse<ImportReconciliationDecision>(input.Decision, true, out var decision) ||
            decision is ImportReconciliationDecision.Pending)
            throw new ImportValidationException("A decisão de reconciliação é inválida.");
        var candidate = await db.ImportReconciliationCandidates.SingleOrDefaultAsync(
            x => x.Id == candidateId && x.ImportBatchId == batchId, cancellationToken)
            ?? throw new CatalogNotFoundException();
        if (candidate.Version != input.Version)
            throw new RequestConflictException("O vínculo foi alterado. Recarregue a reconciliação.");
        if (decision == ImportReconciliationDecision.LinkedWithChanges && candidate.TargetEntityId is null)
            throw new ImportValidationException("Somente vínculos com cadastros existentes aceitam aplicar alterações.");
        var state = await db.ImportBatches.AsNoTracking().Where(x => x.Id == batchId).Select(x => x.State).SingleAsync(cancellationToken);
        if (state is ImportState.Confirmed or ImportState.Cancelled)
            throw new ImportRuleException("O lote não aceita alterações após seu encerramento.");
        candidate.Decision = decision;
        await db.SaveChangesAsync(cancellationToken);
        auditWriter.Record("importacao.reconciliacao", "ImportReconciliationCandidate", candidate.Id, new
        {
            batchId,
            decision = decision.ToString()
        });
        return Reconciliation(candidate);
    }

    public async Task<ImportAnalysisResult> AnalyzeAsync(
        Stream workbook,
        string fileName,
        string? contentType,
        CancellationToken cancellationToken = default)
    {
        await DemandAsync(cancellationToken);
        var options = new SpreadsheetOptions();
        await using var validated = await SpreadsheetInputValidator.ValidateAsync(
            workbook,
            fileName,
            contentType,
            options,
            cancellationToken);
        var hash = Convert.ToHexString(SHA256.HashData(validated));
        validated.Position = 0;
        var existing = await db.ImportBatches
            .Where(x => x.ContentHash == hash && x.State != ImportState.Cancelled)
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is not null)
            return await ResultAsync(existing.Id, existing.State, cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var batch = new ImportBatch
        {
            TenantId = scope.TenantId!.Value,
            SpaceId = scope.SpaceId!.Value,
            OriginalFileName = Path.GetFileName(fileName).Trim(),
            ContentHash = hash,
            SizeBytes = validated.Length,
            ParserVersion = ParserVersion,
            State = ImportState.Received,
            CreatedBy = actor.UserId
        };
        db.ImportBatches.Add(batch);

        try
        {
            validated.Position = 0;
            var sheets = await reader.ReadAsync(validated, cancellationToken);
            var parsedRows = sheets.SelectMany(SpreadsheetRowAnalyzer.Analyze).ToArray();
            var issues = parsedRows.SelectMany(SpreadsheetIssueDetector.Detect).ToArray();
            var duplicateIssues = SpreadsheetIssueDetector.DetectDuplicates(parsedRows);
            var duplicateIssueByRow = SpreadsheetIssueDetector.DetectDuplicatesByRow(parsedRows);
            issues = issues.Concat(duplicateIssues).Take(options.MaxIssues).ToArray();
            var rawRows = sheets
                .SelectMany(sheet => sheet.Rows.Select(row => (Key: (sheet.Name, row.RowNumber), Row: row)))
                .ToDictionary(entry => entry.Key, entry => entry.Row);

            var spaceCurrency = await mapper.SpaceCurrencyAsync(cancellationToken);
            var sourceRecords = new List<ImportSourceRecord>();
            var sourceIssues = new List<ImportIssue>();
            var annotations = new List<ImportAnnotation>();
            foreach (var parsed in parsedRows)
            {
                if (!rawRows.TryGetValue((parsed.SheetName, parsed.RowNumber), out var row)) continue;
                var rowIssues = SpreadsheetIssueDetector.Detect(parsed).ToList();
                if (duplicateIssueByRow.TryGetValue(parsed, out var duplicateIssue))
                    rowIssues.Add(duplicateIssue);
                if (parsed.Classification == ImportRecordClass.Record)
                    rowIssues.AddRange(ApplyIssues(parsed.SourceType, parsed.SheetName,
                        parsed.OriginalValues ?? parsed.Values, parsed.DerivedValues, spaceCurrency, rowIssues));
                var severity = rowIssues.Count == 0 ? ImportIssueSeverity.Info : rowIssues.Max(x => x.Severity);
                var firstIssue = rowIssues.FirstOrDefault();
                var source = new ImportSourceRecord
                {
                    TenantId = batch.TenantId,
                    SpaceId = batch.SpaceId,
                    ImportBatchId = batch.Id,
                    SheetName = parsed.SheetName,
                    NormalizedSheetName = SpreadsheetTextNormalizer.Normalize(parsed.SheetName),
                    SourceType = parsed.SourceType,
                    RowNumber = parsed.RowNumber,
                    StartColumn = parsed.StartColumn,
                    Month = parsed.Month,
                    CellReference = parsed.CellReference,
                    OccurrenceKey = parsed.OccurrenceKey.Length == 0
                        ? $"{parsed.SheetName}:{parsed.RowNumber}:{parsed.CellReference}"
                        : parsed.OccurrenceKey,
                    Classification = parsed.Classification,
                    RawContentJson = JsonSerializer.Serialize(new { values = parsed.Values, cells = row.Cells }),
                    OriginalValuesJson = JsonSerializer.Serialize(parsed.OriginalValues ?? parsed.Values),
                    DerivedValuesJson = JsonSerializer.Serialize(parsed.DerivedValues),
                    IssueCode = firstIssue?.Code,
                    IssueMessage = firstIssue?.Message,
                    Severity = severity,
                    Decision = ImportDecision.Pending
                };
                sourceRecords.Add(source);
                foreach (var issue in rowIssues)
                    sourceIssues.Add(new ImportIssue
                    {
                        TenantId = batch.TenantId,
                        SpaceId = batch.SpaceId,
                        CreatedBy = actor.UserId,
                        ImportBatchId = batch.Id,
                        ImportSourceRecordId = source.Id,
                        Code = issue.Code,
                        Message = issue.Message,
                        Severity = issue.Severity
                    });
                foreach (var cell in row.Cells.Where(cell => cell.CommentText is not null))
                    annotations.Add(new ImportAnnotation
                    {
                        TenantId = batch.TenantId,
                        SpaceId = batch.SpaceId,
                        ImportBatchId = batch.Id,
                        SheetName = parsed.SheetName,
                        CellReference = cell.Address,
                        SourceAuthor = cell.CommentAuthor,
                        Text = cell.CommentText!
                    });
            }

            batch.State = issues.Length == 0 ? ImportState.Analyzed : ImportState.AwaitingReview;
            batch.StatisticsJson = JsonSerializer.Serialize(new
            {
                totalRows = parsedRows.Length,
                eligibleRows = parsedRows.Count(x => x.Classification == ImportRecordClass.Record),
                errors = issues.Count(x => x.Severity == ImportIssueSeverity.Error),
                warnings = issues.Count(x => x.Severity == ImportIssueSeverity.Warning),
                info = issues.Count(x => x.Severity == ImportIssueSeverity.Info)
            });
            db.ImportSourceRecords.AddRange(sourceRecords);
            db.ImportIssues.AddRange(sourceIssues);
            db.ImportAnnotations.AddRange(annotations);
            db.ImportReconciliationCandidates.AddRange(BuildReconciliationCandidates(batch, sourceRecords));
            await db.SaveChangesAsync(cancellationToken);
            await mapper.RefreshCandidatesAsync(batch, sourceRecords, cancellationToken);
            // Counts only: no file name, cell values or row content in the audit trail.
            auditWriter.Record("importacao.analisada", "ImportBatch", batch.Id, new
            {
                totalRows = parsedRows.Length,
                eligibleRows = parsedRows.Count(x => x.Classification == ImportRecordClass.Record),
                errors = issues.Count(x => x.Severity == ImportIssueSeverity.Error),
                state = batch.State.ToString()
            });
            await db.SaveChangesAsync(cancellationToken);
            return new(
                batch.Id,
                batch.State,
                parsedRows.Length,
                parsedRows.Count(x => x.Classification == ImportRecordClass.Record),
                issues.Count(x => x.Severity == ImportIssueSeverity.Error),
                issues.Count(x => x.Severity == ImportIssueSeverity.Warning),
                issues.Count(x => x.Severity == ImportIssueSeverity.Info));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            batch.State = ImportState.Failed;
            batch.FailureReason = exception.Message[..Math.Min(exception.Message.Length, 1000)];
            await db.SaveChangesAsync(cancellationToken);
            throw;
        }
    }

    public async Task<PageResult<ImportRowEntry>> ListRowsAsync(
        Guid batchId,
        ImportRowFilter filter,
        CancellationToken cancellationToken = default)
    {
        await DemandViewAsync(cancellationToken);
        await EnsureBatchAsync(batchId, cancellationToken);
        var offset = filter.Offset();
        var query = db.ImportSourceRecords.AsNoTracking().Where(x => x.ImportBatchId == batchId);
        if (!string.IsNullOrWhiteSpace(filter.SheetName))
            query = query.Where(x => x.SheetName == filter.SheetName);
        if (filter.Severity.HasValue)
            query = query.Where(x => x.Severity == filter.Severity.Value);
        if (filter.Decision.HasValue)
            query = query.Where(x => x.Decision == filter.Decision.Value);
        var total = await query.CountAsync(cancellationToken);
        var rows = await query.OrderBy(x => x.SheetName).ThenBy(x => x.RowNumber).ThenBy(x => x.Id)
            .Skip(offset).Take(filter.PageSize).ToArrayAsync(cancellationToken);
        var entries = new List<ImportRowEntry>(rows.Length);
        foreach (var row in rows)
            entries.Add(await ToEntryAsync(row, cancellationToken));
        return new(entries, total, filter.Page, filter.PageSize);
    }

    public async Task<ImportPendingSummary> PendingAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        await DemandViewAsync(cancellationToken);
        await EnsureBatchAsync(batchId, cancellationToken);
        var rows = await db.ImportSourceRecords.AsNoTracking()
            .Where(x => x.ImportBatchId == batchId && x.Classification == ImportRecordClass.Record)
            .ToArrayAsync(cancellationToken);
        return new(
            rows.Count(x => x.Severity == ImportIssueSeverity.Error && x.Decision == ImportDecision.Approved),
            rows.Count(x => x.Severity == ImportIssueSeverity.Warning),
            rows.Count(x => x.Decision == ImportDecision.Pending));
    }

    public async Task<byte[]> ExportCsvAsync(
        Guid batchId,
        ImportRowFilter filter,
        CancellationToken cancellationToken = default)
    {
        await DemandViewAsync(cancellationToken);
        await EnsureBatchAsync(batchId, cancellationToken);
        var query = db.ImportSourceRecords.AsNoTracking().Where(x => x.ImportBatchId == batchId);
        if (!string.IsNullOrWhiteSpace(filter.SheetName))
            query = query.Where(x => x.SheetName == filter.SheetName);
        if (filter.Severity.HasValue)
            query = query.Where(x => x.Severity == filter.Severity.Value);
        if (filter.Decision.HasValue)
            query = query.Where(x => x.Decision == filter.Decision.Value);
        var rows = await query.OrderBy(x => x.SheetName).ThenBy(x => x.RowNumber).ThenBy(x => x.Id).ToArrayAsync(cancellationToken);
        var csv = new StringBuilder("aba;linha;celula;tipo;classificacao;valores_derivados;codigo_issue;mensagem_issue;severidade;decisao;versao\n");
        foreach (var row in rows)
        {
            csv.AppendJoin(';',
                Csv(row.SheetName),
                row.RowNumber,
                Csv(row.CellReference),
                Csv(row.SourceType.ToString()),
                Csv(row.Classification.ToString()),
                Csv(row.DerivedValuesJson),
                Csv(row.IssueCode),
                Csv(row.IssueMessage),
                Csv(row.Severity.ToString()),
                Csv(row.Decision.ToString()),
                row.Version);
            csv.Append('\n');
        }

        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    public async Task<ImportRowEntry> DecideAsync(
        Guid batchId,
        Guid rowId,
        ImportDecisionInput input,
        CancellationToken cancellationToken = default)
    {
        await DemandAsync(cancellationToken);
        if (input.Decision is not (ImportDecision.Approved or ImportDecision.Rejected or ImportDecision.Ignored))
            throw new ImportValidationException("A decisão de importação é inválida.");
        var batch = await db.ImportBatches.SingleOrDefaultAsync(x => x.Id == batchId, cancellationToken)
            ?? throw new CatalogNotFoundException();
        if (batch.State is ImportState.Confirmed or ImportState.Cancelled)
            throw new ImportRuleException("O lote não aceita alterações após seu encerramento.");
        var row = await db.ImportSourceRecords.SingleOrDefaultAsync(
            x => x.Id == rowId && x.ImportBatchId == batchId,
            cancellationToken) ?? throw new CatalogNotFoundException();
        if (row.Version != input.Version)
            throw new RequestConflictException("O registro foi alterado. Recarregue a prévia antes de decidir.");
        row.Decision = input.Decision;
        row.DecidedBy = actor.UserId;
        row.DecidedAt = DateTimeOffset.UtcNow;
        auditWriter.Record("importacao.decisao", "ImportSourceRecord", row.Id, new
        {
            batchId,
            decision = input.Decision.ToString(),
            row.SheetName,
            row.RowNumber
        });
        await db.SaveChangesAsync(cancellationToken);
        return await ToEntryAsync(row, cancellationToken);
    }

    public async Task<IReadOnlyList<ImportRowEntry>> DecideBatchAsync(
        Guid batchId,
        ImportBatchDecisionInput input,
        CancellationToken cancellationToken = default)
    {
        await DemandAsync(cancellationToken);
        if (input.Items.Count == 0 || input.Items.Select(x => x.RowId).Distinct().Count() != input.Items.Count)
            throw new ImportValidationException("Selecione ao menos um registro distinto.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var batch = await db.ImportBatches.SingleOrDefaultAsync(x => x.Id == batchId, cancellationToken)
            ?? throw new CatalogNotFoundException();
        if (batch.State is ImportState.Confirmed or ImportState.Cancelled)
            throw new ImportRuleException("O lote não aceita alterações após seu encerramento.");
        var ids = input.Items.Select(x => x.RowId).ToArray();
        var rows = await db.ImportSourceRecords
            .Where(x => x.ImportBatchId == batchId && ids.Contains(x.Id))
            .ToArrayAsync(cancellationToken);
        if (rows.Length != input.Items.Count)
            throw new CatalogNotFoundException();
        foreach (var item in input.Items)
        {
            var row = rows.Single(x => x.Id == item.RowId);
            if (row.Version != item.Version)
                throw new RequestConflictException("Um dos registros foi alterado. Recarregue a prévia antes de decidir.");
            if (item.Decision is not (ImportDecision.Approved or ImportDecision.Rejected or ImportDecision.Ignored))
                throw new ImportValidationException("A decisão de importação é inválida.");
            row.Decision = item.Decision;
            row.DecidedBy = actor.UserId;
            row.DecidedAt = DateTimeOffset.UtcNow;
        }
        auditWriter.Record("importacao.decisao_lote", "ImportBatch", batchId, new { count = rows.Length });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        // One DbContext cannot run queries concurrently: build the entries sequentially.
        var entries = new List<ImportRowEntry>(rows.Length);
        foreach (var row in rows)
            entries.Add(await ToEntryAsync(row, cancellationToken));
        return entries;
    }

    public async Task<ImportRowEntry> CorrectAsync(
        Guid batchId,
        Guid rowId,
        ImportCorrectionInput input,
        CancellationToken cancellationToken = default)
    {
        await DemandAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(input.FieldName) || string.IsNullOrWhiteSpace(input.Reason))
            throw new ImportValidationException("Informe o campo e o motivo da correção.");
        var batch = await db.ImportBatches.SingleOrDefaultAsync(x => x.Id == batchId, cancellationToken)
            ?? throw new CatalogNotFoundException();
        var row = await db.ImportSourceRecords.SingleOrDefaultAsync(
            x => x.Id == rowId && x.ImportBatchId == batchId, cancellationToken)
            ?? throw new CatalogNotFoundException();
        if (row.Version != input.Version)
            throw new RequestConflictException("O registro foi alterado. Recarregue a prévia antes de corrigir.");
        if (batch.State == ImportState.Confirmed)
        {
            var link = await db.ImportLinks.AsNoTracking().SingleOrDefaultAsync(x =>
                x.ImportBatchId == batchId && x.SourceRecordId == rowId &&
                x.EntityType == "PayableTitle" && x.Role == "effective", cancellationToken);
            if (link is null)
                throw new ImportRuleException("O registro confirmado não possui vínculo financeiro corrigível.");
            var title = await db.PayableTitles.SingleAsync(x => x.Id == link.EntityId, cancellationToken);
            switch (input.FieldName.Trim().ToLowerInvariant())
            {
                case "valor":
                case "valororiginal":
                case "originalamount":
                    title.OriginalAmount = ImportOccurrenceReader.ParseDecimal(input.ValueJson) ??
                        throw new ImportValidationException("O valor corrigido é inválido.");
                    break;
                default:
                    throw new ImportValidationException("Após a confirmação, somente o valor do título pode ser corrigido.");
            }
            auditWriter.Record("importacao.correcao_pos_confirmacao", "PayableTitle", title.Id, new
            {
                batchId,
                sourceRecordId = rowId,
                input.FieldName,
                input.ValueJson,
                input.Reason
            });
            await db.SaveChangesAsync(cancellationToken);
            return await ToEntryAsync(row, cancellationToken);
        }
        if (batch.State == ImportState.Cancelled)
            throw new ImportRuleException("O lote não aceita correções após seu encerramento.");
        var derived = JsonSerializer.Deserialize<Dictionary<string, string?>>(row.DerivedValuesJson)
            ?? new Dictionary<string, string?>(StringComparer.Ordinal);
        derived[input.FieldName] = input.ValueJson;
        db.ImportCorrections.Add(new ImportCorrection
        {
            TenantId = batch.TenantId,
            SpaceId = batch.SpaceId,
            CreatedBy = actor.UserId,
            ImportBatchId = batch.Id,
            ImportSourceRecordId = row.Id,
            FieldName = input.FieldName,
            OriginalValueJson = row.DerivedValuesJson,
            CorrectedValueJson = input.ValueJson,
            Reason = input.Reason
        });
        row.DerivedValuesJson = JsonSerializer.Serialize(derived);
        row.Decision = ImportDecision.Pending;
        var parsed = new ParsedSpreadsheetRow(
            row.SheetName,
            false,
            row.SourceType,
            row.RowNumber,
            row.StartColumn ?? 1,
            row.CellReference,
            row.Classification,
            JsonSerializer.Deserialize<Dictionary<string, string?>>(row.OriginalValuesJson) ?? [],
            derived,
            row.Month,
            row.OccurrenceKey);
        var detected = SpreadsheetIssueDetector.Detect(parsed);
        var revalidatedIssues = detected
            .Concat(ApplyIssues(row.SourceType, row.SheetName, parsed.Values, derived,
                await mapper.SpaceCurrencyAsync(cancellationToken), detected))
            .ToArray();
        var primaryIssue = revalidatedIssues.FirstOrDefault();
        row.IssueCode = primaryIssue?.Code;
        row.IssueMessage = primaryIssue?.Message;
        row.Severity = primaryIssue?.Severity ?? ImportIssueSeverity.Info;
        await db.ImportIssues.Where(x => x.ImportSourceRecordId == row.Id && !x.Resolved)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Resolved, true)
                .SetProperty(x => x.ResolvedBy, actor.UserId)
                .SetProperty(x => x.ResolvedAt, DateTimeOffset.UtcNow), cancellationToken);
        db.ImportIssues.AddRange(revalidatedIssues.Select(issue => new ImportIssue
        {
            TenantId = batch.TenantId,
            SpaceId = batch.SpaceId,
            CreatedBy = actor.UserId,
            ImportBatchId = batch.Id,
            ImportSourceRecordId = row.Id,
            Code = issue.Code,
            Message = issue.Message,
            Severity = issue.Severity
        }));
        auditWriter.Record("importacao.correcao", "ImportSourceRecord", row.Id, new
        {
            batchId,
            input.FieldName,
            input.Reason
        });
        await db.SaveChangesAsync(cancellationToken);
        await mapper.RefreshCandidatesAsync(batch, [row], cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return await ToEntryAsync(row, cancellationToken);
    }

    public async Task<ImportConfirmationResult> ConfirmAsync(
        Guid batchId,
        long version,
        CancellationToken cancellationToken = default)
    {
        await DemandAsync(cancellationToken);
        // Existing entities may have changed since the analysis: refresh the candidates first, so that any new
        // divergence is persisted as a pending decision instead of being lost with a rolled-back confirmation.
        var openBatch = await db.ImportBatches.SingleOrDefaultAsync(x => x.Id == batchId, cancellationToken)
            ?? throw new CatalogNotFoundException();
        if (openBatch.State is not (ImportState.Confirmed or ImportState.Cancelled))
        {
            var approvedRows = await db.ImportSourceRecords
                .Where(x => x.ImportBatchId == batchId && x.Classification == ImportRecordClass.Record &&
                    x.Decision == ImportDecision.Approved)
                .ToArrayAsync(cancellationToken);
            await mapper.RefreshCandidatesAsync(openBatch, approvedRows, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        db.ChangeTracker.Clear();

        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var batch = await db.ImportBatches.SingleOrDefaultAsync(x => x.Id == batchId, cancellationToken)
                    ?? throw new CatalogNotFoundException();
                if (batch.Version != version)
                    throw new RequestConflictException("O lote foi alterado. Recarregue antes de confirmar.");
                if (batch.State is ImportState.Confirmed or ImportState.Cancelled)
                    throw new ImportRuleException("O lote não aceita confirmação neste estado.");

                var eligible = await db.ImportSourceRecords
                    .Where(x => x.ImportBatchId == batchId && x.Classification == ImportRecordClass.Record)
                    .ToArrayAsync(cancellationToken);
                if (eligible.Any(x => x.Decision == ImportDecision.Pending))
                    throw new ImportRuleException("Resolva todos os registros elegíveis antes de confirmar.");
                if (eligible.Any(x => x.Severity == ImportIssueSeverity.Error && x.Decision == ImportDecision.Approved))
                    throw new ImportRuleException("Corrija ou rejeite os registros com erro antes de confirmar.");
                var approvedIds = eligible.Where(x => x.Decision == ImportDecision.Approved).Select(x => x.Id).ToArray();
                if (await db.ImportReconciliationCandidates.AnyAsync(
                    x => x.ImportBatchId == batchId && x.Decision == ImportReconciliationDecision.Pending &&
                         approvedIds.Contains(x.SourceRecordId),
                    cancellationToken))
                    throw new ImportRuleException("Resolva os vínculos de reconciliação antes de confirmar.");

                // Catalog rows first (people, accounts, cards), then installments, which prevail over annual rows.
                var rows = eligible
                    .Where(x => x.Decision == ImportDecision.Approved)
                    .OrderBy(x => x.SourceType switch
                    {
                        ImportSourceType.Catalog => 0,
                        ImportSourceType.Installments => 1,
                        ImportSourceType.Annual => 3,
                        _ => 2
                    })
                    .ThenBy(x => x.SheetName, StringComparer.Ordinal).ThenBy(x => x.RowNumber).ThenBy(x => x.Month)
                    .ThenBy(x => x.Id)
                    .ToArray();
                var state = new ImportApplyState(await mapper.SpaceCurrencyAsync(cancellationToken));
                var created = 0;
                var reused = 0;
                foreach (var row in rows)
                {
                    var outcome = await mapper.ApplyAsync(batch, row, state, cancellationToken);
                    created += outcome.Created;
                    reused += outcome.Reused;
                }

                var rejected = eligible.Count(x => x.Decision is ImportDecision.Rejected or ImportDecision.Ignored);
                batch.State = ImportState.Confirmed;
                batch.ConfirmedBy = actor.UserId;
                batch.ConfirmedAt = DateTimeOffset.UtcNow;
                var byCurrency = eligible
                    .Select(row => new
                    {
                        Currency = ImportEntityMapper.Read(row).ResolveCurrency(state.SpaceCurrency) ?? "UNK",
                        row.Decision
                    })
                    .GroupBy(item => item.Currency, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        group => group.Key,
                        group => new
                        {
                            approved = group.Count(item => item.Decision == ImportDecision.Approved),
                            rejected = group.Count(item => item.Decision is ImportDecision.Rejected or ImportDecision.Ignored)
                        },
                        StringComparer.OrdinalIgnoreCase);
                batch.StatisticsJson = JsonSerializer.Serialize(new
                {
                    confirmed = true,
                    created,
                    reused,
                    rejected,
                    failed = 0,
                    byCurrency
                });
                auditWriter.Record("importacao.confirmada", "ImportBatch", batch.Id, new
                {
                    created,
                    reused,
                    rejected,
                    failed = 0,
                    approvedRows = rows.Length
                });
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new ImportConfirmationResult(batch.Id, batch.State, created, reused, rejected, 0);
            });
        }
        // A refused confirmation (pending review, conflict, located rule) keeps the batch open for review;
        // only unexpected failures mark it as failed. Either way the transaction rolled back every change.
        catch (Exception exception) when (exception is not (OperationCanceledException or ImportRuleException or
            ImportValidationException or RequestConflictException or AccessDeniedException or CatalogNotFoundException))
        {
            db.ChangeTracker.Clear();
            var failedBatch = await db.ImportBatches.SingleOrDefaultAsync(x => x.Id == batchId, cancellationToken);
            if (failedBatch is not null && failedBatch.State is not ImportState.Confirmed and not ImportState.Cancelled)
            {
                failedBatch.State = ImportState.Failed;
                failedBatch.FailureReason = exception.Message[..Math.Min(exception.Message.Length, 1000)];
                await db.SaveChangesAsync(cancellationToken);
            }
            throw;
        }
    }

    public async Task CancelAsync(Guid batchId, long version, CancellationToken cancellationToken = default)
    {
        await DemandAsync(cancellationToken);
        var batch = await db.ImportBatches.SingleOrDefaultAsync(x => x.Id == batchId, cancellationToken)
            ?? throw new CatalogNotFoundException();
        if (batch.Version != version)
            throw new RequestConflictException("O lote foi alterado. Recarregue antes de cancelar.");
        if (batch.State is ImportState.Confirmed or ImportState.Cancelled)
            throw new ImportRuleException("O lote não aceita cancelamento neste estado.");
        batch.State = ImportState.Cancelled;
        auditWriter.Record("importacao.cancelada", "ImportBatch", batch.Id, new { batchId });
        await db.SaveChangesAsync(cancellationToken);
    }

    private static IEnumerable<SpreadsheetIssue> ApplyIssues(
        ImportSourceType sourceType,
        string sheetName,
        IReadOnlyDictionary<string, string?> values,
        IReadOnlyDictionary<string, string?> derived,
        string spaceCurrency,
        IEnumerable<SpreadsheetIssue> alreadyDetected)
    {
        var codes = alreadyDetected.Select(x => x.Code).ToHashSet(StringComparer.Ordinal);
        return ImportOccurrenceReader.Validate(
                ImportOccurrenceReader.Read(sourceType, sheetName, values, derived), spaceCurrency)
            .Where(issue => codes.Add(issue.Code));
    }

    private async Task DemandAsync(CancellationToken cancellationToken)
    {
        if (!scope.IsAuthorized || actor.UserId is null ||
            !await permissions.HasAsync("importacoes.executar", cancellationToken))
            throw new AccessDeniedException("Permissão de importação necessária no espaço ativo.");
    }

    private async Task DemandViewAsync(CancellationToken cancellationToken)
    {
        if (!scope.IsAuthorized || actor.UserId is null ||
            !await permissions.HasAsync("importacoes.visualizar", cancellationToken))
            throw new AccessDeniedException("Permissão de visualização de importações necessária no espaço ativo.");
    }

    private static string Csv(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty :
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static IReadOnlyList<ImportReconciliationCandidate> BuildReconciliationCandidates(
        ImportBatch batch,
        IReadOnlyList<ImportSourceRecord> records)
    {
        var parsed = records
            .Where(record => record.Classification == ImportRecordClass.Record &&
                record.Month.HasValue &&
                record.SourceType is ImportSourceType.Annual or ImportSourceType.Installments)
            .Select(record =>
            {
                var values = JsonSerializer.Deserialize<Dictionary<string, string?>>(record.OriginalValuesJson) ?? [];
                var description = values.FirstOrDefault(pair =>
                    pair.Key is "divida" or "descricao" or "nome" or "titulo").Value;
                return (record, Key: $"{SpreadsheetTextNormalizer.Normalize(description)}:{record.Month}");
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Key))
            .ToArray();
        var candidates = new List<ImportReconciliationCandidate>();
        foreach (var group in parsed.GroupBy(item => item.Key, StringComparer.Ordinal))
        {
            var annual = group.Where(item => item.record.SourceType == ImportSourceType.Annual).ToArray();
            var installments = group.Where(item => item.record.SourceType == ImportSourceType.Installments).ToArray();
            foreach (var source in annual)
            {
                foreach (var candidate in installments)
                {
                    candidates.Add(new ImportReconciliationCandidate
                    {
                        TenantId = batch.TenantId,
                        SpaceId = batch.SpaceId,
                        CreatedBy = batch.CreatedBy,
                        ImportBatchId = batch.Id,
                        SourceRecordId = source.record.Id,
                        CandidateRecordId = candidate.record.Id,
                        MatchKind = "annual-installment",
                        Confidence = .85m,
                        Reason = "Descrição e competência coincidem; parcelas prevalecem no valor e número.",
                        Decision = ImportReconciliationDecision.Pending
                    });
                }
            }
        }
        return candidates;
    }

    private async Task<ImportAnalysisResult> ResultAsync(Guid batchId, ImportState state, CancellationToken cancellationToken)
    {
        var batch = await db.ImportBatches.AsNoTracking().SingleAsync(x => x.Id == batchId, cancellationToken);
        var records = await db.ImportSourceRecords.AsNoTracking().Where(x => x.ImportBatchId == batchId).ToArrayAsync(cancellationToken);
        return new(
            batch.Id,
            state,
            records.Length,
            records.Count(x => x.Classification == ImportRecordClass.Record),
            records.Count(x => x.Severity == ImportIssueSeverity.Error),
            records.Count(x => x.Severity == ImportIssueSeverity.Warning),
            records.Count(x => x.Severity == ImportIssueSeverity.Info));
    }

    private async Task<ImportRowEntry> ToEntryAsync(
        ImportSourceRecord row,
        CancellationToken cancellationToken)
    {
        var issues = await db.ImportIssues.AsNoTracking()
            .Where(x => x.ImportSourceRecordId == row.Id)
            .OrderBy(x => x.Severity).ThenBy(x => x.CreatedAt)
            .Select(x => new ImportIssueEntry(x.Id, x.Code, x.Message, x.Severity, x.Resolved))
            .ToArrayAsync(cancellationToken);
        return new(
            row.Id,
            row.SheetName,
            row.RowNumber,
            row.CellReference,
            row.SourceType,
            row.Classification,
            row.Month,
            row.OccurrenceKey,
            row.OriginalValuesJson,
            row.DerivedValuesJson,
            row.IssueCode,
            row.IssueMessage,
            row.Severity,
            row.Decision,
            row.Version,
            issues);
    }
}
