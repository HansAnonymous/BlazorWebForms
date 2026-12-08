using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;

internal sealed class RecordingFinalizationHandler : IEntryFinalizationHandler
{
    public List<(Guid EntryId, EntryStatus Status, string Title)> Events { get; } = [];

    public Task HandleAsync(FormAggregate form, FormDefinition definition, EntryRecord entry, CancellationToken cancellationToken = default)
    {
        Events.Add((entry.Id, entry.Status, definition.Title));
        return Task.CompletedTask;
    }
}
