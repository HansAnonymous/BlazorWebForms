using System.Globalization;
using System.Text.Json;
using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Core.Services;

public sealed partial class FormsApplicationService
{
    private static void EnforceRetainedWorkflowData(FormDefinition definition, EntryRecord entry, IReadOnlyDictionary<string, string?> incoming,
        IReadOnlyList<SubmittedFileInput>? uploads = null)
    {
        var fieldIds = definition.EnumerateFields().Select(f => f.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (uploads is not null && uploads.Any(file => !fieldIds.Contains(file.FieldId)))
            throw new InvalidOperationException("Files cannot be uploaded to removed questions.");
        var retainedAnswers = new Dictionary<string, string?>(entry.Answers, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in incoming)
        {
            if (IsReservedMetadata(key) || fieldIds.Contains(key)) continue;
            if (!retainedAnswers.TryGetValue(key, out var stored) || !string.Equals(stored, value, StringComparison.Ordinal))
                throw new InvalidOperationException("Answers for removed or unknown questions cannot be edited.");
            if (entry.Files.Any(f => string.Equals(f.FieldId, key, StringComparison.OrdinalIgnoreCase)) &&
                string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException("Retained attachments from removed questions cannot be removed.");
        }
    }

    private string? GetOrdinaryUpgradeIncompatibility(FormDefinition previous, FormDefinition current, EntryRecord draft,
        Dictionary<string, string?> answers, Dictionary<string, string> renames)
    {
        try
        {
            var oldFields = previous.EnumerateFields().ToList();
            var newFields = current.EnumerateFields().ToList();
            if (oldFields.Any(f => string.IsNullOrWhiteSpace(f.Id)) || newFields.Any(f => string.IsNullOrWhiteSpace(f.Id)) ||
                oldFields.Select(f => f.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != oldFields.Count ||
                newFields.Select(f => f.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != newFields.Count)
                return "The form contains invalid or duplicate field identifiers.";
            var error = PrepareHandoffUpgradeAnswers(draft, oldFields, newFields, answers, renames);
            if (error is not null) return error;
            var beforeFormulas = new Dictionary<string, string?>(answers, StringComparer.OrdinalIgnoreCase);
            ApplyFormulaFields(current, answers);
            foreach (var field in newFields.Where(IsFormulaField))
                if (beforeFormulas.TryGetValue(field.Id, out var oldValue) && !string.IsNullOrWhiteSpace(oldValue) &&
                    !string.Equals(oldValue, answers.GetValueOrDefault(field.Id), StringComparison.Ordinal))
                    return $"The calculated question '{field.Label}' would overwrite an existing answer.";
            if (draft.ApprovalSteps.Any(step => step.Status == ApprovalStepStatus.Approved) &&
                (!string.Equals(GetApprovalConfigurationFingerprint(previous), GetApprovalConfigurationFingerprint(current), StringComparison.Ordinal) ||
                 !AnswerSetsEqual(draft.Answers, answers) || !ApprovedUpgradeFieldsMatch(previous, current)))
                return "The draft has an approval and its routing, questions or answers would change during upgrade.";
            return null;
        }
        catch (InvalidOperationException)
        {
            return "The updated form has an invalid configuration.";
        }
    }

    private static bool ApprovedUpgradeFieldsMatch(FormDefinition previous, FormDefinition current)
    {
        static Dictionary<string, string> Signatures(FormDefinition definition)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var section in definition.Sections)
            foreach (var field in section.EnumerateFields())
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(field))!.AsObject();
                foreach (var name in new[] { "Label", "Placeholder", "HelpText", "ValidationHint", "LocalizedLabels", "LocalizedPlaceholders", "LocalizedHelpTexts", "LocalizedValidationHints", "Layout", "AutoComplete", "IsCollapsible" }) node.Remove(name);
                if (node["Fields"] is System.Text.Json.Nodes.JsonArray children)
                {
                    node["Fields"] = new System.Text.Json.Nodes.JsonArray(children
                        .OfType<System.Text.Json.Nodes.JsonObject>()
                        .Select(child => System.Text.Json.Nodes.JsonValue.Create(child["Id"]?.GetValue<string>()))
                        .ToArray());
                }
                static void NormalizeItems(System.Text.Json.Nodes.JsonObject owner, string name, string key)
                {
                    if (owner[name] is not System.Text.Json.Nodes.JsonArray items) return;
                    foreach (var item in items.OfType<System.Text.Json.Nodes.JsonObject>())
                    {
                        foreach (var presentation in new[] { "Label", "LocalizedLabels", "Placeholder", "LocalizedPlaceholders", "WidthUnits" }) item.Remove(presentation);
                        NormalizeItems(item, "Options", "Value");
                    }
                    owner[name] = new System.Text.Json.Nodes.JsonArray(items
                        .OrderBy(item => item?[key]?.GetValue<string>(), StringComparer.Ordinal)
                        .Select(item => item?.DeepClone()).ToArray());
                }
                NormalizeItems(node, "Options", "Value");
                NormalizeItems(node, "MatrixRows", "Id");
                NormalizeItems(node, "MatrixColumns", "Value");
                NormalizeItems(node, "RepeatableColumns", "Id");
                result.Add(field.Id, JsonSerializer.Serialize(new { section.VisibilityCondition, section.VisibilityRules, Field = node }));
            }
            return result;
        }
        var oldFields = Signatures(previous);
        var newFields = Signatures(current);
        return oldFields.Count == newFields.Count && oldFields.All(pair => newFields.TryGetValue(pair.Key, out var value) && pair.Value == value);
    }

