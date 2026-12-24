using BlazorWebForms.Core.Tests;
using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using DemoFormFactory = BlazorWebForms.Core.Tests.TravelTestFormFactory;

if (args.Contains("--select"))
{
    await SelectRegressionTests.RunAsync();
    return;
}

if (args.Contains("--entry-paging"))
{
    await EntryPagingRegressionTests.RunAsync();
    return;
}

if (args.Contains("--catalog"))
{
    await FormCatalogRegressionTests.RunAsync();
    return;
}

if (args.Contains("--conversation"))
{
    await WorkflowConversationRegressionTests.RunAsync();
    return;
}
if (args.Contains("--management-approvers"))
{
    await ManagementApproverRegressionTests.RunAsync();
    return;
}
if (args.Contains("--workflow-actions"))
{
    await WorkflowActionRegressionTests.RunAsync();
    return;
}
if (args.Contains("--ordinary-upgrade"))
{
    await OrdinaryDraftUpgradeRegressionTests.RunAsync();
    return;
}

await FormCatalogRegressionTests.RunAsync();
await EntryPagingRegressionTests.RunAsync();
await OrdinaryDraftUpgradeRegressionTests.RunAsync();
await ManagementApproverRegressionTests.RunAsync();
await DurationRegressionTests.RunAsync();
if (args.Contains("--duration")) return;
await WorkflowActionRegressionTests.RunAsync();

await HandoffRegressionTests.RunAsync();
await WorkflowConversationRegressionTests.RunAsync();
if (args.Contains("--handoff"))
{
    return;
}

await SelectRegressionTests.RunAsync();

var services = new ServiceCollection();
var primaryNotifier = new FakeEmailNotifier();
services.AddBlazorWebFormsCore();
services.AddSingleton<IFormsRepository, FakeRepository>();
services.AddSingleton<ICurrentUserContext, FakeCurrentUserContext>();
services.AddSingleton<IEmailNotifier>(primaryNotifier);
services.AddSingleton<IFileStorage, FakeFileStorage>();
services.AddSingleton<IPdfExporter, FakePdfExporter>();
services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();

await using var provider = services.BuildServiceProvider();
var app = provider.GetRequiredService<FormsApplicationService>();
var serializer = provider.GetRequiredService<IFormDefinitionSerializer>();
var conditionEvaluator = provider.GetRequiredService<IConditionEvaluator>();
var repository = (FakeRepository)provider.GetRequiredService<IFormsRepository>();

await repository.SeedAsync();

// Run isolated unit tests for modules with least coverage
await IsolatedUnitTests.RunAllAsync();

var blankDefinition = BlazorWebForms.Core.Services.DemoFormFactory.CreateDefaultDefinition();
Assert(blankDefinition.Sections.Count == 1 && blankDefinition.Sections[0].Fields.Count == 0,
    "The builder default starts with one empty section.");

var definition = DemoFormFactory.CreateDefaultDefinition();
var json = serializer.Serialize(definition);
var roundTrip = serializer.Deserialize(json);
Assert(roundTrip.Sections.Count == definition.Sections.Count, "Definition round-trip preserves sections.");
Assert(roundTrip.SchemaVersion == FormDefinition.CurrentSchemaVersion, "Definition round-trip preserves current schema version.");

var groupedDefinition = new FormDefinition
{
    Sections =
    [
        new FormSectionDefinition
        {
            ShowTitle = false,
            TitleSize = SectionTitleSize.Large,
            TitleAlignment = SectionTitleAlignment.Center,
            Fields =
            [
                new FormFieldDefinition
                {
                    Id = "details",
                    Kind = FormFieldKind.Group,
                    IsCollapsible = true,
                    Fields =
                    [
                        new FormFieldDefinition { Id = "name", HideFromPdf = true },
                        new FormFieldDefinition
                        {
                            Id = "contacts",
                            Kind = FormFieldKind.Group,
                            Fields =
                            [
                                new FormFieldDefinition { Id = "email" },
                                new FormFieldDefinition { Id = "instructions", Kind = FormFieldKind.Custom, CustomKind = "information", IsCollapsible = true }
                            ]
                        }
                    ]
                }
            ]
        }
    ]
};
var groupedRoundTrip = serializer.Deserialize(serializer.Serialize(groupedDefinition));
Assert(groupedRoundTrip.EnumerateFields().Select(field => field.Id).SequenceEqual(["details", "name", "contacts", "email", "instructions"]),
    "Group hierarchy round-trips and enumerates recursively.");
Assert(groupedRoundTrip.Sections[0].Fields[0].Fields[0].HideFromPdf,
    "PDF visibility settings round-trip for nested fields.");
Assert(!groupedRoundTrip.Sections[0].ShowTitle && groupedRoundTrip.Sections[0].TitleSize == SectionTitleSize.Large
    && groupedRoundTrip.Sections[0].TitleAlignment == SectionTitleAlignment.Center && groupedRoundTrip.Sections[0].Fields[0].IsCollapsible
    && groupedRoundTrip.Sections[0].Fields[0].Fields[1].Fields[1].IsCollapsible,
    "Section title presentation and group and information collapsing round-trip.");
var pipedGroup = ResponsePipeHelper.ApplyPiping(groupedRoundTrip, new Dictionary<string, string?>()).Sections[0];
Assert(!pipedGroup.ShowTitle && pipedGroup.TitleSize == SectionTitleSize.Large
    && pipedGroup.TitleAlignment == SectionTitleAlignment.Center && pipedGroup.Fields[0].IsCollapsible
    && pipedGroup.Fields[0].Fields[1].Fields[1].IsCollapsible,
    "Response piping preserves section title presentation and group and information collapsing.");
Assert(groupedRoundTrip.Sections[0].EnumeratePdfFields().Select(field => field.Id).SequenceEqual(["details", "contacts", "email", "instructions"]),
    "PDF traversal includes collapsed groups and omits fields hidden from export.");
var conditionalGroup = groupedRoundTrip.Sections[0].Fields[0];
conditionalGroup.VisibilityCondition = "show-details=yes";
Assert(!VisibilityEvaluationHelper.EnumerateVisibleFields(conditionEvaluator, groupedRoundTrip.Sections[0], new Dictionary<string, string?>()).Any(),
    "A hidden group gates visibility of all nested fields.");
Assert(VisibilityEvaluationHelper.EnumerateVisibleFields(conditionEvaluator, groupedRoundTrip.Sections[0], new Dictionary<string, string?> { ["show-details"] = "yes" })
    .Select(field => field.Id).Contains("email"), "A visible group exposes visible nested fields.");
var hiddenGroup = groupedRoundTrip.Sections[0].Fields[0];
hiddenGroup.HideFromPdf = true;
Assert(!hiddenGroup.EnumerateFields().Any(field => groupedRoundTrip.Sections[0].EnumeratePdfFields().Contains(field)),
    "Hiding a group omits all of its descendants from PDF traversal.");

var legacyJson = """
{
  "title": "Legacy",
  "description": "No schema version",
  "sections": []
}
""";
var legacyDefinition = serializer.Deserialize(legacyJson);
Assert(legacyDefinition.SchemaVersion == FormDefinition.CurrentSchemaVersion, "Legacy definitions are upgraded on read.");
var legacyPresentation = serializer.Deserialize("{\"schemaVersion\":7,\"sections\":[{\"fields\":[{\"kind\":0}]}]}").Sections[0];
Assert(legacyPresentation.ShowTitle && legacyPresentation.TitleSize == SectionTitleSize.Default
    && legacyPresentation.TitleAlignment == SectionTitleAlignment.Left && !legacyPresentation.Fields[0].IsCollapsible,
    "Legacy definitions retain visible default-sized left-aligned titles and non-collapsible fields.");

var unsupportedSchemaBlocked = false;
try
{
    serializer.Deserialize("{\"schemaVersion\":999,\"title\":\"Future\",\"sections\":[]}");
}
catch (InvalidOperationException)
{
    unsupportedSchemaBlocked = true;
}
Assert(unsupportedSchemaBlocked, "Unsupported future schema versions are rejected.");

Assert(conditionEvaluator.IsVisible("needsHotel=yes", new Dictionary<string, string?> { ["needsHotel"] = "yes" }), "Condition evaluator matches field=value.");

var sectionRules = new VisibilityConditionDefinition
{
    Join = VisibilityJoinOperator.And,
    Rules =
    [
        new VisibilityRuleDefinition { FieldId = "department", Operator = VisibilityRuleOperator.Equals, Value = "finance" },
        new VisibilityRuleDefinition { FieldId = "comment", Operator = VisibilityRuleOperator.Contains, Value = "urgent" }
    ]
};
Assert(conditionEvaluator.IsVisible(sectionRules, new Dictionary<string, string?>
{
    ["department"] = "finance",
    ["comment"] = "needs urgent review"
}), "Structured AND rules evaluate visible when all rules pass.");

var fieldRules = new VisibilityConditionDefinition
{
    Join = VisibilityJoinOperator.Or,
    Rules =
    [
        new VisibilityRuleDefinition { FieldId = "status", Operator = VisibilityRuleOperator.NotEquals, Value = "closed" },
        new VisibilityRuleDefinition { FieldId = "notes", Operator = VisibilityRuleOperator.Empty }
    ]
};
Assert(conditionEvaluator.IsVisible(fieldRules, new Dictionary<string, string?> { ["status"] = "open" }), "Structured OR rules evaluate visible when one rule passes.");
Assert(!conditionEvaluator.IsVisible(fieldRules, new Dictionary<string, string?>
{
    ["status"] = "closed",
    ["notes"] = "has text"
}), "Structured OR rules evaluate hidden when no rules pass.");

var doesNotContainRules = new VisibilityConditionDefinition
{
    Join = VisibilityJoinOperator.And,
    Rules =
    [
        new VisibilityRuleDefinition { FieldId = "comment", Operator = VisibilityRuleOperator.NotContains, Value = "urgent" }
    ]
};
Assert(conditionEvaluator.IsVisible(doesNotContainRules, new Dictionary<string, string?> { ["comment"] = "routine follow-up" }), "NotContains rule evaluates visible when value does not include expected text.");
Assert(!conditionEvaluator.IsVisible(doesNotContainRules, new Dictionary<string, string?> { ["comment"] = "urgent escalation" }), "NotContains rule evaluates hidden when value includes expected text.");

var rankedContainsRule = new VisibilityConditionDefinition
{
    Join = VisibilityJoinOperator.And,
    Rules =
    [
        new VisibilityRuleDefinition { FieldId = "topPicks", Operator = VisibilityRuleOperator.Contains, Value = "blue" }
    ]
};
Assert(conditionEvaluator.IsVisible(rankedContainsRule, new Dictionary<string, string?> { ["topPicks"] = "[\"green\",\"blue\",\"red\"]" }), "Contains evaluates true when any ranked choice item contains the expected text.");

var rankedCrossBoundaryRule = new VisibilityConditionDefinition
{
    Join = VisibilityJoinOperator.And,
    Rules =
    [
        new VisibilityRuleDefinition { FieldId = "topPicks", Operator = VisibilityRuleOperator.Contains, Value = "een\",\"bl" }
    ]
};
Assert(!conditionEvaluator.IsVisible(rankedCrossBoundaryRule, new Dictionary<string, string?> { ["topPicks"] = "[\"green\",\"blue\",\"red\"]" }), "Contains evaluates per ranked choice item and does not match across serialized item boundaries.");
Assert(conditionEvaluator.IsVisible(new VisibilityConditionDefinition
{
    Join = VisibilityJoinOperator.And,
    Rules =
    [
        new VisibilityRuleDefinition { FieldId = "topPicks", Operator = VisibilityRuleOperator.NotContains, Value = "een\",\"bl" }
    ]
}, new Dictionary<string, string?> { ["topPicks"] = "[\"green\",\"blue\",\"red\"]" }), "NotContains evaluates per ranked choice item and allows cross-boundary text that is not in any single choice.");

