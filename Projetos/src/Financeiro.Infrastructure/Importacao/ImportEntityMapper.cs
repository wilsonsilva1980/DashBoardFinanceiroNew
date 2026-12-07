using System.Globalization;
using System.Text.Json;
using Financeiro.Application.Access;
using Financeiro.Application.Accounts;
using Financeiro.Application.Catalogs;
using Financeiro.Application.Importacao;
using Financeiro.Application.Obligations;
using Financeiro.Application.Payments;
using Financeiro.Application.Recurrences;
using Financeiro.Application.Travel;
using Financeiro.Domain.Entities;
using Financeiro.Infrastructure.Access;
using Financeiro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Financeiro.Infrastructure.Importacao;

/// <summary>Existing entity an occurrence may represent, with the differences the spreadsheet proposes.</summary>
public sealed record ImportEntityMatch(
    string EntityType,
    Guid EntityId,
    long Version,
    bool Proven,
    IReadOnlyList<ImportDifference> Differences)
{
    /// <summary>Only a link proven by a previous import with identical data is reused without asking.</summary>
    public bool NeedsDecision => !Proven || Differences.Count > 0;
}

public sealed record ImportApplyOutcome(int Created, int Reused);

/// <summary>Per-confirmation memory of entities created earlier in the same batch.</summary>
public sealed class ImportApplyState(string spaceCurrency)
{
    public string SpaceCurrency { get; } = spaceCurrency;
    public Dictionary<string, Guid> Obligations { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Guid> TravelBudgets { get; } = new(StringComparer.Ordinal);
    public HashSet<Guid> CreatedIds { get; } = [];
}

/// <summary>
/// Maps staged occurrences to the financial use cases. Existing entities are only reused or changed after an
/// explicit reconciliation decision; nothing is overwritten because a description happens to match.
/// </summary>
public sealed class ImportEntityMapper(
    FinanceiroDbContext db,
    FinancialScope scope,
    IRequestActor actor,
    ICatalogService catalogs,
    IObligationService obligations,
    IRecurrenceService recurrences,
    ITravelService travel,
    IAccountPositionService positions,
    IHistoricalSettlementService settlements)
{
    public const string ExistingEntityKind = "existing-entity";
    private const string SettlementJustification =
        "Marcador de pagamento importado; data e meio de pagamento permanecem desconhecidos.";

    private static readonly JsonSerializerOptions DifferenceJson = new(JsonSerializerDefaults.Web);

    public async Task<string> SpaceCurrencyAsync(CancellationToken cancellationToken) =>
        await db.FinancialSpaces.AsNoTracking()
            .Where(x => x.Id == scope.SpaceId)
            .Select(x => x.Currency)
            .SingleAsync(cancellationToken);

    public static ImportOccurrence Read(ImportSourceRecord row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var values = JsonSerializer.Deserialize<Dictionary<string, string?>>(row.OriginalValuesJson) ?? [];
        var derived = JsonSerializer.Deserialize<Dictionary<string, string?>>(row.DerivedValuesJson) ?? [];
        return ImportOccurrenceReader.Read(row.SourceType, row.SheetName, values, derived);
    }

    public static IReadOnlyList<ImportDifference> Differences(ImportReconciliationCandidate candidate) =>
        candidate.DifferencesJson is null
            ? []
            : JsonSerializer.Deserialize<List<ImportDifference>>(candidate.DifferencesJson, DifferenceJson) ?? [];

    /// <summary>
    /// Recomputes the existing-entity candidates of the given rows. A decision is kept only while the target,
    /// its version and the proposed differences are unchanged; otherwise the candidate returns to pending.
    /// </summary>
    public async Task RefreshCandidatesAsync(
        ImportBatch batch,
        IReadOnlyCollection<ImportSourceRecord> rows,
        CancellationToken cancellationToken)
    {
        var spaceCurrency = await SpaceCurrencyAsync(cancellationToken);
        var rowIds = rows.Select(x => x.Id).ToArray();
        var existing = await db.ImportReconciliationCandidates
            .Where(x => x.ImportBatchId == batch.Id && x.TargetEntityId != null && rowIds.Contains(x.SourceRecordId))
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            var current = existing.Where(x => x.SourceRecordId == row.Id).ToArray();
            ImportEntityMatch? match = null;
            if (row.Classification == ImportRecordClass.Record &&
                row.Decision is ImportDecision.Pending or ImportDecision.Approved)
                match = await MatchAsync(Read(row), spaceCurrency, null, cancellationToken);
            if (match is not { NeedsDecision: true })
            {
                db.ImportReconciliationCandidates.RemoveRange(current);
                continue;
            }

            var differences = JsonSerializer.Serialize(match.Differences, DifferenceJson);
            var kept = current.FirstOrDefault(x =>
                x.TargetEntityType == match.EntityType && x.TargetEntityId == match.EntityId &&
                x.TargetEntityVersion == match.Version && x.DifferencesJson == differences);
            db.ImportReconciliationCandidates.RemoveRange(current.Where(x => x != kept));
            if (kept is not null) continue;
            db.ImportReconciliationCandidates.Add(new ImportReconciliationCandidate
            {
                TenantId = batch.TenantId,
                SpaceId = batch.SpaceId,
                CreatedBy = actor.UserId,
                ImportBatchId = batch.Id,
                SourceRecordId = row.Id,
                TargetEntityType = match.EntityType,
                TargetEntityId = match.EntityId,
                TargetEntityVersion = match.Version,
                DifferencesJson = differences,
                MatchKind = ExistingEntityKind,
                Confidence = match.Proven ? 1m : .7m,
                Reason = Reason(match),
                Decision = ImportReconciliationDecision.Pending
            });
        }
    }

