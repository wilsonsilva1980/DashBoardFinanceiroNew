using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;

namespace Financeiro.Api.IntegrationTests;

/// <summary>Builds fictitious workbooks following the reference layouts (no real financial data).</summary>
internal sealed class ImportWorkbook
{
    private readonly List<(string Name, object?[][] Rows)> _sheets = [];

    public ImportWorkbook Sheet(string name, params object?[][] rows)
    {
        _sheets.Add((name, rows));
        return this;
    }

    /// <summary>Annual matrix: description/category in A–B, four columns per month starting at D.</summary>
    public ImportWorkbook Annual(string name, params (string Debt, string? Category, int Month, object Total, object? Paid, string? Responsible, string? Status)[] entries)
    {
        var rows = new List<object?[]> { Row((1, "Dívida"), (2, "Categoria"), (4, "Valor Total"), (8, "Valor Total")) };
        foreach (var group in entries.GroupBy(x => (x.Debt, x.Category)))
        {
            var cells = new List<(int, object?)> { (1, group.Key.Debt), (2, group.Key.Category) };
            foreach (var entry in group)
            {
                var start = 4 + ((entry.Month - 1) * 4);
                cells.AddRange([(start, entry.Total), (start + 1, entry.Paid), (start + 2, entry.Responsible), (start + 3, entry.Status)]);
            }
            rows.Add(Row([.. cells]));
        }
        return Sheet(name, [.. rows]);
    }

    /// <summary>Installment matrix: description columns in A–D, six columns per month starting at E.</summary>
    public ImportWorkbook Installments(string name, string debt, string purchaseDate, string? card, int count,
        params (int Month, int Number, object Amount, object? Paid, string? Responsible, string? Status)[] months)
    {
        var cells = new List<(int, object?)> { (1, debt), (2, purchaseDate), (3, card), (4, count) };
        foreach (var month in months)
        {
            var start = 5 + ((month.Month - 1) * 6);
            cells.AddRange([(start, month.Number), (start + 1, month.Amount), (start + 3, month.Paid), (start + 4, month.Responsible), (start + 5, month.Status)]);
        }
        return Sheet(name, Row((1, "Dívida"), (2, "Data Compra"), (3, "Cartão"), (4, "Qtd Parcelas")), Row([.. cells]));
    }

    /// <summary>Same sheets in reverse order: identical facts in a file with a different content hash.</summary>
    public ImportWorkbook Reversed()
    {
        _sheets.Reverse();
        return this;
    }

    public static object?[] Row(params (int Column, object? Value)[] cells)
    {
        var row = new object?[cells.Length == 0 ? 0 : cells.Max(x => x.Column)];
        foreach (var (column, value) in cells) row[column - 1] = value;
        return row;
    }

    public byte[] Build()
    {
        using var workbook = new XLWorkbook();
        foreach (var (name, rows) in _sheets)
        {
            var sheet = workbook.AddWorksheet(name);
            for (var r = 0; r < rows.Length; r++)
                for (var c = 0; c < rows[r].Length; c++)
                {
                    var cell = sheet.Cell(r + 1, c + 1);
                    switch (rows[r][c])
                    {
                        case null: break;
                        case string text: cell.Value = text; break;
                        case int number: cell.Value = number; break;
                        case decimal number: cell.Value = (double)number; break;
                        case double number: cell.Value = number; break;
                        default: throw new ArgumentException("Unsupported fixture value.");
                    }
                }
        }
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }
}

internal static class ImportApi
{
    public static async Task<(Guid TenantId, Guid SpaceId)> OnboardAsync(HttpClient browser, string key = "import")
    {
        var response = await browser.PostAsJsonAsync("/api/v1/context/onboarding",
            new { tenantName = "Família", spaceName = "Principal", currency = "BRL", requestKey = key });
        response.EnsureSuccessStatusCode();
        var context = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (context.GetProperty("tenantId").GetGuid(), context.GetProperty("spaceId").GetGuid());
    }

    public static Task<HttpResponseMessage> UploadRawAsync(HttpClient browser, byte[] workbook, string fileName = "planilha-ficticia.xlsx")
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(workbook);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        content.Add(file, "file", fileName);
        return browser.PostAsync("/api/v1/importacoes", content);
    }

    public static async Task<Guid> UploadAsync(HttpClient browser, byte[] workbook)
    {
        var response = await UploadRawAsync(browser, workbook);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("batchId").GetGuid();
    }

    public static async Task<JsonElement[]> RowsAsync(HttpClient browser, Guid batchId)
    {
        var rows = new List<JsonElement>();
        for (var page = 1; ; page++)
        {
            var result = await browser.GetFromJsonAsync<JsonElement>($"/api/v1/importacoes/{batchId}/registros?page={page}&pageSize=100");
            rows.AddRange(result.GetProperty("items").EnumerateArray());
            if (rows.Count >= result.GetProperty("total").GetInt32()) return [.. rows];
        }
    }

    public static async Task<JsonElement[]> RecordsAsync(HttpClient browser, Guid batchId) =>
        [.. (await RowsAsync(browser, batchId)).Where(x => x.GetProperty("classification").GetString() == "Record")];

    public static async Task ApproveAllAsync(HttpClient browser, Guid batchId)
    {
        var items = (await RecordsAsync(browser, batchId))
            .Select(x => new { rowId = x.GetProperty("id").GetGuid(), decision = "Approved", version = x.GetProperty("version").GetInt64() })
            .ToArray();
        var response = await browser.PostAsJsonAsync($"/api/v1/importacoes/{batchId}/decisoes", new { items });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    public static async Task<JsonElement[]> ReconciliationAsync(HttpClient browser, Guid batchId) =>
        [.. (await browser.GetFromJsonAsync<JsonElement>($"/api/v1/importacoes/{batchId}/reconciliacao")).EnumerateArray()];

    public static async Task DecideReconciliationAsync(HttpClient browser, Guid batchId, JsonElement candidate, string decision)
    {
        var response = await browser.PostAsJsonAsync(
            $"/api/v1/importacoes/{batchId}/reconciliacao/{candidate.GetProperty("id").GetGuid()}",
            new { decision, version = candidate.GetProperty("version").GetInt64() });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    public static async Task<JsonElement> BatchAsync(HttpClient browser, Guid batchId) =>
        await browser.GetFromJsonAsync<JsonElement>($"/api/v1/importacoes/{batchId}");

    public static async Task<HttpResponseMessage> ConfirmRawAsync(HttpClient browser, Guid batchId)
    {
        var version = (await BatchAsync(browser, batchId)).GetProperty("version").GetInt64();
        return await browser.PostAsync($"/api/v1/importacoes/{batchId}/confirmar?version={version}", null);
    }

    public static async Task<JsonElement> ConfirmAsync(HttpClient browser, Guid batchId)
    {
        var response = await ConfirmRawAsync(browser, batchId);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
