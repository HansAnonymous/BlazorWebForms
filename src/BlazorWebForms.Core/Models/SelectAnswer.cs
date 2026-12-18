using System.Text.Json;

namespace BlazorWebForms.Core.Models;

/// <summary>Compatibility helpers for select answers and dynamic employee choices.</summary>
public static class SelectAnswer
{
    public const string EmployeeChoicesKey = "employee.activeemployees";

    public static bool IsEmployeeChoices(FormFieldDefinition field) =>
        field.Kind == FormFieldKind.Select && field.Prefill?.Source == PrefillSourceKind.Custom &&
        string.Equals(field.Prefill.ProviderKey, "employee", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(field.Prefill.Key, EmployeeChoicesKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>Extract the identifier from a saved employee choice and return its display text.</summary>
    public static bool TryParseEmployeeChoice(string value, out string displayText, out int employeeId)
    {
        displayText = value;
        employeeId = default;
        var start = value.LastIndexOf(" [#", StringComparison.Ordinal);
        if (start < 0 || !value.EndsWith(']') ||
            !int.TryParse(value.AsSpan(start + 3, value.Length - start - 4), out employeeId)) return false;
        displayText = value[..start];
        return true;
    }

    /// <summary>Read JSON arrays or a legacy scalar without splitting values containing commas.</summary>
    public static IReadOnlyList<string> Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        if (raw.TrimStart().StartsWith('['))
        {
            try
            {
                var items = JsonSerializer.Deserialize<List<string?>>(raw);
                return items?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
            }
            catch (JsonException) { return [raw]; }
        }
        return [raw];
    }

    public static string Serialize(IEnumerable<string> values) => JsonSerializer.Serialize(
        values.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase));
}
