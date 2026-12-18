using System.Text.Json;
using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Core.Services;

public sealed partial class FormsApplicationService
{
    private const int MaxConversationMessageLength = 4000;

    private bool CanReviewConversation(FormAggregate form, UserProfile user) =>
        user.IsAuthenticated && permissionEvaluator.CanReviewWorkflowConversation(form, user);

    private static bool IsConversationEnabled(FormDefinition definition, string stageId)
    {
        if (!IsTemplatedFormEnabled(definition) || !GetHandoffSteps(definition).Contains(stageId, StringComparer.Ordinal)) return false;
        using var document = JsonDocument.Parse(definition.Metadata[FormSettingsMetadataKey]);
        var stage = document.RootElement.GetProperty("handoffSteps").EnumerateArray()
            .First(item => item.GetProperty("id").GetString() == stageId);
        var flag = stage.EnumerateObject().FirstOrDefault(property => string.Equals(property.Name, "conversationEnabled", StringComparison.OrdinalIgnoreCase));
        return flag.Value.ValueKind == JsonValueKind.True;
    }

    private static void AddConversationMessage(EntryRecord entry, string stageId, UserProfile author, string body)
    {
        var text = body.Trim();
        if (text.Length == 0 || text.Length > MaxConversationMessageLength)
            throw new InvalidOperationException($"Conversation messages must contain between 1 and {MaxConversationMessageLength} characters.");
        entry.ConversationMessages.Add(new WorkflowConversationMessage
        {
            StageId = stageId,
            AuthorEmail = author.Email.Trim(),
            AuthorName = string.IsNullOrWhiteSpace(author.DisplayName) ? author.Email.Trim() : author.DisplayName.Trim(),
            Body = text
        });
    }

    public async Task<IReadOnlyList<WorkflowConversationMessage>> GetWorkflowConversationAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        var entry = await repository.GetEntryAsync(entryId, cancellationToken) ?? throw new InvalidOperationException("Entry not found.");
        var form = await repository.GetFormAsync(entry.FormId, cancellationToken) ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();
        EnsureWorkflowIdentity(user);
        if (CanReviewConversation(form, user))
            return entry.ConversationMessages.OrderBy(message => message.CreatedUtc).ThenBy(message => message.Id).ToList();

        var version = form.Versions.FirstOrDefault(candidate => candidate.Id == entry.FormVersionId)
            ?? throw new InvalidOperationException("Form version not found for entry.");
        var definition = serializer.Deserialize(version.DefinitionJson);
        var steps = GetHandoffSteps(definition);
        if (steps.Count == 0) return [];
        var stageId = ResolveHandoffStep(steps, entry.Answers);
        if (entry.Status == EntryStatus.Draft && permissionEvaluator.CanSubmitForm(form, user) &&
            string.Equals(entry.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase))
            return IsConversationEnabled(definition, stageId)
                ? entry.ConversationMessages.Where(message => message.StageId == stageId).OrderBy(message => message.CreatedUtc).ThenBy(message => message.Id).ToList()
                : [];

        if (entry.Status == EntryStatus.NeedsApproval)
        {
            var pending = entry.ApprovalSteps.Where(step => step.Status == ApprovalStepStatus.Pending).OrderBy(step => step.Order).FirstOrDefault();
            if (pending is not null && pending.IsPreSubmission &&
                (string.Equals(pending.ApproverEmail, user.Email, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrWhiteSpace(pending.DelegatedToEmail) && string.Equals(pending.DelegatedToEmail, user.Email, StringComparison.OrdinalIgnoreCase)) ||
                 (pending.AcceptorMode == ApprovalStepAcceptorMode.AnyOf && pending.Acceptors.Any(acceptor => string.Equals(acceptor.Email, user.Email, StringComparison.OrdinalIgnoreCase)))))
            {
                await ApprovalStepGuard.ValidateAsync(entry, pending.Id, repository, currentUserContext, permissionEvaluator, cancellationToken);
                var authoredStages = entry.ConversationMessages.Where(message => string.Equals(message.AuthorEmail, user.Email, StringComparison.OrdinalIgnoreCase)).Select(message => message.StageId).ToHashSet(StringComparer.Ordinal);
                return entry.ConversationMessages.Where(message => (message.StageId == stageId || authoredStages.Contains(message.StageId)) && IsConversationEnabled(definition, message.StageId))
                    .OrderBy(message => message.CreatedUtc).ThenBy(message => message.Id).ToList();
            }
        }
        throw new InvalidOperationException("Current user cannot access this workflow conversation.");
    }

    public async Task PostWorkflowConversationMessageAsync(Guid entryId, string body, CancellationToken cancellationToken = default)
    {
        var entry = await repository.GetEntryAsync(entryId, cancellationToken) ?? throw new InvalidOperationException("Entry not found.");
        var form = await repository.GetFormAsync(entry.FormId, cancellationToken) ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();
        EnsureWorkflowIdentity(user);
        if (!permissionEvaluator.CanSubmitForm(form, user) || entry.Status != EntryStatus.Draft ||
            !string.Equals(entry.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only the current draft participant can reply to this conversation.");
        var version = form.Versions.FirstOrDefault(candidate => candidate.Id == entry.FormVersionId)
            ?? throw new InvalidOperationException("Form version not found for entry.");
        var definition = serializer.Deserialize(version.DefinitionJson);
        var steps = GetHandoffSteps(definition);
        var stageId = ResolveHandoffStep(steps, entry.Answers);
        if (!IsConversationEnabled(definition, stageId)) throw new InvalidOperationException("Conversation is not enabled for this stage.");
        var token = entry.ConcurrencyToken?.ToArray();
        AddConversationMessage(entry, stageId, user, body);
        await SaveWorkflowDraftAsync(entry, token, cancellationToken);
        metadataCache.InvalidateForms();
    }

    private static EntryRecord ProtectConversation(EntryRecord entry, bool canViewAuditReasons = false)
    {
        var copy = JsonSerializer.Deserialize<EntryRecord>(JsonSerializer.Serialize(entry))
            ?? throw new InvalidOperationException("Unable to prepare entry for display.");
        copy.ConversationMessages.Clear();
        if (!canViewAuditReasons)
        {
            var postSubmissionStepIds = copy.ApprovalSteps.Where(step => !step.IsPreSubmission).Select(step => step.Id).ToHashSet();
            foreach (var step in copy.ApprovalSteps.Where(step => step.IsPreSubmission)) step.RejectionReason = null;
            foreach (var audit in copy.ApprovalAuditTrail.Where(audit => audit.Action == ApprovalAuditAction.StepRejected &&
                         (!audit.ApprovalStepId.HasValue || !postSubmissionStepIds.Contains(audit.ApprovalStepId.Value))))
                audit.Reason = null;
        }
        return copy;
    }
}