    private static string? PrepareHandoffUpgradeAnswers(EntryRecord draft, List<FormFieldDefinition> oldFields,
        List<FormFieldDefinition> newFields, Dictionary<string, string?> answers, Dictionary<string, string> renames)
    {
        var newById = newFields.ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);
        var oldIds = oldFields.Select(f => f.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefix = draft.FormId.ToString("N")[^6..] + "-";
        foreach (var oldField in oldFields)
        {
            var hasValue = answers.TryGetValue(oldField.Id, out var value) && !string.IsNullOrWhiteSpace(value);
            var hasFiles = draft.Files.Any(f => string.Equals(f.FieldId, oldField.Id, StringComparison.OrdinalIgnoreCase));
            if (!newById.TryGetValue(oldField.Id, out var newField))
            {
                var suffix = ManagedSuffix(oldField.Id, prefix);
                var oldMatches = suffix is null ? 0 : oldFields.Count(f => ManagedSuffix(f.Id, prefix) == suffix);
                List<FormFieldDefinition> candidates = suffix is null ? [] : newFields.Where(f => !oldIds.Contains(f.Id) && ManagedSuffix(f.Id, prefix) == suffix).ToList();
                if (candidates.Count == 0) continue; // Retain orphaned answers and attachments for audit/recovery.
                if (oldMatches > 1 || candidates.Count > 1)
                {
                    if (hasValue || hasFiles) return $"Question '{oldField.Label}' has an ambiguous generated identifier.";
                    continue;
                }
                newField = candidates[0];
                if ((answers.TryGetValue(newField.Id, out var existing) && !string.IsNullOrWhiteSpace(existing)) ||
                    draft.Files.Any(f => string.Equals(f.FieldId, newField.Id, StringComparison.OrdinalIgnoreCase)))
                    return $"Question '{newField.Label}' conflicts with retained draft data.";
                renames.Add(oldField.Id, newField.Id);
                if (answers.TryGetValue(oldField.Id, out value))
                {
                    answers[newField.Id] = value;
                    answers.Remove(oldField.Id);
                }
            }
            matched.Add(newField.Id);
            if (hasFiles && oldField.Kind != newField.Kind)
                return $"Question '{oldField.Label}' has attachments that cannot be converted to the new type.";
            if (!hasValue) continue;
            if (!TryConvertUpgradeAnswer(oldField, newField, value!, prefix, out var converted))
                return $"The answer to '{oldField.Label}' cannot be safely converted to the updated question.";
            answers[newField.Id] = converted;
            if (!string.Equals(oldField.Id, newField.Id, StringComparison.OrdinalIgnoreCase)) answers.Remove(oldField.Id);
        }
        foreach (var field in newFields.Where(f => !matched.Contains(f.Id)))
            if ((answers.TryGetValue(field.Id, out var value) && !string.IsNullOrWhiteSpace(value)) ||
                draft.Files.Any(f => string.Equals(f.FieldId, field.Id, StringComparison.OrdinalIgnoreCase)))
                return $"New question '{field.Label}' conflicts with retained draft data.";
        return null;
    }

    private static string? ManagedSuffix(string value, string prefix)
    {
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var last = value.LastIndexOf('-');
        if (last < prefix.Length || last == value.Length - 1) return null;
        var suffix = value[(last + 1)..];
        return suffix.Length == 6 && suffix.All(char.IsLetterOrDigit) ? suffix.ToLowerInvariant() : null;
    }