var renderDefinition = new FormDefinition
{
    Title = "Render visibility test",
    Sections =
    [
        new FormSectionDefinition
        {
            Id = "s1",
            Title = "Visible section",
            Layout = new FormSectionLayoutDefinition { Columns = 3, Group = "primary" },
            VisibilityRules = new VisibilityConditionDefinition
            {
                Join = VisibilityJoinOperator.And,
                Rules =
                [
                    new VisibilityRuleDefinition { FieldId = "department", Operator = VisibilityRuleOperator.Equals, Value = "finance" }
                ]
            },
            Fields =
            [
                new FormFieldDefinition { Id = "department", Label = "Department" },
                new FormFieldDefinition
                {
                    Id = "managerNotes",
                    Label = "Manager notes",
                    Layout = new FormFieldLayoutDefinition { WidthHint = "TwoThirds", Group = "notes" },
                    VisibilityRules = new VisibilityConditionDefinition
                    {
                        Join = VisibilityJoinOperator.Or,
                        Rules =
                        [
                            new VisibilityRuleDefinition { FieldId = "priority", Operator = VisibilityRuleOperator.Equals, Value = "high" },
                            new VisibilityRuleDefinition { FieldId = "comment", Operator = VisibilityRuleOperator.Contains, Value = "urgent" }
                        ]
                    }
                }
            ]
        },
        new FormSectionDefinition
        {
            Id = "s2",
            Title = "Hidden section",
            VisibilityRules = new VisibilityConditionDefinition
            {
                Join = VisibilityJoinOperator.And,
                Rules =
                [
                    new VisibilityRuleDefinition { FieldId = "department", Operator = VisibilityRuleOperator.Equals, Value = "legal" }
                ]
            },
            Fields = [new FormFieldDefinition { Id = "legalOnly", Label = "Legal only" }]
        }
    ]
};

var renderAnswers = new Dictionary<string, string?>
{
    ["department"] = "finance",
    ["priority"] = "low",
    ["comment"] = "urgent escalation"
};

var visibleSections = renderDefinition.Sections
    .Where(s => conditionEvaluator.IsVisible(s.VisibilityRules, renderAnswers))
    .ToList();
Assert(visibleSections.Count == 1 && visibleSections[0].Id == "s1", "Section-level conditional rendering shows only matching sections.");

var visibleFields = visibleSections[0].Fields
    .Where(f => conditionEvaluator.IsVisible(f.VisibilityRules, renderAnswers))
    .Select(f => f.Id)
    .ToList();
Assert(visibleFields.Contains("department") && visibleFields.Contains("managerNotes"), "Field-level conditional rendering shows matching fields.");

Assert(FormLayoutResolver.ResolveSectionColumns(visibleSections[0]) == 3, "Section layout columns resolve from metadata.");
Assert(FormLayoutResolver.ResolveFieldWidthHint(visibleSections[0].Fields.First(f => f.Id == "managerNotes")) == "TwoThirds", "Field width hint resolves from metadata.");
Assert(FormLayoutResolver.ResolveSectionColumns(new FormSectionDefinition { Layout = new FormSectionLayoutDefinition { Columns = 12 } }) == 4, "Section layout columns use safe upper fallback.");
Assert(FormLayoutResolver.ResolveSectionColumns(new FormSectionDefinition { Layout = new FormSectionLayoutDefinition { Columns = 0 } }) == 1, "Section layout columns use safe lower fallback.");
Assert(FormLayoutResolver.ResolveFieldWidthHint(new FormFieldDefinition { Layout = new FormFieldLayoutDefinition { WidthHint = "INVALID" } }) == "Auto", "Field width hint uses safe fallback for unknown values.");

foreach (var (columns, expected) in new[] { (1, 12), (2, 6), (3, 4), (4, 3), (0, 12), (12, 3) })
{
    var section = new FormSectionDefinition { Layout = new FormSectionLayoutDefinition { Columns = columns } };
    Assert(FormLayoutResolver.ResolveFieldGridColumns(new FormFieldDefinition(), section) == expected, $"Automatic grid width for {columns} columns.");
    foreach (var (hint, width) in new[] { ("Half", 6), ("Third", 4), ("TwoThirds", 8), ("Full", 12), ("INVALID", expected) })
    {
        var field = new FormFieldDefinition { Layout = new FormFieldLayoutDefinition { WidthHint = hint } };
        Assert(FormLayoutResolver.ResolveFieldGridColumns(field, section) == width, $"Grid width for {hint} with {columns} columns.");
    }
}

foreach (var units in Enumerable.Range(1, 12))
{
    var field = new FormFieldDefinition { Layout = new FormFieldLayoutDefinition { WidthHint = units.ToString() } };
    Assert(FormLayoutResolver.ResolveFieldGridColumns(field, new FormSectionDefinition()) == units, $"Numeric field width {units}.");
    Assert(FormLayoutResolver.ResolveFieldWidthHint(field) == units.ToString(), $"Numeric field hint {units}.");
}
Assert(FormLayoutResolver.NormalizeWidthHint("twoThirds") == "8", "Legacy hints convert to numeric widths.");
Assert(FormLayoutResolver.NormalizeWidthHint("13") == "Auto", "Invalid numeric widths fall back to auto.");
var fillField = new FormFieldDefinition { Layout = new FormFieldLayoutDefinition { WidthHint = " fill " } };
var halfField = new FormFieldDefinition { Layout = new FormFieldLayoutDefinition { WidthHint = "6" } };
var fullField = new FormFieldDefinition { Layout = new FormFieldLayoutDefinition { WidthHint = "12" } };
var layoutSection = new FormSectionDefinition();
Assert(FormLayoutResolver.NormalizeWidthHint(fillField.Layout.WidthHint) == "Fill", "Fill hint normalizes case and whitespace.");
Assert(FormLayoutResolver.ResolveFieldWidthHint(fillField) == "Fill", "Fill hint resolves from metadata.");
var fillJson = System.Text.Json.JsonSerializer.Serialize(fillField);
Assert(FormLayoutResolver.IsFillWidth(System.Text.Json.JsonSerializer.Deserialize<FormFieldDefinition>(fillJson)!), "Fill hint survives serialization.");
Assert(FormLayoutResolver.ResolveFieldGridRowWidths([fillField], layoutSection).SequenceEqual([12]), "Fill occupies the entire row when the other field is hidden.");
Assert(FormLayoutResolver.ResolveFieldGridRowWidths([fillField, halfField], layoutSection).SequenceEqual([6, 6]), "Fill shares the row with a visible half-width field.");
Assert(FormLayoutResolver.ResolveFieldGridRowWidths([halfField, fillField], layoutSection).SequenceEqual([6, 6]), "Fill works after a fixed-width field.");
Assert(FormLayoutResolver.ResolveFieldGridRowWidths([fillField, fillField, halfField], layoutSection).SequenceEqual([3, 3, 6]), "Fill fields share remaining row width.");
Assert(FormLayoutResolver.ResolveFieldGridRowWidths([fillField, fillField, new FormFieldDefinition { Layout = new FormFieldLayoutDefinition { WidthHint = "5" } }], layoutSection).SequenceEqual([4, 3, 5]), "Indivisible remaining space is distributed in whole PDF units.");
Assert(FormLayoutResolver.ResolveFieldGridRowWidths([fillField, fullField, fillField], layoutSection).SequenceEqual([12, 12, 12]), "Full-width fields wrap before and after Fill.");
Assert(FormLayoutResolver.ResolveFieldGridRowWidths([halfField, halfField, fillField], layoutSection).SequenceEqual([6, 6, 12]), "Fill starts a new row when the previous row is full.");
Assert(FormLayoutResolver.ResolveFieldGridRowWidths([], layoutSection).Count == 0, "Empty rows have no widths.");
var repeatableField = new FormFieldDefinition { RepeatableColumnsPerItem = 3 };
var repeatableColumn = new RepeatableListColumnDefinition();
Assert(FormLayoutResolver.ResolveRepeatableColumnWidth(repeatableColumn, repeatableField) == 4, "Automatic repeatable width follows columns per item.");
repeatableColumn.WidthUnits = 7;
Assert(FormLayoutResolver.ResolveRepeatableColumnWidth(repeatableColumn, repeatableField) == 7, "Explicit repeatable width overrides the automatic layout.");
var repeatableJson = System.Text.Json.JsonSerializer.Serialize(repeatableColumn);
Assert(System.Text.Json.JsonSerializer.Deserialize<RepeatableListColumnDefinition>(repeatableJson)?.WidthUnits == 7, "Repeatable width survives serialization.");

var localizedDefinition = DemoFormFactory.CreateDefaultDefinition();
localizedDefinition.DefaultCulture = "en-US";
localizedDefinition.Title = "Travel request";
localizedDefinition.Description = "Default description";
localizedDefinition.LocalizedTitles["fr-FR"] = "Demande de voyage";
localizedDefinition.LocalizedDescriptions["fr"] = "Description francaise";
localizedDefinition.Sections[0].LocalizedTitles["fr-FR"] = "Details de la demande";
localizedDefinition.Sections[0].LocalizedDescriptions["fr-FR"] = "Informations principales";
localizedDefinition.Sections[0].Fields[0].LocalizedLabels["fr-FR"] = "Nom de l'employe";
localizedDefinition.Sections[0].Fields[0].LocalizedPlaceholders["fr"] = "Entrez le nom";
localizedDefinition.Sections[0].Fields[0].LocalizedHelpTexts["fr-FR"] = "Aide locale";
localizedDefinition.Sections[0].Fields[0].LocalizedValidationHints["fr-FR"] = "Format attendu";
localizedDefinition.Sections[0].Fields[3].Options[0].LocalizedLabels["fr-FR"] = "Oui";

Assert(FormLocalizationResolver.ResolveText(localizedDefinition.Title, localizedDefinition.LocalizedTitles, "fr-FR", localizedDefinition.DefaultCulture) == "Demande de voyage", "Localization resolver picks exact culture value.");
Assert(FormLocalizationResolver.ResolveText(localizedDefinition.Description, localizedDefinition.LocalizedDescriptions, "fr-CA", localizedDefinition.DefaultCulture) == "Description francaise", "Localization resolver falls back to language code.");
Assert(FormLocalizationResolver.ResolveText("fallback", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "fr-FR", localizedDefinition.DefaultCulture) == "fallback", "Localization resolver returns base text when no localization exists.");

var localizedForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Localized form",
    Description = "Localization draft",
    Slug = "localized-form",
    AccessMode = FormAccessMode.Public,
    Definition = localizedDefinition
});

var localizedBuilderState = await app.GetBuilderStateAsync(localizedForm.Id);
Assert(localizedBuilderState.Form.DraftDefinition.DefaultCulture == "en-US", "Default culture persists in draft definition.");
Assert(localizedBuilderState.Form.DraftDefinition.LocalizedTitles.TryGetValue("fr-FR", out var frTitle) && frTitle == "Demande de voyage", "Form localized title persists in draft definition.");
Assert(localizedBuilderState.Form.DraftDefinition.Sections[0].LocalizedTitles.TryGetValue("fr-FR", out var frSectionTitle) && frSectionTitle == "Details de la demande", "Section localized title persists in draft definition.");
Assert(localizedBuilderState.Form.DraftDefinition.Sections[0].Fields[0].LocalizedLabels.TryGetValue("fr-FR", out var frLabel) && frLabel == "Nom de l'employe", "Field localized label persists in draft definition.");
Assert(localizedBuilderState.Form.DraftDefinition.Sections[0].Fields[3].Options[0].LocalizedLabels.TryGetValue("fr-FR", out var frOptionLabel) && frOptionLabel == "Oui", "Option localized label persists in draft definition.");

var localizedVersion = await app.PublishAsync(localizedForm.Id);
var localizedSnapshot = serializer.Deserialize(localizedVersion.DefinitionJson);
Assert(localizedSnapshot.LocalizedTitles.TryGetValue("fr-FR", out var snapshotTitle) && snapshotTitle == "Demande de voyage", "Published snapshot preserves form localized title.");
Assert(localizedSnapshot.Sections[0].Fields[0].LocalizedPlaceholders.TryGetValue("fr", out var snapshotPlaceholder) && snapshotPlaceholder == "Entrez le nom", "Published snapshot preserves localized field placeholder.");

