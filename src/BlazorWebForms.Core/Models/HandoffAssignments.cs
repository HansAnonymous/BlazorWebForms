namespace BlazorWebForms.Core.Models;

/// <summary>Reads participant assignments stored in protected workflow metadata.</summary>
public static class HandoffAssignments
{
    public static string EmailKey(string stageId) => $"__handoff.assignment.{stageId}.email";
    public static string NameKey(string stageId) => $"__handoff.assignment.{stageId}.name";

    public static (string Email, string Name)? Find(IReadOnlyDictionary<string, string?> answers, string stageId, string? firstStageId = null)
    {
        answers.TryGetValue(EmailKey(stageId), out var email);
        answers.TryGetValue(NameKey(stageId), out var name);
        if (string.IsNullOrWhiteSpace(email) && string.Equals(stageId, firstStageId, StringComparison.Ordinal))
        {
            answers.TryGetValue("__templated.initiatorEmail", out email);
            answers.TryGetValue("__templated.initiatorName", out name);
        }
        return string.IsNullOrWhiteSpace(email) ? null : (email, name ?? string.Empty);
    }
}