    /// <summary>Applies one approved occurrence through the financial use cases.</summary>
    public async Task<ImportApplyOutcome> ApplyAsync(
        ImportBatch batch,
        ImportSourceRecord row,
        ImportApplyState state,
        CancellationToken cancellationToken)
    {
        var occurrence = Read(row);
        var problem = ImportOccurrenceReader.Validate(occurrence, state.SpaceCurrency).FirstOrDefault();
        if (problem is not null) throw Located(row, problem.Message);
        try
        {
            var candidate = await db.ImportReconciliationCandidates.AsNoTracking()
                .SingleOrDefaultAsync(x => x.ImportBatchId == batch.Id && x.SourceRecordId == row.Id &&
                    x.TargetEntityId != null, cancellationToken);
            var match = await MatchAsync(occurrence, state.SpaceCurrency, state, cancellationToken);
            var decision = Decide(row, candidate, match);
            return occurrence.Family switch
            {
                ImportFamily.Person => await ApplyNamedAsync(batch, row, NamedCatalogKind.People, occurrence, state, match, decision, cancellationToken),
                ImportFamily.Category => await ApplyNamedAsync(batch, row, NamedCatalogKind.Categories, occurrence, state, match, decision, cancellationToken),
                ImportFamily.Account => await ApplyAccountAsync(batch, row, occurrence, state, match, decision, cancellationToken),
                ImportFamily.Card => await ApplyCardAsync(batch, row, occurrence, state, match, decision, cancellationToken),
                ImportFamily.Travel => await ApplyTravelAsync(batch, row, occurrence, state, match, decision, cancellationToken),
                ImportFamily.Recurrence => await ApplyRecurrenceAsync(batch, row, occurrence, state, match, decision, cancellationToken),
                ImportFamily.Obligation => await ApplyObligationAsync(batch, row, occurrence, state, match, decision, cancellationToken),
                _ => throw Located(row, "O layout desta aba não corresponde a um cadastro reconhecido.")
            };
        }
        catch (CatalogValidationException exception)
        {
            throw Located(row, exception.Message);
        }
        catch (CatalogNameConflictException)
        {
            throw Located(row, "Já existe um cadastro com este nome.");
        }
        catch (CatalogNotFoundException)
        {
            throw Located(row, "Um cadastro relacionado não está mais disponível no espaço ativo.");
        }
        catch (RequestConflictException)
        {
            throw new RequestConflictException(
                $"{row.SheetName}, linha {row.RowNumber}: um cadastro relacionado foi alterado. Revise a reconciliação e confirme novamente.");
        }
    }

    private static ImportReconciliationDecision? Decide(
        ImportSourceRecord row,
        ImportReconciliationCandidate? candidate,
        ImportEntityMatch? match)
    {
        if (candidate is null)
        {
            if (match is { NeedsDecision: true })
                throw new RequestConflictException(
                    $"{row.SheetName}, linha {row.RowNumber}: surgiu um cadastro correspondente após a análise. Revise a reconciliação e confirme novamente.");
            return match is null ? null : ImportReconciliationDecision.Linked;
        }

        if (candidate.Decision == ImportReconciliationDecision.Pending)
            throw new ImportRuleException($"{row.SheetName}, linha {row.RowNumber}: resolva a reconciliação antes de confirmar.");
        if (candidate.Decision == ImportReconciliationDecision.Rejected)
            return ImportReconciliationDecision.Rejected;
        if (match is null || match.EntityId != candidate.TargetEntityId ||
            (candidate.Decision == ImportReconciliationDecision.LinkedWithChanges && match.Version != candidate.TargetEntityVersion))
            throw new RequestConflictException(
                $"{row.SheetName}, linha {row.RowNumber}: o cadastro vinculado foi alterado após a revisão. Revise a reconciliação e confirme novamente.");
        return candidate.Decision;
    }