    private static bool SameUniqueValues(IEnumerable<string> left, IEnumerable<string> right)
    {
        var first = left.ToList();
        var second = right.ToList();
        var set = first.ToHashSet(StringComparer.Ordinal);
        return set.Count == first.Count && second.Distinct(StringComparer.Ordinal).Count() == second.Count && set.SetEquals(second);
    }

    private static bool TryConvertUpgradeAnswer(FormFieldDefinition oldField, FormFieldDefinition newField,
        string value, string prefix, out string? converted)
    {
        converted = value;
        var oldChoice = oldField.Kind is FormFieldKind.Select or FormFieldKind.Radio;
        var newChoice = newField.Kind is FormFieldKind.Select or FormFieldKind.Radio;
        if (oldChoice && newChoice)
        {
            var oldMulti = oldField.Kind == FormFieldKind.Select && oldField.MultiSelect;
            var newMulti = newField.Kind == FormFieldKind.Select && newField.MultiSelect;
            List<string> values;
            if (oldMulti && value.TrimStart().StartsWith('['))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<string?>>(value);
                    if (parsed is null || parsed.Any(string.IsNullOrWhiteSpace)) return false;
                    values = parsed.Select(x => x!).ToList();
                }
                catch (JsonException) { return false; }
            }
            else values = [value];
            if (!newMulti && values.Count > 1) return false;
            if (!SelectAnswer.IsEmployeeChoices(newField))
            {
                for (var i = 0; i < values.Count; i++)
                {
                    if (newField.Options.Any(o => string.Equals(o.Value, values[i], StringComparison.Ordinal))) continue;
                    var suffix = ManagedSuffix(values[i], prefix);
                    var oldMatches = suffix is null ? 0 : oldField.Options.Count(o => ManagedSuffix(o.Value, prefix) == suffix);
                    List<FormFieldOption> newMatches = suffix is null ? [] : newField.Options.Where(o => ManagedSuffix(o.Value, prefix) == suffix).ToList();
                    if (oldMatches != 1 || newMatches.Count != 1) return false;
                    values[i] = newMatches[0].Value;
                }
            }
            converted = newMulti ? JsonSerializer.Serialize(values) : values.FirstOrDefault();
            return true;
        }
        if (oldField.Kind == newField.Kind)
        {
            if (oldField.Kind == FormFieldKind.Custom && !string.Equals(oldField.CustomKind, newField.CustomKind, StringComparison.OrdinalIgnoreCase)) return false;
            if (oldField.Kind is FormFieldKind.MatrixSingle or FormFieldKind.MatrixMulti)
                return SameUniqueValues(oldField.MatrixRows.Select(r => r.Id), newField.MatrixRows.Select(r => r.Id)) &&
                    SameUniqueValues(oldField.MatrixColumns.Select(c => c.Value), newField.MatrixColumns.Select(c => c.Value));
            if (oldField.Kind == FormFieldKind.RepeatableList)
            {
                var oldColumns = oldField.RepeatableColumns;
                var newColumns = newField.RepeatableColumns;
                if (!SameUniqueValues(oldColumns.Select(c => c.Id), newColumns.Select(c => c.Id))) return false;
                return oldColumns.All(oldColumn =>
                {
                    var newColumn = newColumns.Single(c => c.Id == oldColumn.Id);
                    return oldColumn.Kind == newColumn.Kind && oldColumn.Required == newColumn.Required &&
                        SameUniqueValues(oldColumn.Options.Select(o => o.Value), newColumn.Options.Select(o => o.Value));
                });
            }
            return true;
        }
        var scalar = oldField.Kind is FormFieldKind.Text or FormFieldKind.TextArea or FormFieldKind.RichText or
            FormFieldKind.Number or FormFieldKind.Date or FormFieldKind.Hidden or FormFieldKind.Lookup or FormFieldKind.Checkbox or FormFieldKind.Radio ||
            (oldField.Kind == FormFieldKind.Select && !oldField.MultiSelect);
        if (!scalar || IsFormulaField(newField)) return false;
        return newField.Kind switch
        {
            FormFieldKind.Text or FormFieldKind.TextArea or FormFieldKind.RichText or FormFieldKind.Hidden or FormFieldKind.Lookup => true,
            FormFieldKind.Number => decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
            FormFieldKind.Date => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            FormFieldKind.Checkbox => bool.TryParse(value, out _),
            FormFieldKind.Select or FormFieldKind.Radio => SelectAnswer.IsEmployeeChoices(newField) ||
                newField.Options.Any(o => string.Equals(o.Value, value, StringComparison.Ordinal)),
            _ => false
        };
    }
}
