using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Financeiro.Domain.Entities;

namespace Financeiro.Application.Importacao;

/// <summary>Financial family an approved staging occurrence is applied to.</summary>
public enum ImportFamily { Obligation, Recurrence, Travel, Account, Card, Person, Category, Unknown }

/// <summary>
/// Typed view of one staged occurrence. A corrected (derived) field always wins over the original
/// spreadsheet value, even when the correction clears it; absent facts stay null and are never
/// replaced by a neighbouring field (for example, the competence is not a purchase date).
/// </summary>
public sealed record ImportOccurrence(
    ImportFamily Family,
    ImportSourceType SourceType,
    bool IsForecast,
    string? Description,
    string? CurrencyText,
    bool HasCurrencyColumn,
    DateOnly? Period,
    DateOnly? PurchaseDate,
    DateOnly? PositionDate,
    decimal? Amount,
    decimal? PaidAmount,
    int? InstallmentNumber,
    int? InstallmentCount,
    int? DueDay,
    int? ClosingDay,
    int? IntervalMonths,
    string? Responsible,
    string? Category,
    string? Card,
    string? Creditor,
    string? Institution,
    string? Brand,
    string? Agency,
    string? AccountNumber,
    string? CheckDigit,
    string? AccountType,
    decimal? Limit,
    decimal? Balance,
    string? Status)
{
    public bool IsPaidMarker => Status is not null &&
        SpreadsheetTextNormalizer.Normalize(Status) is "p" or "pago" or "paga" or "quitado" or "liquidado";

    /// <summary>ISO currency proven by the row, the space currency when the sheet has no currency column, or null.</summary>
    public string? ResolveCurrency(string spaceCurrency) =>
        HasCurrencyColumn ? ImportOccurrenceReader.NormalizeCurrency(CurrencyText) : spaceCurrency;

    /// <summary>Content-based identity of the occurrence, stable across row reordering and capped to the import link key limit (100).</summary>
    public string IdentityKey
    {
        get
        {
            var key = $"{SourceType}:{Period:yyyy-MM-dd}:{InstallmentNumber}:{SpreadsheetTextNormalizer.Normalize(Description)}";
            if (key.Length <= 100) return key;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
            return $"{key[..60]}:{hash}";
        }
    }
}

public static class ImportOccurrenceReader
{
    private static readonly string[] SupportedCurrencies =
        ["BRL", "USD", "EUR", "CLP", "ARS", "GBP", "JPY", "CAD", "AUD", "CHF", "CNY", "UYU", "PYG", "BOB", "PEN", "COP", "MXN"];

    public static ImportOccurrence Read(
        ImportSourceType sourceType,
        string sheetName,
        IReadOnlyDictionary<string, string?> values,
        IReadOnlyDictionary<string, string?> derived)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(derived);
        string? Get(params string[] keys)
        {
            foreach (var key in keys)
            {
                if (derived.TryGetValue(key, out var corrected))
                    return string.IsNullOrWhiteSpace(corrected) ? null : corrected.Trim();
            }
            foreach (var key in keys)
            {
                if (values.TryGetValue(key, out var original) && !string.IsNullOrWhiteSpace(original))
                    return original.Trim() == "-" ? null : original.Trim();
            }
            return null;
        }