// Test: Invalid default culture is rejected
var invalidCultureDefinition = DemoFormFactory.CreateDefaultDefinition();
invalidCultureDefinition.DefaultCulture = "invalid-culture";
var invalidDefaultCultureBlocked = false;
string? invalidCultureError = null;
try
{
    await app.SaveDraftAsync(new SaveDraftRequest
    {
        Name = "Invalid culture form",
        Description = "Should fail save",
        Slug = "invalid-culture-form",
        AccessMode = FormAccessMode.Public,
        Definition = invalidCultureDefinition
    });
}
catch (InvalidOperationException ex)
{
    invalidDefaultCultureBlocked = true;
    invalidCultureError = ex.Message;
}
Assert(invalidDefaultCultureBlocked, "Save draft blocks invalid default culture.");
Assert(invalidCultureError?.Contains("not a valid culture") == true, $"Invalid culture error message is descriptive: {invalidCultureError}");

// Test: Invalid culture in localized titles is also rejected
var invalidLocalizedCulture = DemoFormFactory.CreateDefaultDefinition();
invalidLocalizedCulture.LocalizedTitles["xyz-XYZ"] = "Invalid culture form title";
var invalidLocalizedBlocked = false;
try
{
    await app.SaveDraftAsync(new SaveDraftRequest
    {
        Name = "Invalid localized culture form",
        Description = "Should fail save",
        Slug = "invalid-localized-culture-form",
        AccessMode = FormAccessMode.Public,
        Definition = invalidLocalizedCulture
    });
}
catch (InvalidOperationException ex)
{
    invalidLocalizedBlocked = true;
    invalidCultureError = ex.Message;
}
Assert(invalidLocalizedBlocked, "Save draft blocks invalid culture in localized titles.");
Assert(invalidCultureError?.Contains("not a valid culture") == true, $"Invalid localized culture error is descriptive: {invalidCultureError}");

var brandingDefinition = DemoFormFactory.CreateDefaultDefinition();
brandingDefinition.Branding.LogoUrl = "https://cdn.example.com/logo.png";
brandingDefinition.Branding.LogoFileRef = "assets/branding/logo.png";
brandingDefinition.Branding.HeroImageUrl = "https://cdn.example.com/hero.jpg";
brandingDefinition.Branding.HeroImageFileRef = "assets/branding/hero.jpg";
brandingDefinition.Branding.AccentColor = "#1a2b3c";
brandingDefinition.Branding.SurfaceColor = "#fefefe";
brandingDefinition.Branding.TextColor = "#101820";
brandingDefinition.Branding.ButtonRadius = "12px";
brandingDefinition.Branding.HeroText = "  Branded hero text  ";

var brandingForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Branding form",
    Description = "Branding draft",
    Slug = "branding-form",
    AccessMode = FormAccessMode.Public,
    Definition = brandingDefinition
});

var brandingState = await app.GetBuilderStateAsync(brandingForm.Id);
var persistedBranding = brandingState.Form.DraftDefinition.Branding;
Assert(persistedBranding.AccentColor == "#1a2b3c", "Branding accent color persists and is normalized.");
Assert(persistedBranding.SurfaceColor == "#fefefe", "Branding surface color persists and is normalized.");
Assert(persistedBranding.TextColor == "#101820", "Branding text color persists and is normalized.");
Assert(persistedBranding.ButtonRadius == "12px", "Branding button radius persists.");
Assert(persistedBranding.HeroText == "Branded hero text", "Branding hero text is trimmed on save.");

var brandingVersion = await app.PublishAsync(brandingForm.Id);
var brandingSnapshot = serializer.Deserialize(brandingVersion.DefinitionJson);
Assert(brandingSnapshot.Branding.HeroImageUrl == "https://cdn.example.com/hero.jpg", "Branding hero image URL is preserved in published snapshot.");
Assert(brandingSnapshot.Branding.LogoFileRef == "assets/branding/logo.png", "Branding logo file reference is preserved in published snapshot.");

var invalidBrandingDefinition = DemoFormFactory.CreateDefaultDefinition();
invalidBrandingDefinition.Branding.AccentColor = "red";
var invalidBrandingBlocked = false;
try
{
    await app.SaveDraftAsync(new SaveDraftRequest
    {
        Name = "Invalid branding form",
        Description = "Should fail save",
        Slug = "invalid-branding-form",
        AccessMode = FormAccessMode.Public,
        Definition = invalidBrandingDefinition
    });
}
catch (InvalidOperationException)
{
    invalidBrandingBlocked = true;
}
Assert(invalidBrandingBlocked, "Save draft blocks invalid branding color tokens.");

var invalidAssetDefinition = DemoFormFactory.CreateDefaultDefinition();
invalidAssetDefinition.Branding.LogoUrl = "javascript:alert(1)";
var invalidAssetBlocked = false;
try
{
    await app.SaveDraftAsync(new SaveDraftRequest
    {
        Name = "Invalid asset form",
        Description = "Should fail save",
        Slug = "invalid-asset-form",
        AccessMode = FormAccessMode.Public,
        Definition = invalidAssetDefinition
    });
}
catch (InvalidOperationException)
{
    invalidAssetBlocked = true;
}
Assert(invalidAssetBlocked, "Save draft blocks invalid branding asset URLs.");

var form = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Core test form",
    Description = "Draft",
    Slug = "core-test",
    Definition = definition,
    AccessMode = FormAccessMode.Public
});

var version = await app.PublishAsync(form.Id);
Assert(version.VersionNumber == 1, "Publishing creates version 1.");

var invalidRegexDefinition = DemoFormFactory.CreateDefaultDefinition();
invalidRegexDefinition.Sections[0].Fields[0].RegexPattern = "[";
var invalidRegexForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Invalid regex form",
    Description = "Should fail publish",
    Slug = "invalid-regex-form",
    Definition = invalidRegexDefinition,
    AccessMode = FormAccessMode.Public
});
var invalidRegexPublishBlocked = false;
try
{
    await app.PublishAsync(invalidRegexForm.Id);
}
catch (InvalidOperationException)
{
    invalidRegexPublishBlocked = true;
}
Assert(invalidRegexPublishBlocked, "Publish blocks invalid regex patterns in draft definition.");

var brokenConditionDefinition = DemoFormFactory.CreateDefaultDefinition();
brokenConditionDefinition.Sections[0].Fields[0].VisibilityCondition = "unknownField=yes";
var brokenConditionForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Broken condition form",
    Description = "Should fail publish",
    Slug = "broken-condition-form",
    Definition = brokenConditionDefinition,
    AccessMode = FormAccessMode.Public
});
var brokenConditionPublishBlocked = false;
try
{
    await app.PublishAsync(brokenConditionForm.Id);
}
catch (InvalidOperationException)
{
    brokenConditionPublishBlocked = true;
}
Assert(brokenConditionPublishBlocked, "Publish blocks visibility conditions that reference unknown fields.");

var consistencyDefinition = DemoFormFactory.CreateDefaultDefinition();
consistencyDefinition.Sections.Reverse();
consistencyDefinition.Sections[0].VisibilityCondition = "employeeName=Jordan";
consistencyDefinition.Sections[0].VisibilityRules = new VisibilityConditionDefinition
{
    Join = VisibilityJoinOperator.And,
    Rules =
    [
        new VisibilityRuleDefinition { FieldId = "employeeName", Operator = VisibilityRuleOperator.Equals, Value = "Jordan" },
        new VisibilityRuleDefinition { FieldId = "destination", Operator = VisibilityRuleOperator.Contains, Value = "sea" }
    ]
};
consistencyDefinition.Sections[0].Fields.Reverse();
var consistentField = consistencyDefinition.Sections[0].Fields[0];
consistentField.Placeholder = "Type notes";
consistentField.HelpText = "Include budget context.";
consistentField.RegexPattern = "^[A-Za-z0-9 ,.?!-]+$";
consistentField.DefaultValue = "Default note";
consistentField.ValidationHint = "Use letters, numbers, punctuation.";
consistentField.VisibilityCondition = "needsHotel=yes";
consistentField.VisibilityRules = new VisibilityConditionDefinition
{
    Join = VisibilityJoinOperator.Or,
    Rules =
    [
        new VisibilityRuleDefinition { FieldId = "needsHotel", Operator = VisibilityRuleOperator.Equals, Value = "yes" },
        new VisibilityRuleDefinition { FieldId = "hotelNotes", Operator = VisibilityRuleOperator.Empty }
    ]
};
consistentField.Options =
[
    new FormFieldOption { Value = "alpha", Label = "Alpha" },
    new FormFieldOption { Value = "beta", Label = "Beta" }
];

var consistencyForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Consistency form",
    Description = "Draft consistency checks",
    Slug = "consistency-form",
    AccessMode = FormAccessMode.Public,
    Definition = consistencyDefinition
});

var consistencyBuilderState = await app.GetBuilderStateAsync(consistencyForm.Id);
var persistedSection = consistencyBuilderState.Form.DraftDefinition.Sections[0];
var persistedField = persistedSection.Fields[0];
Assert(persistedSection.VisibilityCondition == "employeeName=Jordan", "Section visibility condition persists with draft save.");
Assert(persistedSection.VisibilityRules is not null && persistedSection.VisibilityRules.Rules.Count == 2, "Section structured visibility rules persist with draft save.");
Assert(persistedField.Placeholder == "Type notes", "Field placeholder persists with draft save.");
Assert(persistedField.HelpText == "Include budget context.", "Field help text persists with draft save.");
Assert(persistedField.RegexPattern == "^[A-Za-z0-9 ,.?!-]+$", "Field regex pattern persists with draft save.");
Assert(persistedField.DefaultValue == "Default note", "Field default value persists with draft save.");
Assert(persistedField.ValidationHint == "Use letters, numbers, punctuation.", "Field validation hint persists with draft save.");
Assert(persistedField.VisibilityCondition == "needsHotel=yes", "Field visibility condition persists with draft save.");
Assert(persistedField.VisibilityRules is not null && persistedField.VisibilityRules.Join == VisibilityJoinOperator.Or && persistedField.VisibilityRules.Rules.Count == 2, "Field structured visibility rules persist with draft save.");
Assert(persistedField.Options.Count == 2 && persistedField.Options[0].Value == "alpha" && persistedField.Options[1].Value == "beta", "Field options persist in order with draft save.");

var consistencyVersion = await app.PublishAsync(consistencyForm.Id);
var snapshotDefinition = serializer.Deserialize(consistencyVersion.DefinitionJson);
var snapshotSectionRules = snapshotDefinition.Sections[0].VisibilityRules;
var snapshotFieldRules = snapshotDefinition.Sections[0].Fields[0].VisibilityRules;
Assert(snapshotSectionRules is not null && snapshotSectionRules.Rules.Count == 2, "Published snapshot preserves section structured visibility rules.");
Assert(snapshotFieldRules is not null && snapshotFieldRules.Rules.Count == 2, "Published snapshot preserves field structured visibility rules.");

var quoteStored = await app.StoreFileAsync(new FileUploadRequest
{
    FileName = "quote.pdf",
    ContentType = "application/pdf",
    Content = "quote-pdf"u8.ToArray()
});
var receiptStored = await app.StoreFileAsync(new FileUploadRequest
{
    FileName = "receipt.pdf",
    ContentType = "application/pdf",
    Content = "receipt-pdf"u8.ToArray()
});

repository.DetachedEntries = true;
var entry = await app.SubmitEntryAsync(form.Id, new SubmitEntryRequest
{
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Jordan",
        ["destination"] = "Denver"
    },
    Approvers =
    [
        new ApproverInput { Name = "Lead", Email = "lead@example.com" }
    ],
    Files =
    [
        new SubmittedFileInput
        {
            FieldId = "receiptUpload",
            File = quoteStored
        },
        new SubmittedFileInput
        {
            FieldId = "receiptUpload",
            File = receiptStored
        }
    ]
});

