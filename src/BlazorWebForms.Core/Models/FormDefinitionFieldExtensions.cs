namespace BlazorWebForms.Core.Models;

public static class FormDefinitionFieldExtensions
{
    public static IEnumerable<FormFieldDefinition> EnumerateFields(this FormDefinition definition)
    {
        foreach (var section in definition.Sections)
        {
            foreach (var field in section.EnumerateFields())
            {
                yield return field;
            }
        }
    }

    public static IEnumerable<FormFieldDefinition> EnumerateFields(this FormSectionDefinition section)
    {
        foreach (var field in section.Fields)
        {
            foreach (var item in field.EnumerateFields())
            {
                yield return item;
            }
        }
    }

    public static IEnumerable<FormFieldDefinition> EnumerateFields(this FormFieldDefinition field)
    {
        yield return field;
        foreach (var child in field.Fields)
        {
            foreach (var item in child.EnumerateFields())
            {
                yield return item;
            }
        }
    }

    public static IEnumerable<FormFieldDefinition> EnumeratePdfFields(this FormSectionDefinition section)
    {
        foreach (var field in section.Fields)
        {
            foreach (var item in EnumeratePdfFields(field))
            {
                yield return item;
            }
        }
    }

    private static IEnumerable<FormFieldDefinition> EnumeratePdfFields(FormFieldDefinition field)
    {
        if (field.HideFromPdf)
        {
            yield break;
        }

        yield return field;
        foreach (var child in field.Fields)
        {
            foreach (var item in EnumeratePdfFields(child))
            {
                yield return item;
            }
        }
    }
}