        var family = DetectFamily(sourceType, sheetName, values);
        var description = family switch
        {
            ImportFamily.Card => Get("nome", "cartao", "descricao"),
            ImportFamily.Person or ImportFamily.Category => Get("nome", "descricao", "pessoa", "categoria"),
            ImportFamily.Account => Get("descricao", "nome", "conta"),
            _ => Get("divida", "descricao", "descrição", "credor", "nome", "titulo", "estabelecimento", "item")
        };
        return new ImportOccurrence(
            family,
            sourceType,
            sourceType is ImportSourceType.Backup or ImportSourceType.Scenario or ImportSourceType.Anticipation,
            description,
            Get("moeda", "currency"),
            derived.ContainsKey("moeda") || values.ContainsKey("moeda") || values.ContainsKey("currency"),
            ParseMonth(Get("competencia", "mes")),
            ParseDate(Get("datacompra", "data_compra", "purchasedate")),
            ParseDate(Get("dataposicao", "data_posicao", "datasaldo")),
            ParseDecimal(Get("valor_original", "valortotal", "valorparcela", "valor", "total")),
            ParseDecimal(Get("valorpago")),
            ParseInt(Get("numero_parcela", "numeroparcela", "parcela", "nparcela")),
            ParseInt(Get("quantidadeparcelas", "qtdparcelas", "parcelas")),
            ParseDay(Get("diavencimento", "datavencimento", "vencimento")),
            ParseDay(Get("diafechamento", "fechamento")),
            ParseInt(Get("intervalo", "intervalomeses", "meses")),
            Get("responsavel", "quem", "titular"),
            Get("categoria", "category"),
            family == ImportFamily.Card ? null : Get("cartao", "card"),
            Get("credor"),
            Get("instituicao", "banco"),
            Get("bandeira"),
            Get("agencia"),
            Get("numeroconta", "numero", "conta"),
            Get("digito", "dv"),
            Get("tipoconta", "tipo"),
            ParseDecimal(Get("limite", "chequeespecial", "limitecredito")),
            ParseDecimal(Get("saldo", "saldoatual", "balance")),
            Get("status_origem", "status", "pagamento", "pago"));
    }

    /// <summary>Problems that prevent applying the occurrence; empty when it can be confirmed.</summary>
    public static IReadOnlyList<SpreadsheetIssue> Validate(ImportOccurrence occurrence, string spaceCurrency)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        var issues = new List<SpreadsheetIssue>();
        void Block(string code, string message) => issues.Add(new(code, message, ImportIssueSeverity.Error));
        if (string.IsNullOrWhiteSpace(occurrence.Description))
            Block("aplicacao_sem_descricao", "Informe a descrição ou o nome do registro antes de aprovar.");
        foreach (var amount in new[] { occurrence.Amount, occurrence.PaidAmount, occurrence.Limit })
            if (amount is decimal value && (value < 0 || decimal.Round(value, 2) != value))
                Block("aplicacao_valor_invalido", "Os valores devem ser não negativos e ter até duas casas decimais.");

        switch (occurrence.Family)
        {
            case ImportFamily.Unknown:
                Block("aplicacao_familia_desconhecida", "O layout desta aba não corresponde a um cadastro reconhecido.");
                break;
            case ImportFamily.Obligation:
            case ImportFamily.Recurrence:
                if (occurrence.ResolveCurrency(spaceCurrency) is null)
                    Block("aplicacao_moeda_desconhecida", "Informe uma moeda suportada antes de aprovar.");
                if (occurrence.Family == ImportFamily.Recurrence && (occurrence.PurchaseDate ?? occurrence.Period) is null)
                    Block("aplicacao_recorrencia_sem_data", "Informe a data de início da recorrência.");
                if (occurrence.Family == ImportFamily.Obligation)
                {
                    if (occurrence.Period is null)
                        Block("aplicacao_sem_competencia", "Informe a competência do título.");
                    if (occurrence.Amount is null)
                        Block("aplicacao_sem_valor", "Informe o valor do título.");
                    if (occurrence.IsPaidMarker && !occurrence.IsForecast && (occurrence.PaidAmount ?? occurrence.Amount) is not > 0)
                        Block("pagamento_sem_valor", "A baixa histórica exige um valor comprovado.");
                }
                break;
            case ImportFamily.Travel:
                if (occurrence.HasCurrencyColumn && NormalizeCurrency(occurrence.CurrencyText) is null && occurrence.CurrencyText is not null)
                    Block("moeda_ambigua", "A moeda informada não foi reconhecida com segurança.");
                break;
            case ImportFamily.Account:
                if (occurrence.Institution is null)
                    Block("aplicacao_sem_instituicao", "Informe o banco ou a instituição da conta.");
                if (occurrence.ResolveCurrency(spaceCurrency) is null)
                    Block("aplicacao_moeda_desconhecida", "Informe uma moeda suportada antes de aprovar.");
                if (occurrence.Limit is null)
                    Block("aplicacao_sem_limite", "Informe o limite de cheque especial (use 0 quando não houver).");
                if (occurrence.Balance is not null && occurrence.PositionDate is null)
                    Block("posicao_sem_data", "A posição bancária exige uma data comprovada ou informada.");
                break;
            case ImportFamily.Card:
                if (occurrence.Institution is null)
                    Block("aplicacao_sem_instituicao", "Informe o banco ou a instituição do cartão.");
                break;
        }

        return issues;
    }

    public static string? NormalizeCurrency(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = SpreadsheetTextNormalizer.Normalize(value);
        var iso = normalized switch
        {
            "real" or "reais" or "brl" or "r" => "BRL",
            "dolar" or "dolares" or "usd" or "us" => "USD",
            "euro" or "euros" or "eur" => "EUR",
            "peso" or "pesos" or "clp" => "CLP",
            _ when normalized.Length == 3 => normalized.ToUpperInvariant(),
            _ => null
        };
        return iso is not null && SupportedCurrencies.Contains(iso) ? iso : null;
    }

    private static ImportFamily DetectFamily(
        ImportSourceType sourceType,
        string sheetName,
        IReadOnlyDictionary<string, string?> values)
    {
        switch (sourceType)
        {
            case ImportSourceType.Travel:
                return ImportFamily.Travel;
            case ImportSourceType.Recurrence:
                return ImportFamily.Recurrence;
            case ImportSourceType.Catalog:
                var sheet = SpreadsheetTextNormalizer.Normalize(sheetName);
                bool Has(params string[] keys) => keys.Any(values.ContainsKey);
                if (sheet.Contains("cartao", StringComparison.Ordinal) || sheet.Contains("cartoes", StringComparison.Ordinal) ||
                    Has("bandeira", "diafechamento", "fechamento"))
                    return ImportFamily.Card;
                if (sheet.Contains("conta", StringComparison.Ordinal) || sheet.Contains("banco", StringComparison.Ordinal) ||
                    Has("agencia", "numeroconta", "saldo", "chequeespecial"))
                    return ImportFamily.Account;
                if (sheet.Contains("pessoa", StringComparison.Ordinal) || sheet.Contains("responsav", StringComparison.Ordinal))
                    return ImportFamily.Person;
                if (sheet.Contains("categoria", StringComparison.Ordinal))
                    return ImportFamily.Category;
                return ImportFamily.Unknown;
            default:
                return ImportFamily.Obligation;
        }
    }

    private static DateOnly? ParseMonth(string? value) =>
        ParseDate(value) is DateOnly date ? new DateOnly(date.Year, date.Month, 1) : null;

    public static DateOnly? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        foreach (var format in new[] { "dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd", "MM/yyyy", "M/yyyy" })
            if (DateOnly.TryParseExact(value.Trim(), format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return date;
        return SpreadsheetTextNormalizer.TryParseDate(value, out var serial) ? serial : null;
    }

    public static decimal? ParseDecimal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim().Replace("R$", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var invariant) &&
            !text.Contains(',', StringComparison.Ordinal))
            return invariant;
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.GetCultureInfo("pt-BR"), out var pt) ? pt : null;
    }

    private static int? ParseInt(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static int? ParseDay(string? value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var day))
            return day is >= 1 and <= 31 ? day : null;
        return ParseDate(value)?.Day;
    }
}