Assert(entry.Status == EntryStatus.NeedsApproval, "Submission with approver enters approval state.");
Assert(entry.Revisions.Count == 1, "Initial submission creates revision 1.");
Assert(entry.Files.Count == 2, "Submission stores multiple files for same field.");
Assert(entry.Files.All(file => file.RevisionNumber == 1), "Initial submission stores file revision linkage metadata.");
Assert(entry.Files.All(file => file.UploadedByUserId != Guid.Empty), "Initial submission stores file uploader user id metadata.");
Assert(entry.Files.All(file => !string.IsNullOrWhiteSpace(file.UploadedByEmail)), "Initial submission stores file uploader email metadata.");
Assert(entry.Files.All(file => file.Sha256.Length == 64), "Initial submission stores file hash metadata.");
Assert(entry.Answers.TryGetValue("receiptUpload", out var uploadedFilesAnswer) && uploadedFilesAnswer == "quote.pdf, receipt.pdf", "Submission answer stores joined file names for multi-file field.");
Assert(primaryNotifier.AssignedNotificationKeys.Contains($"assigned:{entry.Id}:{entry.ApprovalSteps[0].Id}"), "Submission triggers approver assignment notification with idempotency key.");
var fakeTelemetry = (FakeOperationalTelemetry)provider.GetRequiredService<IOperationalTelemetry>();
Assert(fakeTelemetry.UploadSuccessCount > 0, "Telemetry mock captures upload success events in core flow.");

var revised = await app.ReviseEntryAsync(entry.Id, new Dictionary<string, string?>
{
    ["employeeName"] = "Jordan",
    ["destination"] = "Seattle"
});
Assert(revised.Revisions.Count == 2, "Revision appends history instead of overwrite.");
Assert(revised.Status == EntryStatus.NeedsApproval, $"Revision preserves the pending approval state; actual: {revised.Status}.");

var overwriteDefinition = DemoFormFactory.CreateDefaultDefinition();
var overwriteForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Overwrite test form",
    Description = "Overwrite policy",
    Slug = "overwrite-test",
    Definition = overwriteDefinition,
    AccessMode = FormAccessMode.Public,
    EditMode = SubmissionEditMode.OverwriteLatest
});
await app.PublishAsync(overwriteForm.Id);

var overwriteEntry = await app.SubmitEntryAsync(overwriteForm.Id, new SubmitEntryRequest
{
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Morgan",
        ["destination"] = "Austin"
    }
});

var overwriteRevised = await app.ReviseEntryAsync(overwriteEntry.Id, new Dictionary<string, string?>
{
    ["employeeName"] = "Morgan",
    ["destination"] = "Chicago"
});

Assert(overwriteRevised.Revisions.Count == 1, "Overwrite mode keeps a single latest revision.");
Assert(overwriteRevised.Answers.TryGetValue("destination", out var overwriteDestination) && overwriteDestination == "Chicago", "Overwrite mode replaces current answers with latest edit.");

var draftSaved = await app.SaveDraftSubmissionAsync(form.Id, new SaveDraftSubmissionRequest
{
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Jordan",
        ["destination"] = "Boston"
    },
    Approvers =
    [
        new ApproverInput { Name = "Draft Approver", Email = "draft-approver@example.com" }
    ],
    Files =
    [
        new SubmittedFileInput
        {
            FieldId = "receiptUpload",
            File = quoteStored
        }
    ]
});
Assert(draftSaved.Status == EntryStatus.Draft, "Save draft creates draft entry state.");

var resumedDraft = await app.GetDraftSubmissionAsync(form.Id);
Assert(resumedDraft is not null && resumedDraft.Id == draftSaved.Id, "Draft resume returns current user's latest draft for form.");

var draftUpdated = await app.SaveDraftSubmissionAsync(form.Id, new SaveDraftSubmissionRequest
{
    DraftEntryId = draftSaved.Id,
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Jordan",
        ["destination"] = "Miami"
    },
    Approvers =
    [
        new ApproverInput { Name = "Draft Approver", Email = "draft-approver@example.com" }
    ],
    Files =
    [
        new SubmittedFileInput
        {
            FieldId = "receiptUpload",
            File = receiptStored
        }
    ]
});
Assert(draftUpdated.Id == draftSaved.Id && draftUpdated.Revisions.Count >= 2, "Save draft updates existing draft and appends revision history.");
Assert(draftUpdated.Files.All(file => file.RevisionNumber == draftUpdated.Revisions.Count), "Draft file metadata records revision linkage.");
Assert(draftUpdated.Files.All(file => file.UploadedByUserId != Guid.Empty && !string.IsNullOrWhiteSpace(file.UploadedByEmail)), "Draft file metadata stores uploader identity.");
Assert(draftUpdated.Files.All(file => !string.IsNullOrWhiteSpace(file.Sha256)), "Draft file metadata stores file hash.");

var finalizedFromDraft = await app.SubmitEntryAsync(form.Id, new SubmitEntryRequest
{
    DraftEntryId = draftSaved.Id,
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Jordan",
        ["destination"] = "Miami"
    },
    Approvers =
    [
        new ApproverInput { Name = "Draft Approver", Email = "draft-approver@example.com" }
    ]
});
Assert(finalizedFromDraft.Status == EntryStatus.NeedsApproval, "Final submit can transition a draft to submitted workflow.");
Assert(finalizedFromDraft.Files.Count == draftUpdated.Files.Count && finalizedFromDraft.Files.All(file => draftUpdated.Files.Any(prior => prior.Id == file.Id && prior.RevisionNumber == file.RevisionNumber)), "Submitted files preserve their original upload revision linkage.");

var staleDraftStoredFile = await app.StoreFileAsync(new FileUploadRequest
{
    FileName = "stale-draft.txt",
    ContentType = "text/plain",
    Content = "stale"u8.ToArray()
});
var staleDraft = await app.SaveDraftSubmissionAsync(form.Id, new SaveDraftSubmissionRequest
{
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Jordan",
        ["destination"] = "Archive"
    },
    Files =
    [
        new SubmittedFileInput
        {
            FieldId = "receiptUpload",
            File = staleDraftStoredFile
        }
    ]
});
staleDraft.SubmittedUtc = DateTimeOffset.UtcNow.Subtract(TimeSpan.FromDays(15));
await repository.SaveEntryAsync(staleDraft);

var cleanupResult = await app.CleanupStaleDraftFilesAsync(TimeSpan.FromDays(7));
Assert(cleanupResult.DeletedDraftEntries >= 1, "Stale draft cleanup removes old draft entries.");
Assert(cleanupResult.DeletedFiles == 0, "Stale draft cleanup does not delete potentially in-use files.");
await using (var retainedDraftFile = await provider.GetRequiredService<IFileStorage>().OpenReadAsync(staleDraftStoredFile.RelativePath))
{
    Assert(retainedDraftFile.Length == staleDraftStoredFile.Length, "Draft attachment bytes remain available after cleanup.");
}

var exportedPdf = await app.ExportEntryPdfAsync(entry.Id);
Assert(exportedPdf.ContentType == "application/pdf", "Entry PDF export returns PDF content type.");
Assert(exportedPdf.Content.Length > 0, "Entry PDF export returns bytes.");
var exportedPdfText = System.Text.Encoding.UTF8.GetString(exportedPdf.Content);
Assert(exportedPdfText.Contains("ANSWERS", StringComparison.Ordinal), "Entry PDF export includes answer section.");
Assert(exportedPdfText.Contains("APPROVAL AUDIT", StringComparison.Ordinal), "Entry PDF export includes approval audit section.");

var approved = await app.ApproveStepAsync(entry.Id, revised.ApprovalSteps[0].Id, "Lead");
Assert(approved.Status == EntryStatus.Approved, "Final approval marks entry approved.");
Assert(primaryNotifier.ApprovedEntryIds.Contains(entry.Id), "Approved entry notification is sent.");

var openedFile = await app.OpenEntryFileAsync(entry.Id, entry.Files[0].Id);
using (openedFile.Content)
using (var openedReader = new StreamReader(openedFile.Content))
{
    var openedContent = await openedReader.ReadToEndAsync();
    Assert(!string.IsNullOrWhiteSpace(openedContent), "Authorized file download returns stored content.");
}

repository.DetachedEntries = true;
var workflowForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Workflow form",
    Description = "Reject/resubmit",
    Slug = "workflow-form",
    AccessMode = FormAccessMode.Public,
    Definition = DemoFormFactory.CreateDefaultDefinition()
});
await app.PublishAsync(workflowForm.Id);

var workflowEntry = await app.SubmitEntryAsync(workflowForm.Id, new SubmitEntryRequest
{
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Case",
        ["destination"] = "Berlin"
    },
    Approvers =
    [
        new ApproverInput { Name = "Step1", Email = "step1@example.com" },
        new ApproverInput { Name = "Step2", Email = "step2@example.com" }
    ]
});

var outOfOrderBlocked = false;
try
{
    await app.ApproveStepAsync(workflowEntry.Id, workflowEntry.ApprovalSteps.OrderByDescending(s => s.Order).First().Id, "Late");
}
catch (InvalidOperationException)
{
    outOfOrderBlocked = true;
}
Assert(outOfOrderBlocked, "Approval workflow blocks out-of-order step transitions.");

var rejected = await app.RejectStepAsync(workflowEntry.Id, workflowEntry.ApprovalSteps.OrderBy(s => s.Order).First().Id, "Missing policy details");
Assert(rejected.Status == EntryStatus.Rejected, "Reject step moves entry to rejected status.");
Assert(primaryNotifier.RejectedEntryIds.Contains(workflowEntry.Id), "Rejected entry notification is sent.");
Assert(rejected.ApprovalSteps.First(s => s.Order == 1).Status == ApprovalStepStatus.Rejected, "Rejected step status is persisted.");
Assert(rejected.ApprovalAuditTrail.Any(a => a.Action == ApprovalAuditAction.StepRejected && !string.IsNullOrWhiteSpace(a.Reason)), "Reject step appends audit event with reason.");

var postRejectApproveBlocked = false;
try
{
    await app.ApproveStepAsync(rejected.Id, rejected.ApprovalSteps.OrderBy(s => s.Order).Last().Id, "Should fail");
}
catch (InvalidOperationException)
{
    postRejectApproveBlocked = true;
}
Assert(postRejectApproveBlocked, "Approval is blocked after entry reaches rejected terminal state.");

var resubmitted = await app.ResubmitEntryAsync(rejected.Id, new ResubmitEntryRequest
{
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Case",
        ["destination"] = "Rome"
    },
    Approvers =
    [
        new ApproverInput { Name = "Resubmitted Step", Email = "step1@example.com" }
    ]
});
Assert(resubmitted.Status == EntryStatus.NeedsApproval, "Resubmission transitions entry back to review state.");
Assert(resubmitted.ApprovalSteps.Count == 1 && resubmitted.ApprovalSteps[0].Status == ApprovalStepStatus.Pending, "Resubmission resets approval steps to new pending workflow.");
Assert(resubmitted.ApprovalAuditTrail.Any(a => a.Action == ApprovalAuditAction.Resubmitted), "Resubmission appends audit event.");

var approvedAfterResubmission = await app.ApproveStepAsync(resubmitted.Id, resubmitted.ApprovalSteps[0].Id, "Manager Sign");
Assert(approvedAfterResubmission.ApprovalAuditTrail.Any(a => a.Action == ApprovalAuditAction.StepApproved && !string.IsNullOrWhiteSpace(a.Signature)), "Approve step appends audit event with signature.");

var auditTrail = approvedAfterResubmission.ApprovalAuditTrail.OrderBy(a => a.OccurredUtc).ToList();
Assert(auditTrail.Count >= 3, "Approval audit trail keeps append-only event history.");
Assert(auditTrail[0].OccurredUtc <= auditTrail[^1].OccurredUtc, "Approval audit trail events are sortable by timestamp.");