    private async Task<ImportEntityMatch?> MatchAsync(
        ImportOccurrence occurrence,
        string spaceCurrency,
        ImportApplyState? state,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(occurrence.Description)) return null;
        var match = occurrence.Family switch
        {
            ImportFamily.Obligation => await MatchObligationAsync(occurrence, spaceCurrency, cancellationToken),
            ImportFamily.Recurrence => await MatchRecurrenceAsync(occurrence, spaceCurrency, cancellationToken),
            ImportFamily.Travel => await MatchTravelAsync(occurrence, cancellationToken),
            ImportFamily.Account => await MatchAccountAsync(occurrence, spaceCurrency, cancellationToken),
            ImportFamily.Card => await MatchCardAsync(occurrence, cancellationToken),
            ImportFamily.Person => await MatchNamedAsync<Person>("Person", occurrence.Description, cancellationToken),
            ImportFamily.Category => await MatchNamedAsync<Category>("Category", occurrence.Description, cancellationToken),
            _ => null
        };
        // Entities created earlier in this confirmation belong to the batch itself: reuse them without a decision.
        return match is not null && state is not null && state.CreatedIds.Contains(match.EntityId)
            ? match with { Proven = true, Differences = [] }
            : match;
    }

    private async Task<ImportEntityMatch?> MatchObligationAsync(
        ImportOccurrence occurrence,
        string spaceCurrency,
        CancellationToken cancellationToken)
    {
        var currency = occurrence.ResolveCurrency(spaceCurrency);
        if (currency is null) return null;
        var provenTitleId = await ProvenTitleAsync(occurrence.IdentityKey, cancellationToken);
        PayableTitle? title = provenTitleId is null
            ? null
            : await db.PayableTitles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == provenTitleId, cancellationToken);
        var obligation = title is null
            ? await FindObligationAsync(occurrence.Description!, currency, Kind(occurrence), cancellationToken)
            : await db.Obligations.AsNoTracking().SingleAsync(x => x.Id == title.ObligationId, cancellationToken);
        if (obligation is null) return null;
        if (title is null && occurrence.Period is DateOnly period)
            title = await db.PayableTitles.AsNoTracking()
                .Where(x => x.ObligationId == obligation.Id && x.Period == period &&
                    x.InstallmentNumber == occurrence.InstallmentNumber)
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
                .FirstOrDefaultAsync(cancellationToken);

        var differences = new List<ImportDifference>();
        // Each occurrence carries its own responsible: compare it on the title when there is one.
        await ObligationDifferencesAsync(obligation, occurrence, differences, cancellationToken, compareResponsible: title is null);
        if (title is null)
            return new("Obligation", obligation.Id, obligation.Version, false, differences);
        await TitleDifferencesAsync(title, occurrence, differences, cancellationToken);
        return new("PayableTitle", title.Id, title.Version, provenTitleId == title.Id, differences);
    }

    private async Task<ImportEntityMatch?> MatchRecurrenceAsync(
        ImportOccurrence occurrence,
        string spaceCurrency,
        CancellationToken cancellationToken)
    {
        var currency = occurrence.ResolveCurrency(spaceCurrency);
        if (currency is null) return null;
        var obligation = await FindObligationAsync(occurrence.Description!, currency, "Single", cancellationToken);
        if (obligation is null) return null;
        var differences = new List<ImportDifference>();
        await ObligationDifferencesAsync(obligation, occurrence, differences, cancellationToken);
        if (occurrence.Amount is decimal amount)
        {
            var price = await db.Recurrences.AsNoTracking()
                .Where(x => x.ObligationId == obligation.Id)
                .Join(db.RecurrencePrices.AsNoTracking(), r => r.Id, p => p.RecurrenceId, (r, p) => p)
                .OrderByDescending(x => x.StartDate).ThenByDescending(x => x.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (price?.CycleAmount != amount)
                differences.Add(new("Recorrência", "Valor do ciclo", Money(price?.CycleAmount), Money(amount)));
        }
        var proven = await db.Recurrences.AsNoTracking().Where(x => x.ObligationId == obligation.Id)
            .AnyAsync(r => ConfirmedLinks().Any(l => l.EntityType == "Recurrence" && l.EntityId == r.Id), cancellationToken);
        return new("Obligation", obligation.Id, obligation.Version, proven, differences);
    }

    /// <summary>Links written by confirmed batches: an entity they reference came from a previous import.</summary>
    private IQueryable<ImportLink> ConfirmedLinks() =>
        db.ImportLinks.AsNoTracking().Where(l => db.ImportBatches.Any(b => b.Id == l.ImportBatchId && b.State == ImportState.Confirmed));

    private Task<bool> ImportedAsync(string entityType, Guid entityId, CancellationToken cancellationToken) =>
        ConfirmedLinks().AnyAsync(l => l.EntityType == entityType && l.EntityId == entityId, cancellationToken);

    private async Task<ImportEntityMatch?> MatchTravelAsync(ImportOccurrence occurrence, CancellationToken cancellationToken)
    {
        var description = occurrence.Description!;
        var item = await db.TravelItems.AsNoTracking()
            .Join(db.TravelBudgets.AsNoTracking(), i => i.TravelId, b => b.Id, (i, b) => new { Item = i, Budget = b })
            .Where(x => x.Item.Description.ToUpper() == description.ToUpper())
            .OrderBy(x => x.Item.CreatedAt).ThenBy(x => x.Item.Id)
            .Select(x => x.Item)
            .FirstOrDefaultAsync(cancellationToken);
        if (item is null) return null;
        var differences = new List<ImportDifference>();
        var currency = ImportOccurrenceReader.NormalizeCurrency(occurrence.CurrencyText);
        if (currency is not null && item.Currency != currency)
            differences.Add(new("Item de viagem", "Moeda", item.Currency, currency));
        if (occurrence.Amount is decimal amount && item.BaseAmount != amount)
            differences.Add(new("Item de viagem", "Valor", Money(item.BaseAmount), Money(amount)));
        await NameDifferenceAsync<Category>("Item de viagem", "Categoria", item.CategoryId, occurrence.Category, differences, cancellationToken);
        await NameDifferenceAsync<Person>("Item de viagem", "Responsável", item.ResponsibleId, occurrence.Responsible, differences, cancellationToken);
        return new("TravelItem", item.Id, item.Version, await ImportedAsync("TravelItem", item.Id, cancellationToken), differences);
    }

    private async Task<ImportEntityMatch?> MatchAccountAsync(
        ImportOccurrence occurrence,
        string spaceCurrency,
        CancellationToken cancellationToken)
    {
        if (occurrence.Institution is null) return null;
        var institution = await FindNamedAsync<Institution>(occurrence.Institution, cancellationToken);
        if (institution is null) return null;
        var account = await db.BankAccounts.AsNoTracking()
            .Where(x => x.InstitutionId == institution.Id && x.Number == occurrence.AccountNumber &&
                x.Agency == occurrence.Agency)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (account is null) return null;
        var differences = new List<ImportDifference>();
        if (occurrence.AccountType is not null && account.Type != occurrence.AccountType)
            differences.Add(new("Conta", "Tipo", account.Type, occurrence.AccountType));
        if (occurrence.CheckDigit is not null && account.CheckDigit != occurrence.CheckDigit)
            differences.Add(new("Conta", "Dígito", account.CheckDigit, occurrence.CheckDigit));
        var currency = occurrence.ResolveCurrency(spaceCurrency);
        if (currency is not null && account.Currency != currency)
            differences.Add(new("Conta", "Moeda", account.Currency, currency));
        if (occurrence.Limit is decimal limit && account.OverdraftLimit != limit)
            differences.Add(new("Conta", "Limite", Money(account.OverdraftLimit), Money(limit)));
        await NameDifferenceAsync<Person>("Conta", "Titular", account.HolderId, occurrence.Responsible, differences, cancellationToken);
        if (occurrence.Balance is decimal balance && occurrence.PositionDate is DateOnly date)
        {
            var position = await db.AccountPositions.AsNoTracking()
                .SingleOrDefaultAsync(x => x.AccountId == account.Id && x.PositionDate == date, cancellationToken);
            if (position is null)
                differences.Add(new("Conta", $"Posição em {date:dd/MM/yyyy}", null, Money(balance)));
            else if (position.Balance != balance)
                differences.Add(new("Conta", $"Posição em {date:dd/MM/yyyy}", Money(position.Balance), Money(balance)));
        }
        return new("BankAccount", account.Id, account.Version, await ImportedAsync("BankAccount", account.Id, cancellationToken), differences);
    }

    private async Task<ImportEntityMatch?> MatchCardAsync(ImportOccurrence occurrence, CancellationToken cancellationToken)
    {
        var name = occurrence.Description!;
        var card = await db.CreditCards.AsNoTracking()
            .Where(x => x.Name.ToUpper() == name.ToUpper())
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (card is null) return null;
        var differences = new List<ImportDifference>();
        await NameDifferenceAsync<Institution>("Cartão", "Instituição", card.InstitutionId, occurrence.Institution, differences, cancellationToken);
        await NameDifferenceAsync<CardBrand>("Cartão", "Bandeira", card.BrandId, occurrence.Brand, differences, cancellationToken);
        await NameDifferenceAsync<Person>("Cartão", "Titular", card.HolderId, occurrence.Responsible, differences, cancellationToken);
        if (occurrence.DueDay is int due && card.DueDay != due)
            differences.Add(new("Cartão", "Dia de vencimento", Day(card.DueDay), Day(due)));
        if (occurrence.ClosingDay is int closing && card.ClosingDay != closing)
            differences.Add(new("Cartão", "Dia de fechamento", Day(card.ClosingDay), Day(closing)));
        if (occurrence.Limit is decimal limit && card.CreditLimit != limit)
            differences.Add(new("Cartão", "Limite", Money(card.CreditLimit), Money(limit)));
        return new("CreditCard", card.Id, card.Version, await ImportedAsync("CreditCard", card.Id, cancellationToken), differences);
    }

    private async Task<ImportEntityMatch?> MatchNamedAsync<T>(string type, string name, CancellationToken cancellationToken)
        where T : ScopedEntity, INamedCatalog
    {
        var entity = await FindNamedAsync<T>(name, cancellationToken);
        // A person or category is identified by its name; reusing it changes nothing.
        return entity is null ? null : new(type, entity.Id, entity.Version, true, []);
    }

    private async Task<ImportApplyOutcome> ApplyNamedAsync(
        ImportBatch batch,
        ImportSourceRecord row,
        NamedCatalogKind kind,
        ImportOccurrence occurrence,
        ImportApplyState state,
        ImportEntityMatch? match,
        ImportReconciliationDecision? decision,
        CancellationToken cancellationToken)
    {
        var entityType = kind == NamedCatalogKind.People ? "Person" : "Category";
        if (match is not null && decision is not ImportReconciliationDecision.Rejected)
        {
            Link(batch, row, entityType, match.EntityId, "linked", row.OccurrenceKey);
            return new(0, 1);
        }
        var created = await catalogs.CreateAsync(kind, new NamedCatalogInput(
            occurrence.Description!, Nature: kind == NamedCatalogKind.Categories ? "Unclassified" : null), cancellationToken);
        state.CreatedIds.Add(created.Id);
        Link(batch, row, entityType, created.Id, "created", row.OccurrenceKey);
        return new(1, 0);
    }

    private async Task<ImportApplyOutcome> ApplyAccountAsync(
        ImportBatch batch,
        ImportSourceRecord row,
        ImportOccurrence occurrence,
        ImportApplyState state,
        ImportEntityMatch? match,
        ImportReconciliationDecision? decision,
        CancellationToken cancellationToken)
    {
        var institutionId = await NamedIdAsync<Institution>(NamedCatalogKind.Institutions, occurrence.Institution, state, cancellationToken);
        var holderId = await NamedIdAsync<Person>(NamedCatalogKind.People, occurrence.Responsible, state, cancellationToken);
        var currency = occurrence.ResolveCurrency(state.SpaceCurrency)!;
        Guid accountId;
        var created = false;
        var changes = true;
        if (match is not null && decision is not ImportReconciliationDecision.Rejected)
        {
            accountId = match.EntityId;
            changes = decision == ImportReconciliationDecision.LinkedWithChanges;
            if (changes)
            {
                var current = await catalogs.AccountAsync(accountId, cancellationToken);
                await catalogs.SaveAccountAsync(accountId, new BankAccountInput(
                    current.InstitutionId,
                    holderId ?? current.HolderId,
                    occurrence.AccountType ?? current.Type,
                    current.Agency,
                    current.Number,
                    occurrence.CheckDigit ?? current.CheckDigit,
                    currency,
                    occurrence.Limit ?? decimal.Parse(current.OverdraftLimit, CultureInfo.InvariantCulture),
                    current.Active,
                    current.Version), cancellationToken);
            }
        }
        else
        {
            var account = await catalogs.SaveAccountAsync(null, new BankAccountInput(
                institutionId!.Value, holderId, occurrence.AccountType, occurrence.Agency, occurrence.AccountNumber,
                occurrence.CheckDigit, currency, occurrence.Limit!.Value), cancellationToken);
            accountId = account.Id;
            state.CreatedIds.Add(accountId);
            created = true;
        }

        if (changes && occurrence.Balance is decimal balance && occurrence.PositionDate is DateOnly date &&
            !await db.AccountPositions.AnyAsync(x => x.AccountId == accountId && x.PositionDate == date, cancellationToken))
            await positions.CreateAsync(new AccountPositionInput(accountId, date, balance, null, null), cancellationToken);
        Link(batch, row, "BankAccount", accountId, created ? "created" : "linked", row.OccurrenceKey);
        return created ? new(1, 0) : new(0, 1);
    }

    private async Task<ImportApplyOutcome> ApplyCardAsync(
        ImportBatch batch,
        ImportSourceRecord row,
        ImportOccurrence occurrence,
        ImportApplyState batchState,
        ImportEntityMatch? match,
        ImportReconciliationDecision? decision,
        CancellationToken cancellationToken)
    {
        var state = batchState;
        var institutionId = await NamedIdAsync<Institution>(NamedCatalogKind.Institutions, occurrence.Institution, state, cancellationToken);
        var brandId = await NamedIdAsync<CardBrand>(NamedCatalogKind.CardBrands, occurrence.Brand, state, cancellationToken);
        var holderId = await NamedIdAsync<Person>(NamedCatalogKind.People, occurrence.Responsible, state, cancellationToken);
        if (match is not null && decision is not ImportReconciliationDecision.Rejected)
        {
            if (decision == ImportReconciliationDecision.LinkedWithChanges)
            {
                var current = await catalogs.CardAsync(match.EntityId, cancellationToken);
                await catalogs.SaveCardAsync(match.EntityId, new CreditCardInput(
                    institutionId ?? current.InstitutionId,
                    brandId ?? current.BrandId,
                    holderId ?? current.HolderId,
                    current.Name,
                    occurrence.DueDay ?? current.DueDay,
                    occurrence.ClosingDay ?? current.ClosingDay,
                    occurrence.Limit ?? ParseMoney(current.CreditLimit),
                    ParseMoney(current.CashLimit),
                    ParseMoney(current.ForeignCashLimit),
                    ParseMoney(current.PixLimit),
                    ParseMoney(current.BillLimit),
                    current.Active,
                    current.Version), cancellationToken);
            }
            Link(batch, row, "CreditCard", match.EntityId, "linked", row.OccurrenceKey);
            return new(0, 1);
        }

        var card = await catalogs.SaveCardAsync(null, new CreditCardInput(
            institutionId!.Value, brandId, holderId, occurrence.Description!, occurrence.DueDay, occurrence.ClosingDay,
            occurrence.Limit, null, null, null, null), cancellationToken);
        batchState.CreatedIds.Add(card.Id);
        Link(batch, row, "CreditCard", card.Id, "created", row.OccurrenceKey);
        return new(1, 0);
    }

    private async Task<ImportApplyOutcome> ApplyTravelAsync(
        ImportBatch batch,
        ImportSourceRecord row,
        ImportOccurrence occurrence,
        ImportApplyState state,
        ImportEntityMatch? match,
        ImportReconciliationDecision? decision,
        CancellationToken cancellationToken)
    {
        var categoryId = await NamedIdAsync<Category>(NamedCatalogKind.Categories, occurrence.Category, state, cancellationToken);
        var responsibleId = await NamedIdAsync<Person>(NamedCatalogKind.People, occurrence.Responsible, state, cancellationToken);
        var currency = ImportOccurrenceReader.NormalizeCurrency(occurrence.CurrencyText);
        var itemState = occurrence.IsForecast ? "Forecast" : "Budget";
        if (match is not null && decision is not ImportReconciliationDecision.Rejected)
        {
            if (decision == ImportReconciliationDecision.LinkedWithChanges)
            {
                var item = await db.TravelItems.AsNoTracking().SingleAsync(x => x.Id == match.EntityId, cancellationToken);
                await travel.SaveItemAsync(item.Id, new TravelItemInput(
                    item.TravelId, item.ObligationId, categoryId ?? item.CategoryId, responsibleId ?? item.ResponsibleId,
                    item.Description, item.State, currency ?? item.Currency, occurrence.Amount ?? item.BaseAmount, item.Fees,
                    item.Version), cancellationToken);
            }
            Link(batch, row, "TravelItem", match.EntityId, occurrence.IsForecast ? "forecast" : "effective", row.OccurrenceKey);
            return new(0, 1);
        }

        var budgetKey = SpreadsheetTextNormalizer.Normalize(row.SheetName);
        if (!state.TravelBudgets.TryGetValue(budgetKey, out var budgetId))
        {
            var existingBudget = await db.TravelBudgets.AsNoTracking()
                .Where(x => x.Name.ToUpper() == row.SheetName.ToUpper())
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
                .Select(x => (Guid?)x.Id)
                .FirstOrDefaultAsync(cancellationToken);
            budgetId = existingBudget ??
                (await travel.SaveBudgetAsync(null, new TravelBudgetInput(row.SheetName.Trim(), null, null), cancellationToken)).Id;
            state.TravelBudgets[budgetKey] = budgetId;
        }

        var created = await travel.SaveItemAsync(null, new TravelItemInput(
            budgetId, null, categoryId, responsibleId, occurrence.Description!, itemState, currency, occurrence.Amount, null),
            cancellationToken);
        state.CreatedIds.Add(created.Id);
        Link(batch, row, "TravelItem", created.Id, occurrence.IsForecast ? "forecast" : "effective", row.OccurrenceKey);
        return new(1, 0);
    }

    private async Task<ImportApplyOutcome> ApplyRecurrenceAsync(
        ImportBatch batch,
        ImportSourceRecord row,
        ImportOccurrence occurrence,
        ImportApplyState state,
        ImportEntityMatch? match,
        ImportReconciliationDecision? decision,
        CancellationToken cancellationToken)
    {
        var currency = occurrence.ResolveCurrency(state.SpaceCurrency)!;
        var (obligationId, obligationCreated) = await ObligationAsync(
            occurrence, currency, "Single", state, match, decision, cancellationToken);
        var changes = obligationCreated || decision == ImportReconciliationDecision.LinkedWithChanges;
        var anchor = (occurrence.PurchaseDate ?? occurrence.Period)!.Value;
        var recurrenceId = await db.Recurrences.AsNoTracking()
            .Where(x => x.ObligationId == obligationId)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var recurrenceCreated = recurrenceId is null;
        recurrenceId ??= (await recurrences.SaveAsync(null, new RecurrenceInput(obligationId, anchor, anchor.Day, null), cancellationToken)).Id;
        if ((recurrenceCreated || changes) && occurrence.Amount is decimal amount)
        {
            var latest = await db.RecurrencePrices.AsNoTracking()
                .Where(x => x.RecurrenceId == recurrenceId)
                .OrderByDescending(x => x.StartDate).ThenByDescending(x => x.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (latest?.CycleAmount != amount)
                await recurrences.SavePriceAsync(recurrenceId.Value, new RecurrencePriceInput(
                    recurrenceId.Value, anchor, null, amount, currency, Math.Max(occurrence.IntervalMonths ?? 1, 1)), cancellationToken);
        }
        Link(batch, row, "Recurrence", recurrenceId.Value, recurrenceCreated ? "created" : "linked", occurrence.IdentityKey);
        return recurrenceCreated || obligationCreated ? new(1, 0) : new(0, 1);
    }

    private async Task<ImportApplyOutcome> ApplyObligationAsync(
        ImportBatch batch,
        ImportSourceRecord row,
        ImportOccurrence occurrence,
        ImportApplyState state,
        ImportEntityMatch? match,
        ImportReconciliationDecision? decision,
        CancellationToken cancellationToken)
    {
        if (row.SourceType == ImportSourceType.Annual &&
            await ComplementInstallmentAsync(batch, row, occurrence, state, cancellationToken))
            return new(0, 1);

        var currency = occurrence.ResolveCurrency(state.SpaceCurrency)!;
        var role = occurrence.IsForecast ? "forecast" : "effective";
        var key = occurrence.IdentityKey;
        PayableTitleEntry title;
        Guid? personId = null;
        var titleCreated = false;
        var withChanges = decision == ImportReconciliationDecision.LinkedWithChanges;
        if (match is { EntityType: "PayableTitle" } && decision is not ImportReconciliationDecision.Rejected)
        {
            // Reusing a title without approved changes must not create or link anything new.
            title = await obligations.GetTitleAsync(match.EntityId, cancellationToken);
            if (withChanges)
            {
                personId = await NamedIdAsync<Person>(NamedCatalogKind.People, occurrence.Responsible, state, cancellationToken);
                var obligationEntry = await obligations.GetAsync(title.ObligationId, cancellationToken);
                await UpdateObligationAsync(obligationEntry, occurrence, state, cancellationToken);
                title = await UpdateTitleAsync(title, occurrence, personId, cancellationToken);
            }
        }
        else
        {
            var (obligationId, _) = await ObligationAsync(
                occurrence, currency, Kind(occurrence), state, match, decision, cancellationToken);
            personId = await NamedIdAsync<Person>(NamedCatalogKind.People, occurrence.Responsible, state, cancellationToken);
            var cardId = await CardIdAsync(row, occurrence.Card, cancellationToken);
            var period = occurrence.Period!.Value;
            title = await obligations.SaveTitleAsync(null, new PayableTitleInput(
                obligationId,
                personId,
                cardId,
                period,
                DueDate(period, occurrence.DueDay),
                occurrence.InstallmentNumber,
                key,
                occurrence.Amount!.Value,
                occurrence.IsForecast ? TitleState.Forecast : TitleState.Effective), cancellationToken);
            state.CreatedIds.Add(title.Id);
            titleCreated = true;
        }

        if ((titleCreated || withChanges) && !occurrence.IsForecast && occurrence.IsPaidMarker &&
            !await db.HistoricalSettlements.AnyAsync(x => x.TitleId == title.Id && x.PreviousReference == key, cancellationToken))
            await settlements.CreateAsync(title.Id, new HistoricalSettlementInput(
                (occurrence.PaidAmount ?? occurrence.Amount)!.Value, null, null, SettlementJustification, key,
                Truncate(occurrence.Status, 100)), cancellationToken);

        if ((titleCreated || withChanges) && personId is Guid person && occurrence.Amount is decimal planned &&
            !await db.PlanningEntrys.AnyAsync(x => x.TitleId == title.Id && x.PersonId == person, cancellationToken))
            await obligations.SavePlanningEntryAsync(title.Id, new PlanningEntryInput(person, planned), cancellationToken);

        Link(batch, row, "PayableTitle", title.Id, role, key);
        row.PrevailingSource = occurrence.IsForecast ? "forecast" : row.SourceType.ToString();
        return titleCreated ? new(1, 0) : new(0, 1);
    }

    /// <summary>An annual row linked to an installment row only complements the installment title.</summary>
    private async Task<bool> ComplementInstallmentAsync(
        ImportBatch batch,
        ImportSourceRecord row,
        ImportOccurrence occurrence,
        ImportApplyState state,
        CancellationToken cancellationToken)
    {
        var linked = await db.ImportReconciliationCandidates.AsNoTracking()
            .Where(x => x.ImportBatchId == batch.Id && x.SourceRecordId == row.Id && x.CandidateRecordId != null &&
                x.Decision == ImportReconciliationDecision.Linked)
            .Select(x => x.CandidateRecordId)
            .SingleOrDefaultAsync(cancellationToken);
        if (linked is null) return false;
        var target = await db.ImportLinks.AsNoTracking()
            .Where(x => x.ImportBatchId == batch.Id && x.SourceRecordId == linked && x.EntityType == "PayableTitle")
            .Select(x => (Guid?)x.EntityId)
            .FirstOrDefaultAsync(cancellationToken);
        if (target is null)
            throw Located(row, "A ocorrência de parcelas vinculada não foi aprovada; revise a reconciliação.");
        var title = await obligations.GetTitleAsync(target.Value, cancellationToken);
        var personId = await NamedIdAsync<Person>(NamedCatalogKind.People, occurrence.Responsible, state, cancellationToken);
        if (title.ResponsibleId is null && personId is not null)
            await obligations.SaveTitleAsync(title.Id, new PayableTitleInput(
                title.ObligationId, personId, title.CardId, title.Period, title.DueDate, title.InstallmentNumber,
                title.OccurrenceKey, decimal.Parse(title.OriginalAmount, CultureInfo.InvariantCulture), title.State,
                title.Version), cancellationToken);
        Link(batch, row, "PayableTitle", title.Id, "annual-complement", occurrence.IdentityKey);
        row.PrevailingSource = "installments";
        return true;
    }

    private async Task<(Guid Id, bool Created)> ObligationAsync(
        ImportOccurrence occurrence,
        string currency,
        string kind,
        ImportApplyState state,
        ImportEntityMatch? match,
        ImportReconciliationDecision? decision,
        CancellationToken cancellationToken)
    {
        if (match is { EntityType: "Obligation" } && decision is not ImportReconciliationDecision.Rejected)
        {
            if (decision == ImportReconciliationDecision.LinkedWithChanges)
                await UpdateObligationAsync(await obligations.GetAsync(match.EntityId, cancellationToken), occurrence, state, cancellationToken);
            return (match.EntityId, false);
        }

        // Rows kept apart from an existing obligation share one new obligation instead of joining it.
        var cacheKey = $"{decision}:{match?.EntityId}:{currency}:{kind}:{SpreadsheetTextNormalizer.Normalize(occurrence.Description)}";
        if (state.Obligations.TryGetValue(cacheKey, out var cached)) return (cached, false);
        var categoryId = await NamedIdAsync<Category>(NamedCatalogKind.Categories, occurrence.Category, state, cancellationToken);
        var personId = await NamedIdAsync<Person>(NamedCatalogKind.People, occurrence.Responsible, state, cancellationToken);
        var created = await obligations.SaveAsync(null, new ObligationInput(
            categoryId,
            personId,
            occurrence.Description!,
            occurrence.Creditor,
            kind,
            occurrence.PurchaseDate,
            null,
            occurrence.DueDay,
            occurrence.InstallmentCount,
            currency), cancellationToken);
        state.Obligations[cacheKey] = created.Id;
        state.CreatedIds.Add(created.Id);
        return (created.Id, true);
    }

    private async Task UpdateObligationAsync(
        ObligationEntry current,
        ImportOccurrence occurrence,
        ImportApplyState state,
        CancellationToken cancellationToken)
    {
        var categoryId = await NamedIdAsync<Category>(NamedCatalogKind.Categories, occurrence.Category, state, cancellationToken);
        var personId = await NamedIdAsync<Person>(NamedCatalogKind.People, occurrence.Responsible, state, cancellationToken);
        await obligations.SaveAsync(current.Id, new ObligationInput(
            categoryId ?? current.CategoryId,
            personId ?? current.ResponsibleId,
            current.Description,
            occurrence.Creditor ?? current.Creditor,
            current.Kind,
            occurrence.PurchaseDate ?? current.PurchaseDate,
            current.PurchaseDateContext,
            occurrence.DueDay ?? current.DueDay,
            occurrence.InstallmentCount ?? current.InstallmentCount,
            current.Currency,
            current.Active,
            current.Version), cancellationToken);
    }

    private async Task<PayableTitleEntry> UpdateTitleAsync(
        PayableTitleEntry current,
        ImportOccurrence occurrence,
        Guid? personId,
        CancellationToken cancellationToken)
    {
        var state = current.State == TitleState.Forecast && !occurrence.IsForecast ? TitleState.Effective : current.State;
        return await obligations.SaveTitleAsync(current.Id, new PayableTitleInput(
            current.ObligationId,
            personId ?? current.ResponsibleId,
            current.CardId,
            current.Period,
            current.DueDate,
            current.InstallmentNumber,
            current.OccurrenceKey,
            occurrence.Amount ?? decimal.Parse(current.OriginalAmount, CultureInfo.InvariantCulture),
            state,
            current.Version), cancellationToken);
    }

    private async Task ObligationDifferencesAsync(
        Obligation obligation,
        ImportOccurrence occurrence,
        List<ImportDifference> differences,
        CancellationToken cancellationToken,
        bool compareResponsible = true)
    {
        await NameDifferenceAsync<Category>("Obrigação", "Categoria", obligation.CategoryId, occurrence.Category, differences, cancellationToken);
        if (compareResponsible)
            await NameDifferenceAsync<Person>("Obrigação", "Responsável", obligation.ResponsibleId, occurrence.Responsible, differences, cancellationToken);
        if (occurrence.Creditor is not null && obligation.Creditor != occurrence.Creditor)
            differences.Add(new("Obrigação", "Credor", obligation.Creditor, occurrence.Creditor));
        if (occurrence.PurchaseDate is DateOnly purchase && obligation.PurchaseDate != purchase)
            differences.Add(new("Obrigação", "Data de compra", Date(obligation.PurchaseDate), Date(purchase)));
        if (occurrence.DueDay is int due && obligation.DueDay != due)
            differences.Add(new("Obrigação", "Dia de vencimento", Day(obligation.DueDay), Day(due)));
        if (occurrence.InstallmentCount is int count && obligation.InstallmentCount != count)
            differences.Add(new("Obrigação", "Quantidade de parcelas", obligation.InstallmentCount?.ToString(CultureInfo.InvariantCulture), count.ToString(CultureInfo.InvariantCulture)));
    }

    private async Task TitleDifferencesAsync(
        PayableTitle title,
        ImportOccurrence occurrence,
        List<ImportDifference> differences,
        CancellationToken cancellationToken)
    {
        if (occurrence.Amount is decimal amount && title.OriginalAmount != amount)
            differences.Add(new("Título", "Valor", Money(title.OriginalAmount), Money(amount)));
        await NameDifferenceAsync<Person>("Título", "Responsável", title.ResponsibleId, occurrence.Responsible, differences, cancellationToken);
        if (title.State == TitleState.Forecast && !occurrence.IsForecast)
            differences.Add(new("Título", "Estado", "Previsão", "Efetivo"));
        if (!occurrence.IsForecast && occurrence.IsPaidMarker &&
            !await db.HistoricalSettlements.AnyAsync(x => x.TitleId == title.Id && x.PreviousReference == occurrence.IdentityKey, cancellationToken))
            differences.Add(new("Título", "Baixa histórica", null, Money(occurrence.PaidAmount ?? occurrence.Amount)));
    }

    private async Task NameDifferenceAsync<T>(
        string entity,
        string field,
        Guid? currentId,
        string? proposedName,
        List<ImportDifference> differences,
        CancellationToken cancellationToken) where T : ScopedEntity, INamedCatalog
    {
        if (proposedName is null) return;
        var currentName = currentId is null
            ? null
            : await db.Set<T>().AsNoTracking().Where(x => x.Id == currentId).Select(x => x.Name).SingleOrDefaultAsync(cancellationToken);
        if (!string.Equals(currentName, proposedName, StringComparison.OrdinalIgnoreCase))
            differences.Add(new(entity, field, currentName, proposedName));
    }

    private async Task<Guid?> NamedIdAsync<T>(
        NamedCatalogKind kind,
        string? name,
        ImportApplyState state,
        CancellationToken cancellationToken) where T : ScopedEntity, INamedCatalog
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var existing = await FindNamedAsync<T>(name, cancellationToken);
        if (existing is not null) return existing.Id;
        var created = await catalogs.CreateAsync(kind, new NamedCatalogInput(
            name.Trim(), Nature: kind == NamedCatalogKind.Categories ? "Unclassified" : null), cancellationToken);
        state.CreatedIds.Add(created.Id);
        return created.Id;
    }

    private async Task<T?> FindNamedAsync<T>(string name, CancellationToken cancellationToken)
        where T : ScopedEntity, INamedCatalog
    {
        var normalized = name.Trim().ToUpperInvariant();
        return await db.Set<T>().AsNoTracking()
            .Where(x => x.Name.ToUpper() == normalized)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<Obligation?> FindObligationAsync(
        string description,
        string currency,
        string kind,
        CancellationToken cancellationToken)
    {
        var normalized = description.Trim().ToUpperInvariant();
        return await db.Obligations.AsNoTracking()
            .Where(x => x.Description.ToUpper() == normalized && x.Currency == currency && x.Kind == kind)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<Guid?> ProvenTitleAsync(string identityKey, CancellationToken cancellationToken) =>
        await db.ImportLinks.AsNoTracking()
            .Where(x => x.EntityType == "PayableTitle" && x.OccurrenceKey == identityKey &&
                (x.Role == "effective" || x.Role == "forecast"))
            .Join(db.ImportBatches.AsNoTracking().Where(b => b.State == ImportState.Confirmed),
                l => l.ImportBatchId, b => b.Id, (l, b) => l)
            .Join(db.PayableTitles.AsNoTracking(), l => l.EntityId, t => t.Id, (l, t) => (Guid?)t.Id)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<Guid?> CardIdAsync(ImportSourceRecord row, string? name, CancellationToken cancellationToken)
    {
        if (name is null) return null;
        var normalized = name.Trim().ToUpperInvariant();
        return await db.CreditCards.AsNoTracking()
            .Where(x => x.Name.ToUpper() == normalized)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw Located(row, "O cartão informado não está cadastrado; importe ou cadastre o cartão antes.");
    }

    private void Link(ImportBatch batch, ImportSourceRecord row, string entityType, Guid entityId, string role, string occurrenceKey) =>
        db.ImportLinks.Add(new ImportLink
        {
            TenantId = batch.TenantId,
            SpaceId = batch.SpaceId,
            CreatedBy = actor.UserId,
            ImportBatchId = batch.Id,
            SourceRecordId = row.Id,
            EntityType = entityType,
            EntityId = entityId,
            Role = role,
            OccurrenceKey = occurrenceKey.Length <= 100 ? occurrenceKey : occurrenceKey[..100]
        });

    private static string Kind(ImportOccurrence occurrence) =>
        occurrence.InstallmentNumber.HasValue ? "Installment" : "Single";

    private static DateOnly? DueDate(DateOnly period, int? day) =>
        day is int value ? new DateOnly(period.Year, period.Month, Math.Min(value, DateTime.DaysInMonth(period.Year, period.Month))) : null;

    private static string Reason(ImportEntityMatch match) => match.Proven
        ? "Ocorrência já importada em lote anterior; a planilha propõe alterações."
        : match.Differences.Count == 0
            ? "Existe um cadastro com a mesma identificação; confirme se é o mesmo."
            : "Existe um cadastro com a mesma identificação e dados diferentes; escolha como tratar.";

    private static ImportRuleException Located(ImportSourceRecord row, string message) =>
        new($"{row.SheetName}, linha {row.RowNumber}: {message}");

    private static string? Truncate(string? value, int limit) =>
        value is null || value.Length <= limit ? value : value[..limit];

    private static decimal? ParseMoney(string? value) =>
        value is null ? null : decimal.Parse(value, CultureInfo.InvariantCulture);

    private static string? Money(decimal? value) => value?.ToString("0.00", CultureInfo.InvariantCulture);

    private static string? Day(int? value) => value?.ToString(CultureInfo.InvariantCulture);

    private static string? Date(DateOnly? value) => value?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
}
