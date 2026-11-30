using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HRConnect.Grievance.Security;

namespace HRConnect.Grievance.Employee;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IntakeSubmission(string? PolicyVersion, string? Mode, string? CategoryId,
    Dictionary<string, JsonElement>? Answers, string? RetryToken);

public sealed record ReportingMode(string Id, string Disclosure, bool Named);
public sealed record IntakeCondition(string QuestionId, string EqualsAnswer);
public sealed record IntakeQuestion(string Id, string Prompt, bool Required, int MaximumLength,
    string[]? Choices = null, IntakeCondition? When = null);
public sealed record IntakeCategory(string Id, string Label, IntakeQuestion[] Questions);
public sealed record IntakeForm(string PolicyVersion, ReportingMode[] Modes, IntakeCategory[] Categories,
    string[] Notices, string[] UrgentChannels);
public sealed record IntakeSignal(string CategoryId, IntakeCondition When, string Flag, bool Conflict,
    string? SuggestedRoute = null);
public sealed record QueueAccess(string Queue, string Grant);

public sealed class IntakePolicy
{
    public string? Version { get; init; }
    public string? ReviewedRevision { get; init; }
    public string? Jurisdiction { get; init; }
    public ReportingMode[] Modes { get; init; } = [];
    public IntakeCategory[] Categories { get; init; } = [];
    public string[] Notices { get; init; } = [];
    public string[] UrgentChannels { get; init; } = [];
    public IntakeSignal[] Signals { get; init; } = [];
    public QueueAccess? Independent { get; init; }
    public QueueAccess? Triage { get; init; }
    public QueueAccess? Fallback { get; init; }
    public string? InitialStatus { get; init; }
    public string? EmployeeGuidance { get; init; }
}

public sealed record IntakeDecision(ReportingMode Mode, string CategoryId, Dictionary<string, string> Answers,
    string[] Flags, bool Conflict, string? SuggestedRoute, QueueAccess InitialAccess);

public sealed class IntakeRules(IntakePolicy policy)
{
    public bool IsEffective(PilotConfiguration pilot) =>
        !string.IsNullOrWhiteSpace(policy.ReviewedRevision) && policy.ReviewedRevision == pilot.ReviewedRevision
        && !string.IsNullOrWhiteSpace(policy.Jurisdiction) && policy.Jurisdiction == pilot.Jurisdiction
        && ValidId(policy.Version) && NonBlank(policy.InitialStatus, policy.EmployeeGuidance)
        && policy.Modes.Length == 2 && Unique(policy.Modes.Select(mode => mode.Id))
        && policy.Modes.Count(mode => mode.Named) == 1 && policy.Modes.All(mode => NonBlank(mode.Disclosure))
        && policy.Notices.Length > 0 && NonBlank(policy.Notices)
        && policy.UrgentChannels.Length > 0 && NonBlank(policy.UrgentChannels)
        && policy.Categories.Length > 0 && Unique(policy.Categories.Select(category => category.Id))
        && policy.Categories.All(ValidCategory)
        && policy.Signals.Any(signal => signal.Conflict)
        && policy.Signals.All(signal => ValidId(signal.Flag)
            && (signal.SuggestedRoute is null || ValidId(signal.SuggestedRoute))
            && policy.Categories.Any(category => category.Id == signal.CategoryId
                && ValidCondition(signal.When, category.Questions)))
        && ValidQueue(policy.Independent) && ValidQueue(policy.Triage ?? policy.Fallback)
        && new[] { policy.Triage, policy.Fallback }.Where(queue => queue is not null).All(queue =>
            ValidQueue(queue) && queue!.Queue != policy.Independent!.Queue && queue.Grant != policy.Independent.Grant);

    public IntakeForm Form => new(policy.Version!, policy.Modes, policy.Categories, policy.Notices, policy.UrgentChannels);
    public string InitialStatus => policy.InitialStatus!;
    public string Guidance => policy.EmployeeGuidance!;
    public string PolicyStamp { get; } = Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(policy)));

    public IntakeDecision? Evaluate(IntakeSubmission submission, out Dictionary<string, string[]> errors)
    {
        errors = new(StringComparer.Ordinal);
        var mode = policy.Modes.SingleOrDefault(item => item.Id == submission.Mode);
        var category = policy.Categories.SingleOrDefault(item => item.Id == submission.CategoryId);
        if (mode is null)
        {
            errors["mode"] = ["invalid"];
        }
        if (category is null)
        {
            errors["categoryId"] = ["invalid"];
            return null;
        }

        Dictionary<string, string> answers = new(StringComparer.Ordinal);
        foreach (var question in category.Questions)
        {
            if (!Matches(question.When, answers))
            {
                continue;
            }

            var field = $"answers.{question.Id}";
            if (submission.Answers is null || !submission.Answers.TryGetValue(question.Id, out var value)
                || value.ValueKind == JsonValueKind.Null
                || (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())))
            {
                if (question.Required)
                {
                    errors[field] = ["required"];
                }
                continue;
            }

            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } answer
                || answer.Length > question.MaximumLength || answer.Contains('\0')
                || (question.Choices is { Length: > 0 } choices && !choices.Contains(answer, StringComparer.Ordinal)))
            {
                errors[field] = ["invalid"];
                continue;
            }

            answers.Add(question.Id, answer);
        }

        if (errors.Count > 0 || mode is null)
        {
            return null;
        }

        var signals = policy.Signals.Where(signal => signal.CategoryId == category.Id && Matches(signal.When, answers))
            .ToArray();
        var conflict = signals.Any(signal => signal.Conflict);
        return new(mode, category.Id, answers, signals.Select(signal => signal.Flag).Distinct().ToArray(), conflict,
            signals.Select(signal => signal.SuggestedRoute).FirstOrDefault(route => route is not null),
            conflict ? policy.Independent! : (policy.Triage ?? policy.Fallback)!);
    }

    private static bool ValidCategory(IntakeCategory category) => NonBlank(category.Label)
        && category.Questions.Length > 0 && Unique(category.Questions.Select(question => question.Id))
        && category.Questions.Select((question, index) => NonBlank(question.Prompt)
            && question.MaximumLength is > 0 and <= 32000
            && (question.Choices is null || (Unique(question.Choices)
                && question.Choices.All(choice => choice.Length <= question.MaximumLength)))
            && (question.When is null || ValidCondition(question.When, category.Questions.Take(index)))).All(valid => valid);

    private static bool ValidCondition(IntakeCondition condition, IEnumerable<IntakeQuestion> questions) =>
        questions.Any(question => question.Id == condition.QuestionId
            && question.Choices?.Contains(condition.EqualsAnswer, StringComparer.Ordinal) == true);

    private static bool Matches(IntakeCondition? condition, Dictionary<string, string> answers) => condition is null
        || (answers.TryGetValue(condition.QuestionId, out var answer) && answer == condition.EqualsAnswer);

    private static bool ValidQueue(QueueAccess? queue) => queue is not null && ValidId(queue.Queue) && ValidId(queue.Grant);

    private static bool Unique(IEnumerable<string> ids)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return ids.All(id => ValidId(id) && seen.Add(id));
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 128 }
        && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool NonBlank(params string?[] values) => values.All(value => !string.IsNullOrWhiteSpace(value));
}