var dashboard = await app.GetDashboardAsync();
Assert(dashboard.CurrentUser.IsAuthenticated, "Dashboard includes authenticated current user profile.");

var pagedCoreEntries = await app.QueryEntriesAsync(new EntryQueryOptions
{
    FormId = form.Id,
    Limit = 2
});
Assert(pagedCoreEntries.Count <= 2, "Core query options apply limit for large datasets.");

var largeForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Large form",
    Description = "Performance regression checks.",
    Slug = "large-form-core",
    Definition = BuildLargeDefinition(12, 25),
    AccessMode = FormAccessMode.Public
});
var largeVersion = await app.PublishAsync(largeForm.Id);
var largePublished = await app.GetPublishedFormAsync(largeForm.Publication.Slug);
Assert(largePublished is not null && largePublished.Definition.Sections.Count == 12, "Large-form metadata remains loadable under baseline sizing.");
Assert(!string.IsNullOrWhiteSpace(largeVersion.DefinitionJson), "Large-form publish snapshot is generated for regression checks.");

var fallback = FormLocalizationResolver.ResolveText(
    "base-text",
    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
    "ar-SA",
    "en-US");
Assert(fallback == "base-text", "Localization fallback returns base text when translation is unavailable.");

var detail = await app.GetEntryDetailAsync(entry.Id);
Assert(detail is not null && detail.CanView, "Authorized user can view entry detail.");

// negative authorization checks
services = new ServiceCollection();
services.AddBlazorWebFormsCore();
services.AddSingleton<IFormsRepository>(repository);
services.AddSingleton<ICurrentUserContext, FakeAnonymousCurrentUserContext>();
services.AddSingleton<IEmailNotifier>(new FakeEmailNotifier());
services.AddSingleton<IFileStorage, FakeFileStorage>();
services.AddSingleton<IPdfExporter, FakePdfExporter>();
services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();

await using var anonymousProvider = services.BuildServiceProvider();
var anonymousApp = anonymousProvider.GetRequiredService<FormsApplicationService>();

var threwOnBuilder = false;
try
{
    await anonymousApp.GetBuilderStateAsync(form.Id);
}
catch (InvalidOperationException)
{
    threwOnBuilder = true;
}
Assert(threwOnBuilder, "Anonymous user cannot access builder state.");

var anonymousDetail = await anonymousApp.GetEntryDetailAsync(entry.Id);
Assert(anonymousDetail is null, "Anonymous user cannot view entry detail and receives no existence signal.");

var anonymousFileAccessBlocked = false;
try
{
    await anonymousApp.OpenEntryFileAsync(entry.Id, entry.Files[0].Id);
}
catch (InvalidOperationException)
{
    anonymousFileAccessBlocked = true;
}
Assert(anonymousFileAccessBlocked, "Anonymous user cannot download entry files.");

// admin bypass checks
services = new ServiceCollection();
services.AddBlazorWebFormsCore();
services.AddSingleton<IFormsRepository>(repository);
services.AddSingleton<ICurrentUserContext, FakeAdminCurrentUserContext>();
services.AddSingleton<IEmailNotifier>(new FakeEmailNotifier());
services.AddSingleton<IFileStorage, FakeFileStorage>();
services.AddSingleton<IPdfExporter, FakePdfExporter>();
services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();

await using var adminProvider = services.BuildServiceProvider();
var adminApp = adminProvider.GetRequiredService<FormsApplicationService>();
var adminDetail = await adminApp.GetEntryDetailAsync(entry.Id);
Assert(adminDetail is not null && adminDetail.CanView, "Admin role can view entry detail.");

var approverUser = new UserProfile
{
    UserId = Guid.NewGuid(),
    IsAuthenticated = true,
    DisplayName = "Approver User",
    Email = "lead@example.com",
    Roles = [FormPermissionRole.Approver]
};
services = new ServiceCollection();
services.AddBlazorWebFormsCore();
services.AddSingleton<IFormsRepository>(repository);
services.AddSingleton<ICurrentUserContext>(new FakeFixedCurrentUserContext(approverUser));
services.AddSingleton<IEmailNotifier>(new FakeEmailNotifier());
services.AddSingleton<IFileStorage, FakeFileStorage>();
services.AddSingleton<IPdfExporter, FakePdfExporter>();
services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();

await using var approverProvider = services.BuildServiceProvider();
var approverApp = approverProvider.GetRequiredService<FormsApplicationService>();

var approverFlowEntry = await app.SubmitEntryAsync(form.Id, new SubmitEntryRequest
{
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Jordan",
        ["destination"] = "Denver"
    },
    Approvers =
    [
        new ApproverInput { Name = "Lead", Email = "lead@example.com" }
    ]
});

var approvedByApprover = await approverApp.ApproveStepAsync(approverFlowEntry.Id, approverFlowEntry.ApprovalSteps[0].Id, "Lead");
Assert(approvedByApprover.Status == EntryStatus.Approved, "Approver can approve assigned step.");
var approverCanViewDetail = await approverApp.GetEntryDetailAsync(approverFlowEntry.Id);
Assert(approverCanViewDetail is not null && approverCanViewDetail.CanView, "Assigned approver can view entry detail and file metadata.");
Assert(approverCanViewDetail?.Capabilities is { CanManage: false, CanViewBuilder: false, CanViewSubmissions: false },
    "An assigned approver does not acquire form administration capabilities.");

services = new ServiceCollection();
var step1User = new UserProfile
{
    UserId = Guid.NewGuid(),
    IsAuthenticated = true,
    DisplayName = "Step1 User",
    Email = "step1@example.com",
    Roles = [FormPermissionRole.Approver]
};
services.AddBlazorWebFormsCore();
services.AddSingleton<IFormsRepository>(repository);
services.AddSingleton<ICurrentUserContext>(new FakeFixedCurrentUserContext(step1User));
services.AddSingleton<IEmailNotifier>(new FakeEmailNotifier());
services.AddSingleton<IFileStorage, FakeFileStorage>();
services.AddSingleton<IPdfExporter, FakePdfExporter>();
services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();

await using var step1Provider = services.BuildServiceProvider();
var step1App = step1Provider.GetRequiredService<FormsApplicationService>();

var approverRejectEntry = await app.SubmitEntryAsync(workflowForm.Id, new SubmitEntryRequest
{
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Case",
        ["destination"] = "Madrid"
    },
    Approvers =
    [
        new ApproverInput { Name = "Step1", Email = "step1@example.com" }
    ]
});

var rejectedByApprover = await step1App.RejectStepAsync(approverRejectEntry.Id, approverRejectEntry.ApprovalSteps.OrderBy(s => s.Order).First().Id, "Need correction");
Assert(rejectedByApprover.Status == EntryStatus.Rejected, "Assigned approver can reject current pending step.");

var reminderEntry = await app.SubmitEntryAsync(workflowForm.Id, new SubmitEntryRequest
{
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Reminder",
        ["destination"] = "Lisbon"
    },
    Approvers =
    [
        new ApproverInput { Name = "Reminder Step", Email = "reminder@example.com" }
    ]
});
Assert(reminderEntry.Status == EntryStatus.NeedsApproval, "Reminder fixture entry is in review state.");

var reminderCountFirst = await app.SendApprovalRemindersAsync(workflowForm.Id);
Assert(reminderCountFirst > 0, "Reminder hook sends reminders for pending approvals.");

var reminderCountSecond = await app.SendApprovalRemindersAsync(workflowForm.Id);
Assert(reminderCountSecond > 0, "Reminder hook can be invoked repeatedly without throwing.");

var uniqueReminderKeys = primaryNotifier.ReminderNotificationKeys.Distinct(StringComparer.Ordinal).Count();
Assert(uniqueReminderKeys == primaryNotifier.ReminderNotificationKeys.Count, "Reminder notifier idempotency keys avoid duplicate sends in notifier implementation.");
Assert(fakeTelemetry.PdfSuccessCount > 0, "Telemetry mock captures PDF export success events in core flow.");

// permission escalation regression: submitter cannot publish
var submitterUser = new UserProfile
{
    UserId = Guid.NewGuid(),
    IsAuthenticated = true,
    DisplayName = "Submitter",
    Email = "submitter@example.com",
    Roles = [FormPermissionRole.Submitter]
};
services = new ServiceCollection();
services.AddBlazorWebFormsCore();
services.AddSingleton<IFormsRepository>(repository);
services.AddSingleton<ICurrentUserContext>(new FakeFixedCurrentUserContext(submitterUser));
services.AddSingleton<IEmailNotifier>(new FakeEmailNotifier());
services.AddSingleton<IFileStorage, FakeFileStorage>();
services.AddSingleton<IPdfExporter, FakePdfExporter>();
services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();

await using var submitterProvider = services.BuildServiceProvider();
var submitterApp = submitterProvider.GetRequiredService<FormsApplicationService>();
var blockedPublish = false;
try
{
    await submitterApp.PublishAsync(form.Id);
}
catch (InvalidOperationException)
{
    blockedPublish = true;
}
Assert(blockedPublish, "Submitter role cannot publish forms.");

// invitation flow tests
var invitation = await app.CreateInvitationAsync(new CreateInvitationRequest
{
    FormId = form.Id,
    Email = "invitee@example.com",
    Role = FormPermissionRole.Viewer,
    ScopeType = "Form",
    ValidFor = TimeSpan.FromDays(2)
});
Assert(invitation.Status == InvitationStatus.Pending, "Invitation starts pending.");
Assert(primaryNotifier.CreatedInvitationIds.Contains(invitation.Id), "Invitation create sends notifier event.");

var duplicateBlocked = false;
try
{
    await app.CreateInvitationAsync(new CreateInvitationRequest
    {
        FormId = form.Id,
        Email = "invitee@example.com",
        Role = FormPermissionRole.Viewer,
        ScopeType = "Form",
        ValidFor = TimeSpan.FromDays(2)
    });
}
catch (InvalidOperationException)
{
    duplicateBlocked = true;
}
Assert(duplicateBlocked, "Duplicate pending invitation is blocked.");

var inviteeUser = new UserProfile
{
    UserId = Guid.NewGuid(),
    IsAuthenticated = true,
    DisplayName = "Invitee",
    Email = "invitee@example.com",
    Roles = [FormPermissionRole.Submitter]
};
services = new ServiceCollection();
var inviteeNotifier = new FakeEmailNotifier();
services.AddBlazorWebFormsCore();
services.AddSingleton<IFormsRepository>(repository);
services.AddSingleton<ICurrentUserContext>(new FakeFixedCurrentUserContext(inviteeUser));
services.AddSingleton<IEmailNotifier>(inviteeNotifier);
services.AddSingleton<IFileStorage, FakeFileStorage>();
services.AddSingleton<IPdfExporter, FakePdfExporter>();
services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();

await using var inviteeProvider = services.BuildServiceProvider();
var inviteeApp = inviteeProvider.GetRequiredService<FormsApplicationService>();
var accepted = await inviteeApp.AcceptInvitationAsync(invitation.Token);
Assert(accepted.Status == InvitationStatus.Accepted, "Invitation can be accepted by authenticated user.");
Assert(inviteeNotifier.AcceptedInvitationIds.Contains(invitation.Id), "Invitation accept sends notifier event.");

var formAfterInviteAccept = await app.GetBuilderStateAsync(form.Id);
Assert(formAfterInviteAccept.Form.Permissions.Any(p => p.UserId == inviteeUser.UserId), "Accepted invitation grants form permission.");

var revokedInvitation = await app.CreateInvitationAsync(new CreateInvitationRequest
{
    FormId = form.Id,
    Email = "revoke@example.com",
    Role = FormPermissionRole.Approver,
    ScopeType = "Form",
    ValidFor = TimeSpan.FromDays(2)
});
var revoked = await app.RevokeInvitationAsync(revokedInvitation.Id);
Assert(revoked.Status == InvitationStatus.Revoked, "Invitation can be revoked.");
Assert(primaryNotifier.RevokedInvitationIds.Contains(revokedInvitation.Id), "Invitation revoke sends notifier event.");

