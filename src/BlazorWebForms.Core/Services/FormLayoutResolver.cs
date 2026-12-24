using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Core.Services;

public static class FormLayoutResolver
{
    public static int ResolveSectionColumns(FormSectionDefinition section)
    {
        var raw = section.Layout?.Columns;
        if (!raw.HasValue)
        {
            return 1;
        }

        return raw.Value switch
        {
            < 1 => 1,
            > 4 => 4,
            _ => raw.Value
        };
    }

    public static int ResolveFieldGridColumns(FormFieldDefinition field, FormSectionDefinition section) =>
        int.TryParse(NormalizeWidthHint(field.Layout?.WidthHint), out var width)
            ? width
            : 12 / ResolveSectionColumns(section);

    public static bool IsFillWidth(FormFieldDefinition field) => NormalizeWidthHint(field.Layout?.WidthHint) == "Fill";

    public static IReadOnlyList<int> ResolveFieldGridRowWidths(IReadOnlyList<FormFieldDefinition> fields, FormSectionDefinition section)
    {
        var widths = new int[fields.Count];
        var fillIndices = new List<int>();
        var usedColumns = 0;

        void CompleteRow()
        {
            if (fillIndices.Count > 0)
            {
                var remaining = 12 - usedColumns;
                for (var i = 0; i < fillIndices.Count; i++)
                    widths[fillIndices[i]] += remaining / fillIndices.Count + (i < remaining % fillIndices.Count ? 1 : 0);
            }
            fillIndices.Clear();
            usedColumns = 0;
        }

        for (var i = 0; i < fields.Count; i++)
        {
            var fill = IsFillWidth(fields[i]);
            var width = fill ? 1 : ResolveFieldGridColumns(fields[i], section);
            if (usedColumns + width > 12)
                CompleteRow();

            widths[i] = width;
            if (fill)
                fillIndices.Add(i);
            usedColumns += width;
        }

        CompleteRow();
        return widths;
    }

    public static string NormalizeWidthHint(string? hint)
    {
        var value = hint?.Trim();
        if (int.TryParse(value, out var width) && width is >= 1 and <= 12)
            return width.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return value?.ToUpperInvariant() switch
        {
            "HALF" => "6",
            "THIRD" => "4",
            "TWOTHIRDS" => "8",
            "FULL" => "12",
            "FILL" => "Fill",
            _ => "Auto"
        };
    }

    public static int ResolveRepeatableColumnWidth(RepeatableListColumnDefinition column, FormFieldDefinition field)
    {
        if (column.WidthUnits is >= 1 and <= 12)
            return column.WidthUnits.Value;

        var columns = field.RepeatableColumnsPerItem.GetValueOrDefault();
        if (columns <= 0)
            columns = Math.Max(field.RepeatableColumns.Count, 1);
        return 12 / Math.Clamp(columns, 1, 4);
    }

    public static string ResolveFieldWidthHint(FormFieldDefinition field)
    {
        var hint = field.Layout?.WidthHint;
        if (string.IsNullOrWhiteSpace(hint))
        {
            return "Auto";
        }

        if (int.TryParse(hint.Trim(), out var width) && width is >= 1 and <= 12)
            return width.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (IsFillWidth(field))
            return "Fill";

        return hint.Trim() switch
        {
            "Auto" => "Auto",
            "Half" => "Half",
            "Full" => "Full",
            "Third" => "Third",
            "TwoThirds" => "TwoThirds",
            _ => "Auto"
        };
    }
}
