using System.Text.Json.Nodes;

namespace Financeiro.Infrastructure.Privacy;

/// <summary>
/// Single source of the property names treated as sensitive. The audit trail uses <see cref="Audit"/>; technical logs use
/// <see cref="Logs"/>, which contains every audit name plus log-only names, so anything redacted in audit is redacted in logs.
/// </summary>
public sealed class SensitiveDataRedactor
{
    public const string Redacted = "[REDACTED]";

    private static readonly string[] BaseNames = ["password", "passwd", "token", "cookie", "secret", "credential", "accountnumber", "bankaccountnumber", "agency", "checkdigit"];
    private static readonly string[] LogOnlyNames = ["authorization", "csrf", "connectionstring", "cpf", "cnpj"];

    public static SensitiveDataRedactor Audit { get; } = new(BaseNames);
    public static SensitiveDataRedactor Logs { get; } = new([.. BaseNames, .. LogOnlyNames]);

    private readonly string[] _names;

    private SensitiveDataRedactor(string[] names) => _names = names;

    public IReadOnlyList<string> Names => _names;

    public bool IsSensitive(string propertyName)
    {
        var normalized = Normalize(propertyName);
        return _names.Any(name => normalized.Contains(name, StringComparison.Ordinal));
    }

    /// <summary>Replaces, at any depth, the value of every sensitive property with <see cref="Redacted"/>.</summary>
    public void Redact(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var property in obj.ToArray())
            {
                if (IsSensitive(property.Key))
                    obj[property.Key] = Redacted;
                else
                    Redact(property.Value);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array) Redact(item);
        }
    }

    private static string Normalize(string value) => new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
}