var expiredInvitation = await app.CreateInvitationAsync(new CreateInvitationRequest
{
    FormId = form.Id,
    Email = "expired@example.com",
    Role = FormPermissionRole.Viewer,
    ScopeType = "Form",
    ValidFor = TimeSpan.FromSeconds(1)
});
await Task.Delay(1100);
var expiredCaught = false;
try
{
    await inviteeApp.AcceptInvitationAsync(expiredInvitation.Token);
}
catch (InvalidOperationException)
{
    expiredCaught = true;
}
Assert(expiredCaught, "Expired invitation cannot be accepted.");

// ── RankedChoice round-trip ───────────────────────────────────────────────────

var rankedForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Ranked choice form",
    Description = "Test ranked choice field",
    Slug = $"ranked-{Guid.NewGuid():N}",
    AccessMode = FormAccessMode.Public,
    Definition = new FormDefinition
    {
        Title = "Ranked choice form",
        Sections =
        [
            new FormSectionDefinition
            {
                Id = "s1",
                Title = "Preferences",
                Fields =
                [
                    new FormFieldDefinition
                    {
                        Id = "topPicks",
                        Kind = FormFieldKind.RankedChoice,
                        Label = "Top 3 picks",
                        Required = true,
                        RankCount = 3,
                        Options =
                        [
                            new FormFieldOption { Value = "red", Label = "Red" },
                            new FormFieldOption { Value = "blue", Label = "Blue" },
                            new FormFieldOption { Value = "green", Label = "Green" },
                            new FormFieldOption { Value = "yellow", Label = "Yellow" },
                            new FormFieldOption { Value = "purple", Label = "Purple" }
                        ]
                    }
                ]
            }
        ]
    }
});

var rankedVersion = await app.PublishAsync(rankedForm.Id);
Assert(rankedVersion.VersionNumber == 1, "RankedChoice form publishes successfully.");

var rankedAnswerJson = """["blue","green","red"]""";
var rankedEntry = await app.SubmitEntryAsync(rankedForm.Id, new SubmitEntryRequest
{
    Answers = new Dictionary<string, string?> { ["topPicks"] = rankedAnswerJson }
});
Assert(rankedEntry.Answers["topPicks"] == rankedAnswerJson, "RankedChoice answer round-trips through submit.");

var rankedDetail = await app.GetEntryDetailAsync(rankedEntry.Id);
Assert(rankedDetail is not null && rankedDetail.Entry.Answers["topPicks"] == rankedAnswerJson,
    "RankedChoice answer persists in entry detail.");

var rankedDefinitionJson = serializer.Serialize(rankedForm.DraftDefinition);
var rankedRoundTrip = serializer.Deserialize(rankedDefinitionJson);
var rankedField = rankedRoundTrip.Sections[0].Fields[0];
Assert(rankedField.Kind == FormFieldKind.RankedChoice, "RankedChoice kind round-trips through serializer.");
Assert(rankedField.RankCount == 3, "RankCount value round-trips through serializer.");
Assert(rankedField.Options.Count == 5, "RankedChoice options round-trip through serializer.");

var matrixForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Matrix form",
    Description = "Test matrix field kinds",
    Slug = $"matrix-{Guid.NewGuid():N}",
    AccessMode = FormAccessMode.Public,
    Definition = new FormDefinition
    {
        Title = "Matrix form",
        Sections =
        [
            new FormSectionDefinition
            {
                Id = "matrix-section",
                Title = "Matrix questions",
                Fields =
                [
                    new FormFieldDefinition
                    {
                        Id = "satisfaction",
                        Kind = FormFieldKind.MatrixSingle,
                        Label = "Rate each area",
                        MatrixRows =
                        [
                            new MatrixRowDefinition { Id = "usability", Label = "Usability" },
                            new MatrixRowDefinition { Id = "support", Label = "Support" }
                        ],
                        MatrixColumns =
                        [
                            new MatrixColumnDefinition { Value = "good", Label = "Good" },
                            new MatrixColumnDefinition { Value = "bad", Label = "Bad" }
                        ]
                    },
                    new FormFieldDefinition
                    {
                        Id = "skills",
                        Kind = FormFieldKind.MatrixMulti,
                        Label = "Select skills by project",
                        MatrixLimitOneResponsePerColumn = true,
                        MatrixShuffleRowOrder = true,
                        MatrixRows =
                        [
                            new MatrixRowDefinition { Id = "projectA", Label = "Project A" },
                            new MatrixRowDefinition { Id = "projectB", Label = "Project B" }
                        ],
                        MatrixColumns =
                        [
                            new MatrixColumnDefinition { Value = "csharp", Label = "C#" },
                            new MatrixColumnDefinition { Value = "sql", Label = "SQL" },
                            new MatrixColumnDefinition { Value = "azure", Label = "Azure" }
                        ]
                    }
                ]
            }
        ]
    }
});

var matrixVersion = await app.PublishAsync(matrixForm.Id);
Assert(matrixVersion.VersionNumber == 1, "Matrix form publishes successfully.");

var matrixDefinitionJson = serializer.Serialize(matrixForm.DraftDefinition);
var matrixRoundTrip = serializer.Deserialize(matrixDefinitionJson);
var singleMatrixField = matrixRoundTrip.Sections[0].Fields.Single(f => f.Id == "satisfaction");
var multiMatrixField = matrixRoundTrip.Sections[0].Fields.Single(f => f.Id == "skills");
Assert(singleMatrixField.Kind == FormFieldKind.MatrixSingle, "MatrixSingle kind round-trips through serializer.");
Assert(singleMatrixField.MatrixRows.Count == 2 && singleMatrixField.MatrixColumns.Count == 2, "MatrixSingle rows and columns round-trip through serializer.");
Assert(multiMatrixField.Kind == FormFieldKind.MatrixMulti, "MatrixMulti kind round-trips through serializer.");
Assert(multiMatrixField.MatrixLimitOneResponsePerColumn, "Matrix limit-one-response-per-column option round-trips through serializer.");
Assert(multiMatrixField.MatrixShuffleRowOrder, "Matrix shuffle-row-order option round-trips through serializer.");

// ── RepeatableList multi-attribute columns round-trip ─────────────────────────

var multiAttrForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Multi-attribute repeatable form",
    Description = "Test repeatable list with columns",
    Slug = $"multi-attr-{Guid.NewGuid():N}",
    AccessMode = FormAccessMode.Public,
    Definition = new FormDefinition
    {
        Title = "Multi-attribute repeatable form",
        Sections =
        [
            new FormSectionDefinition
            {
                Id = "s1",
                Title = "Team members",
                Fields =
                [
                    new FormFieldDefinition
                    {
                        Id = "teamMembers",
                        Kind = FormFieldKind.RepeatableList,
                        Label = "Team members",
                        RepeatableItemLabel = "Member",
                        RepeatableAddButtonText = "Add member",
                        MinItems = 1,
                        MaxItems = 10,
                        RepeatableColumns =
                        [
                            new RepeatableListColumnDefinition
                            {
                                Id = "memberName",
                                Label = "Name",
                                Kind = RepeatableColumnKind.Text,
                                Required = true,
                                Placeholder = "Full name"
                            },
                            new RepeatableListColumnDefinition
                            {
                                Id = "memberRole",
                                Label = "Role",
                                Kind = RepeatableColumnKind.Text,
                                Placeholder = "Job title"
                            },
                            new RepeatableListColumnDefinition
                            {
                                Id = "memberHours",
                                Label = "Hours per week",
                                Kind = RepeatableColumnKind.Number
                            },
                            new RepeatableListColumnDefinition
                            {
                                Id = "memberNotes",
                                Label = "Notes",
                                Kind = RepeatableColumnKind.RichText
                            }
                        ]
                    }
                ]
            }
        ]
    }
});

var multiAttrVersion = await app.PublishAsync(multiAttrForm.Id);
Assert(multiAttrVersion.VersionNumber == 1, "Multi-attribute RepeatableList form publishes successfully.");

var multiAttrAnswerJson = """[{"memberName":"Alice","memberRole":"Engineer","memberHours":"40","memberNotes":"<p><strong>Lead</strong></p><p><br></p>"},{"memberName":"Bob","memberRole":"Designer","memberHours":"32","memberNotes":"<p>Designer</p>"}]""";
var multiAttrEntry = await app.SubmitEntryAsync(multiAttrForm.Id, new SubmitEntryRequest
{
    Answers = new Dictionary<string, string?> { ["teamMembers"] = multiAttrAnswerJson }
});
Assert(multiAttrEntry.Answers["teamMembers"] == multiAttrAnswerJson,
    "Multi-attribute RepeatableList answer round-trips through submit.");

var multiAttrDefinitionJson = serializer.Serialize(multiAttrForm.DraftDefinition);
var multiAttrRoundTrip = serializer.Deserialize(multiAttrDefinitionJson);
var multiAttrField = multiAttrRoundTrip.Sections[0].Fields[0];
Assert(multiAttrField.Kind == FormFieldKind.RepeatableList, "RepeatableList kind round-trips through serializer.");
Assert(multiAttrField.RepeatableColumns.Count == 4, "RepeatableColumns round-trip through serializer.");
Assert(multiAttrField.RepeatableColumns[0].Id == "memberName", "RepeatableColumn id round-trips.");
Assert(multiAttrField.RepeatableColumns[0].Label == "Name", "RepeatableColumn label round-trips.");
Assert(multiAttrField.RepeatableColumns[0].Kind == RepeatableColumnKind.Text, "RepeatableColumn kind round-trips.");
Assert(multiAttrField.RepeatableColumns[0].Required, "RepeatableColumn required flag round-trips.");
Assert(multiAttrField.RepeatableColumns[2].Kind == RepeatableColumnKind.Number, "RepeatableColumn Number kind round-trips.");
Assert(multiAttrField.RepeatableColumns[3].Kind == RepeatableColumnKind.RichText, "RepeatableColumn RichText kind round-trips.");
Assert((int)RepeatableColumnKind.State == 7 && (int)RepeatableColumnKind.RichText == 8, "Existing repeatable column numeric values are unchanged.");

// backward-compatible: RepeatableList with no columns still works
var simpleRepeatableForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Simple repeatable form",
    Slug = $"simple-rep-{Guid.NewGuid():N}",
    AccessMode = FormAccessMode.Public,
    Definition = new FormDefinition
    {
        Title = "Simple repeatable form",
        Sections =
        [
            new FormSectionDefinition
            {
                Id = "s1",
                Title = "Items",
                Fields =
                [
                    new FormFieldDefinition
                    {
                        Id = "items",
                        Kind = FormFieldKind.RepeatableList,
                        Label = "Items",
                        MaxItems = 5
                    }
                ]
            }
        ]
    }
});
await app.PublishAsync(simpleRepeatableForm.Id);
Assert(simpleRepeatableForm.DraftDefinition.Sections[0].Fields[0].RepeatableColumns.Count == 0,
    "RepeatableList without columns is backward-compatible.");

// ── Number field options round-trip ───────────────────────────────────────────

var numberForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Number options form",
    Description = "Test number field options",
    Slug = $"number-opts-{Guid.NewGuid():N}",
    AccessMode = FormAccessMode.Public,
    Definition = new FormDefinition
    {
        Title = "Number options form",
        Sections =
        [
            new FormSectionDefinition
            {
                Id = "s1",
                Title = "Measurements",
                Fields =
                [
                    new FormFieldDefinition
                    {
                        Id = "distanceKm",
                        Kind = FormFieldKind.Number,
                        Label = "Distance",
                        NumberDisplayKind = NumberDisplayKind.Unit,
                        NumberUnit = "km",
                        MinValue = 0m,
                        MaxValue = 10000m,
                        NumberStep = 0.1m
                    },
                    new FormFieldDefinition
                    {
                        Id = "completion",
                        Kind = FormFieldKind.Number,
                        Label = "Completion",
                        NumberDisplayKind = NumberDisplayKind.Percentage,
                        MinValue = 0m,
                        MaxValue = 100m,
                        NumberStep = 1m
                    },
                    new FormFieldDefinition
                    {
                        Id = "count",
                        Kind = FormFieldKind.Number,
                        Label = "Count"
                    }
                ]
            }
        ]
    }
});

var numberVersion = await app.PublishAsync(numberForm.Id);
Assert(numberVersion.VersionNumber == 1, "Number options form publishes successfully.");

var numberEntry = await app.SubmitEntryAsync(numberForm.Id, new SubmitEntryRequest
{
    Answers = new Dictionary<string, string?>
    {
        ["distanceKm"] = "42.5",
        ["completion"] = "75",
        ["count"] = "3"
    }
});
Assert(numberEntry.Answers["distanceKm"] == "42.5", "Number unit field answer round-trips.");
Assert(numberEntry.Answers["completion"] == "75", "Number percentage field answer round-trips.");

var numberDefinitionJson = serializer.Serialize(numberForm.DraftDefinition);
var numberRoundTrip = serializer.Deserialize(numberDefinitionJson);
var distanceField = numberRoundTrip.Sections[0].Fields[0];
var completionField = numberRoundTrip.Sections[0].Fields[1];
var countField = numberRoundTrip.Sections[0].Fields[2];

Assert(distanceField.NumberDisplayKind == NumberDisplayKind.Unit, "NumberDisplayKind.Unit round-trips through serializer.");
Assert(distanceField.NumberUnit == "km", "NumberUnit round-trips through serializer.");
Assert(distanceField.MinValue == 0m, "Number MinValue round-trips through serializer.");
Assert(distanceField.MaxValue == 10000m, "Number MaxValue round-trips through serializer.");
Assert(distanceField.NumberStep == 0.1m, "Number NumberStep round-trips through serializer.");
Assert(completionField.NumberDisplayKind == NumberDisplayKind.Percentage, "NumberDisplayKind.Percentage round-trips through serializer.");
Assert(countField.NumberDisplayKind == NumberDisplayKind.Plain, "Default NumberDisplayKind.Plain round-trips through serializer.");
Assert(countField.MinValue is null, "Null MinValue round-trips through serializer.");
Assert(countField.NumberUnit == string.Empty, "Empty NumberUnit round-trips through serializer.");

// Instructional guides
Assert(new FormDefinition().FormType == FormType.Standard, "Form definitions default to the standard form type.");
Assert(serializer.Deserialize("{\"title\":\"Legacy\",\"sections\":[]}").FormType == FormType.Standard, "Legacy definitions without a form type deserialize as standard forms.");

FormDefinition BuildGuideDefinition(params FormFieldDefinition[] fields) => new()
{
    Title = "How to file travel",
    FormType = FormType.Guide,
    Sections = [new FormSectionDefinition { Id = "guide-s1", Title = "Steps", Fields = fields.ToList() }]
};

var guideDefinition = BuildGuideDefinition(
    new FormFieldDefinition { Id = "intro", Kind = FormFieldKind.Custom, CustomKind = "information", Label = "Intro" },
    new FormFieldDefinition { Id = "who", Kind = FormFieldKind.Custom, CustomKind = "prefilled", Label = "Who" });
Assert(serializer.Deserialize(serializer.Serialize(guideDefinition)).FormType == FormType.Guide, "Guide form type round-trips through serializer.");
Assert(ResponsePipeHelper.ApplyPiping(guideDefinition, new Dictionary<string, string?>()).FormType == FormType.Guide, "Response piping preserves the guide form type.");

var guideForm = await app.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Travel guide",
    Description = "Instructional guide",
    Slug = "travel-guide",
    AccessMode = FormAccessMode.Public,
    Definition = guideDefinition
});
await app.PublishAsync(guideForm.Id);

async Task<bool> GuideRejectsAsync(Func<Task> action)
{
    try { await action(); }
    catch (InvalidOperationException ex) when (ex.Message.Contains("Instructional guides", StringComparison.Ordinal)) { return true; }
    return false;
}

Assert(await GuideRejectsAsync(() => app.SubmitEntryAsync(guideForm.Id, new SubmitEntryRequest { Answers = [] })), "Guides reject submissions.");
Assert(await GuideRejectsAsync(() => app.SaveDraftSubmissionAsync(guideForm.Id, new SaveDraftSubmissionRequest { Answers = [] })), "Guides reject draft submissions.");
Assert(await app.GetDraftSubmissionAsync(guideForm.Id) is null, "Rejected guide drafts are not persisted.");

foreach (var forbiddenKind in new[] { FormFieldKind.Signature, FormFieldKind.File })
{
    var invalidGuide = await app.SaveDraftAsync(new SaveDraftRequest
    {
        Name = $"Guide with {forbiddenKind}",
        Description = "Invalid guide",
        Slug = $"guide-with-{forbiddenKind.ToString().ToLowerInvariant()}",
        AccessMode = FormAccessMode.Public,
        Definition = BuildGuideDefinition(new FormFieldDefinition { Id = "bad", Kind = forbiddenKind, Label = "Bad" })
    });
    var blocked = false;
    try { await app.PublishAsync(invalidGuide.Id); }
    catch (InvalidOperationException ex) when (ex.Message.Contains("instructional guides", StringComparison.Ordinal)) { blocked = true; }
    Assert(blocked, $"Guides cannot publish {forbiddenKind} fields.");
}

var prefillSources = await app.ResolvePrefillSourcesAsync(guideDefinition, new Dictionary<string, FormFieldPrefillDefinition>
{
    ["slot-name"] = new() { Source = PrefillSourceKind.Claim, Key = "name" },
    ["slot-email"] = new() { Source = PrefillSourceKind.Claim, Key = "email" },
    ["slot-none"] = new() { Source = PrefillSourceKind.None },
    ["slot-unknown"] = new() { Source = PrefillSourceKind.Claim, Key = "not-a-claim" }
});
var currentUser = provider.GetRequiredService<ICurrentUserContext>().GetCurrentUser();
Assert(prefillSources.TryGetValue("slot-name", out var slotName) && slotName == currentUser.DisplayName, "Prefill sources resolve claim names by caller key.");
Assert(prefillSources.TryGetValue("slot-email", out var slotEmail) && slotEmail == currentUser.Email, "Prefill sources resolve claim emails by caller key.");
Assert(!prefillSources.ContainsKey("slot-none") && !prefillSources.ContainsKey("slot-unknown"), "Unresolvable prefill sources are omitted.");

var formFilePaths = await repository.GetStoredFilesAsync(form.Id);
Assert(formFilePaths.Any(file => file.RelativePath == entry.Files[0].RelativePath), "Form deletion test has a persisted attachment.");
await app.DeleteFormAsync(form.Id);
await using (var retainedFormFile = await provider.GetRequiredService<IFileStorage>().OpenReadAsync(entry.Files[0].RelativePath))
{
    Assert(retainedFormFile.Length > 0, "Form deletion retains bytes that may be referenced by an in-flight operation.");
}

Console.WriteLine("Core tests passed.");

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static FormDefinition BuildLargeDefinition(int sectionCount, int fieldsPerSection)
{
    var definition = new FormDefinition
    {
        Title = "Large regression form",
        Description = "Generated for performance checks.",
        DefaultCulture = "en-US"
    };

    for (var sectionIndex = 0; sectionIndex < sectionCount; sectionIndex++)
    {
        var section = new FormSectionDefinition
        {
            Id = $"sec-{sectionIndex + 1}",
            Title = $"Section {sectionIndex + 1}",
            Description = "Generated section"
        };

        for (var fieldIndex = 0; fieldIndex < fieldsPerSection; fieldIndex++)
        {
            section.Fields.Add(new FormFieldDefinition
            {
                Id = $"f-{sectionIndex + 1}-{fieldIndex + 1}",
                Label = $"Field {sectionIndex + 1}-{fieldIndex + 1}",
                Kind = FormFieldKind.Text,
                Placeholder = "Value"
            });
        }

        definition.Sections.Add(section);
    }

    return definition;
}

internal sealed class FakeRepository : IFormsRepository
{
    private readonly Dictionary<Guid, FormAggregate> forms = [];
    private readonly Dictionary<Guid, EntryRecord> entries = [];
    private long nextToken;
    private readonly object entryLock = new();
    public bool DetachedEntries { get; set; }
    private TaskCompletionSource? writeBarrier;
    private int waitingWrites;
    public TaskCompletionSource? WriteBarrier { get => writeBarrier; set { writeBarrier = value; waitingWrites = 0; } }
    private EntryRecord Copy(EntryRecord entry) => DetachedEntries ? System.Text.Json.JsonSerializer.Deserialize<EntryRecord>(System.Text.Json.JsonSerializer.Serialize(entry))! : entry;
    private readonly Dictionary<Guid, FormInvitation> invitations = [];

    public Task SeedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<FormAggregate>> GetFormsAsync(CancellationToken cancellationToken = default, bool includeArchived = false) =>
        Task.FromResult<IReadOnlyList<FormAggregate>>(forms.Values.ToList());

    public Task<FormAggregate?> GetFormAsync(Guid formId, CancellationToken cancellationToken = default, bool includeArchived = false)
    {
        forms.TryGetValue(formId, out var form);
        return Task.FromResult(form);
    }

    public Task<FormAggregate?> GetFormBySlugAsync(string slug, CancellationToken cancellationToken = default, bool includeArchived = false) =>
        Task.FromResult(forms.Values.FirstOrDefault(x => x.Publication.Slug == slug));

    public Task SaveFormAsync(FormAggregate form, CancellationToken cancellationToken = default)
    {
        forms[form.Id] = form;
        return Task.CompletedTask;
    }

    public Task ArchiveFormAsync(Guid formId, Guid archivedByUserId, DateTimeOffset archivedUtc, CancellationToken cancellationToken = default) { forms[formId].ArchivedUtc = archivedUtc; forms[formId].ArchivedByUserId = archivedByUserId; return Task.CompletedTask; }
    public Task RestoreFormAsync(Guid formId, CancellationToken cancellationToken = default) { forms[formId].ArchivedUtc = null; forms[formId].ArchivedByUserId = null; return Task.CompletedTask; }
    public Task DeleteFormAsync(Guid formId, CancellationToken cancellationToken = default) { forms.Remove(formId); return Task.CompletedTask; }
    public Task<IReadOnlyList<StoredFile>> GetStoredFilesAsync(Guid formId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<StoredFile>>(entries.Values.Where(entry => entry.FormId == formId)
            .SelectMany(entry => entry.Files)
            .Select(file => new StoredFile { Id = file.Id, RelativePath = file.RelativePath })
            .ToList());

    public Task<IReadOnlyList<EntryRecord>> GetEntriesAsync(Guid? formId, string? search, CancellationToken cancellationToken = default)
    {
        IEnumerable<EntryRecord> query = entries.Values;
        if (formId.HasValue)
        {
            query = query.Where(x => x.FormId == formId.Value);
        }

        return Task.FromResult<IReadOnlyList<EntryRecord>>(query.ToList());
    }

    public Task<IReadOnlyList<EntryRecord>> QueryEntriesAsync(EntryQueryOptions options, CancellationToken cancellationToken = default)
    {
        IEnumerable<EntryRecord> query = entries.Values;

        if (options.FormId.HasValue)
        {
            query = query.Where(x => x.FormId == options.FormId.Value);
        }

        if (options.Status.HasValue)
        {
            query = query.Where(x => x.Status == options.Status.Value);
        }

        if (!string.IsNullOrWhiteSpace(options.Search))
        {
            query = query.Where(x =>
                x.SubmittedBy.Contains(options.Search, StringComparison.OrdinalIgnoreCase) ||
                x.SearchIndex.Values.Any(v => v.Contains(options.Search, StringComparison.OrdinalIgnoreCase)));
        }

        query = query.OrderByDescending(x => x.SubmittedUtc).ThenBy(x => x.Id);

        if (options.Offset > 0)
        {
            query = query.Skip(options.Offset);
        }

        if (options.Limit > 0)
        {
            query = query.Take(options.Limit);
        }

        return Task.FromResult<IReadOnlyList<EntryRecord>>(query.ToList());
    }

    public Task<EntryRecord?> GetEntryAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        entries.TryGetValue(entryId, out var entry);
        return Task.FromResult(entry is null ? null : Copy(entry));
    }

    public Task<EntryRecord?> GetDraftEntryAsync(Guid formId, string submittedByEmail, CancellationToken cancellationToken = default)
    {
        var draft = entries.Values
            .Where(e => e.FormId == formId && e.Status == EntryStatus.Draft)
            .OrderByDescending(e => e.SubmittedUtc)
            .FirstOrDefault(e => string.Equals(e.SubmittedByEmail, submittedByEmail, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(draft is null ? null : Copy(draft));
    }

    public Task SaveEntryAsync(EntryRecord entry, CancellationToken cancellationToken = default)
    {
        lock (entryLock)
        {
            entry.ConcurrencyToken = BitConverter.GetBytes(++nextToken);
            entries[entry.Id] = Copy(entry);
        }
        return Task.CompletedTask;
    }

    public SubmissionCommitGuard? LastSubmissionGuard { get; private set; }

    public Task SaveSubmissionIfAllowedAsync(EntryRecord entry, byte[]? expectedToken, SubmissionCommitGuard guard, CancellationToken cancellationToken = default)
    {
        LastSubmissionGuard = guard;
        return expectedToken is null ? SaveEntryAsync(entry, cancellationToken) : SaveDraftEntryIfUnchangedAsync(entry, expectedToken, cancellationToken);
    }

    public async Task SaveDraftEntryIfUnchangedAsync(EntryRecord entry, byte[] expectedToken, CancellationToken cancellationToken = default)
    {
        var barrier = WriteBarrier;
        if (barrier is not null)
        {
            if (Interlocked.Increment(ref waitingWrites) == 2) barrier.TrySetResult();
            await barrier.Task.WaitAsync(cancellationToken);
        }
        lock (entryLock)
        {
            if (!entries.TryGetValue(entry.Id, out var current) || current.Status is not (EntryStatus.Draft or EntryStatus.NeedsApproval) || current.ConcurrencyToken is null || !current.ConcurrencyToken.SequenceEqual(expectedToken))
                throw new InvalidOperationException("The draft was changed by another request. Reload and retry.");
            entry.ConcurrencyToken = BitConverter.GetBytes(++nextToken);
            entries[entry.Id] = Copy(entry);
        }
    }

    public Task<IReadOnlyList<EntryFileRecord>> GetOrphanedFilesAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default)
    {
        var orphaned = entries.Values
            .Where(e => e.Status == EntryStatus.Draft && e.SubmittedUtc < olderThanUtc)
            .SelectMany(e => e.Files)
            .ToList();
        return Task.FromResult<IReadOnlyList<EntryFileRecord>>(orphaned);
    }

    public Task<int> DeleteDraftEntriesOlderThanAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default)
    {
        var staleDraftIds = entries.Values
            .Where(e => e.Status == EntryStatus.Draft && e.SubmittedUtc < olderThanUtc)
            .Select(e => e.Id)
            .ToList();

        foreach (var staleId in staleDraftIds)
        {
            entries.Remove(staleId);
        }

        return Task.FromResult(staleDraftIds.Count);
    }

    public Task<IReadOnlyList<FormInvitation>> GetInvitationsAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        IEnumerable<FormInvitation> query = invitations.Values;
        if (formId != Guid.Empty)
        {
            query = query.Where(i => i.FormId == formId);
        }

        return Task.FromResult<IReadOnlyList<FormInvitation>>(query.ToList());
    }

    public Task<FormInvitation?> GetInvitationAsync(Guid invitationId, CancellationToken cancellationToken = default)
    {
        invitations.TryGetValue(invitationId, out var invitation);
        return Task.FromResult(invitation);
    }

    public Task<FormInvitation?> GetInvitationByTokenAsync(string token, CancellationToken cancellationToken = default)
    {
        var invitation = invitations.Values.FirstOrDefault(i => i.Token == token);
        return Task.FromResult(invitation);
    }

    public Task SaveInvitationAsync(FormInvitation invitation, CancellationToken cancellationToken = default)
    {
        invitations[invitation.Id] = invitation;
        return Task.CompletedTask;
    }
}

internal sealed class FakeCurrentUserContext : ICurrentUserContext
{
    public UserProfile GetCurrentUser() =>
        new()
        {
            UserId = Guid.Parse("5f6f5928-b09b-4fe3-88d9-ee65968ea3e0"),
            IsAuthenticated = true,
            DisplayName = "Test User",
            Email = "test@example.com",
            Roles = [FormPermissionRole.Owner, FormPermissionRole.Manager]
        };
}

internal sealed class FakeAnonymousCurrentUserContext : ICurrentUserContext
{
    public UserProfile GetCurrentUser() =>
        new()
        {
            UserId = Guid.Empty,
            IsAuthenticated = false,
            DisplayName = "Anonymous",
            Email = string.Empty,
            Roles = []
        };
}

internal sealed class FakeAdminCurrentUserContext : ICurrentUserContext
{
    public UserProfile GetCurrentUser() =>
        new()
        {
            UserId = Guid.Parse("f10b8799-9cd8-4a04-bf92-fd5c63be6c7d"),
            IsAuthenticated = true,
            DisplayName = "Admin User",
            Email = "admin@example.com",
            Roles = [FormPermissionRole.Admin]
        };
}

internal sealed class FakeFixedCurrentUserContext(UserProfile user) : ICurrentUserContext
{
    public UserProfile GetCurrentUser() => user;
}

internal sealed class FakeEmailNotifier : IEmailNotifier
{
    public List<string> HandoffRecipients { get; } = [];
    public bool FailHandoff { get; set; }
    public Task NotifyDraftHandedOffAsync(FormAggregate form, EntryRecord draft, string recipientEmail, CancellationToken cancellationToken = default) { HandoffRecipients.Add(recipientEmail); if (FailHandoff) throw new InvalidOperationException("Notification failure"); return Task.CompletedTask; }
    public async Task<HandoffNotificationOutcome> NotifyDraftHandedOffWithResultAsync(FormAggregate form, EntryRecord draft, string recipientEmail, CancellationToken cancellationToken = default) { await NotifyDraftHandedOffAsync(form, draft, recipientEmail, cancellationToken); return HandoffNotificationOutcome.Sent; }

    public List<Guid> CreatedInvitationIds { get; } = [];
    public List<Guid> AcceptedInvitationIds { get; } = [];
    public List<Guid> RevokedInvitationIds { get; } = [];
    public List<string> AssignedNotificationKeys { get; } = [];
    public List<string> ReminderNotificationKeys { get; } = [];
    public List<Guid> ApprovedEntryIds { get; } = [];
    public List<Guid> RejectedEntryIds { get; } = [];
    private readonly HashSet<string> sentKeys = new(StringComparer.Ordinal);

    public Task NotifyManagersAsync(FormAggregate form, EntryRecord entry, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<string?> NotifyApproverAssignedAsync(FormAggregate form, EntryRecord entry, ApprovalStepRecord step, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (sentKeys.Add($"assigned:{idempotencyKey}"))
        {
            AssignedNotificationKeys.Add(idempotencyKey);
        }

        return Task.FromResult<string?>(null);
    }

    public Task<string?> NotifyApproverReminderAsync(FormAggregate form, EntryRecord entry, ApprovalStepRecord step, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (sentKeys.Add($"reminder:{idempotencyKey}"))
        {
            ReminderNotificationKeys.Add(idempotencyKey);
        }

        return Task.FromResult<string?>(null);
    }

    public Task NotifyEntryApprovedAsync(FormAggregate form, EntryRecord entry, CancellationToken cancellationToken = default)
    {
        ApprovedEntryIds.Add(entry.Id);
        return Task.CompletedTask;
    }

    public Task NotifyEntryRejectedAsync(FormAggregate form, EntryRecord entry, ApprovalStepRecord step, CancellationToken cancellationToken = default)
    {
        RejectedEntryIds.Add(entry.Id);
        return Task.CompletedTask;
    }

    public Task NotifyInvitationCreatedAsync(FormAggregate form, FormInvitation invitation, CancellationToken cancellationToken = default)
    {
        CreatedInvitationIds.Add(invitation.Id);
        return Task.CompletedTask;
    }

    public Task NotifyInvitationAcceptedAsync(FormAggregate form, FormInvitation invitation, CancellationToken cancellationToken = default)
    {
        AcceptedInvitationIds.Add(invitation.Id);
        return Task.CompletedTask;
    }

    public Task NotifyInvitationRevokedAsync(FormAggregate form, FormInvitation invitation, CancellationToken cancellationToken = default)
    {
        RevokedInvitationIds.Add(invitation.Id);
        return Task.CompletedTask;
    }
}

internal sealed class FakeFileStorage : IFileStorage
{
    private readonly Dictionary<string, byte[]> filesByRelativePath = new(StringComparer.OrdinalIgnoreCase);

    public Task<StoredFile> SaveAsync(FileUploadRequest request, CancellationToken cancellationToken = default)
    {
        var stored = new StoredFile
        {
            FileName = request.FileName,
            ContentType = request.ContentType,
            Length = request.Content.LongLength,
            RelativePath = request.FileName,
            Sha256 = ComputeSha256Hex(request.Content)
        };

        filesByRelativePath[stored.RelativePath] = request.Content;
        return Task.FromResult(stored);
    }

    public Task<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        if (!filesByRelativePath.TryGetValue(relativePath, out var content))
        {
            throw new FileNotFoundException("Requested fake file not found.", relativePath);
        }

        return Task.FromResult<Stream>(new MemoryStream(content, writable: false));
    }

    public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        filesByRelativePath.Remove(relativePath);
        return Task.CompletedTask;
    }

    private static string ComputeSha256Hex(byte[] content)
    {
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();
    }
}

internal sealed class FakePdfExporter : IPdfExporter
{
    public Task<byte[]> ExportEntryAsync(FormAggregate form, EntryRecord entry, CancellationToken cancellationToken = default)
    {
        var payload = $"PDF\nForm:{form.Name}\nEntry:{entry.Id}\nANSWERS\n{string.Join("\n", entry.Answers.Select(a => $"{a.Key}:{a.Value}"))}\nAPPROVAL AUDIT";
        return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(payload));
    }
}

internal sealed class FakeAntiAbuseGuard : IAntiAbuseGuard
{
    public Task CheckUploadAllowedAsync(UserProfile user, FileUploadRequest request, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task CheckOutboundNotificationAllowedAsync(string channel, string recipient, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

internal sealed class FakeOperationalTelemetry : IOperationalTelemetry
{
    public int UploadSuccessCount { get; private set; }
    public int UploadFailureCount { get; private set; }
    public int PdfSuccessCount { get; private set; }
    public int PdfFailureCount { get; private set; }
    public int EmailSuccessCount { get; private set; }
    public int EmailFailureCount { get; private set; }
    public int FailureEvents { get; private set; }

    public void TrackUpload(string source, long bytes, bool success)
    {
        if (success)
        {
            UploadSuccessCount++;
        }
        else
        {
            UploadFailureCount++;
        }
    }

    public void TrackPdfExport(string source, long bytes, bool success)
    {
        if (success)
        {
            PdfSuccessCount++;
        }
        else
        {
            PdfFailureCount++;
        }
    }

    public void TrackEmailDelivery(string channel, bool success)
    {
        if (success)
        {
            EmailSuccessCount++;
        }
        else
        {
            EmailFailureCount++;
        }
    }

    public void TrackFailure(string area, string operation, string reason)
    {
        FailureEvents++;
    }
}
