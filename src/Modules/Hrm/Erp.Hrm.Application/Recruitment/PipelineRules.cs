using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>Codes of recruitment part b (slice S1.66b): stage history kinds, the actions a stage may require, the metrics of automatic rejection.</summary>
public static class PipelineCodes
{
    public const string Move = "move";
    public const string Reject = "reject";
    public const string Withdraw = "withdraw";
    public const string Reopen = "reopen";
    public const string AutoReject = "auto_reject";

    public const string ReviewResolved = "review_resolved";
    public const string InterviewCompleted = "interview_completed";
    public const string ScorecardsSubmitted = "scorecards_submitted";
    public const string AssessmentReceived = "assessment_received";
    public const string ReferenceCheckCompleted = "reference_check_completed";

    public const string MetricAssessmentScore = "assessment_score";
    public const string MetricScorecardAverage = "scorecard_average";

    public const string RejectReasonList = "hrm.reject_reasons";

    /// <summary>The actions a stage may require before an application leaves it.</summary>
    public static readonly string[] Actions = [ReviewResolved, InterviewCompleted, ScorecardsSubmitted, AssessmentReceived, ReferenceCheckCompleted];

    public static readonly string[] Metrics = [MetricAssessmentScore, MetricScorecardAverage];
}

/// <summary>What is known about an application when its stage is judged (read by the service in one place).</summary>
public sealed record ApplicationFacts(
    bool ReviewResolved,
    bool InterviewCompleted,
    int SubmittedScorecards,
    int OpenScorecards,
    bool AssessmentReceived,
    bool ReferenceCheckCompleted,
    decimal? ScorecardAverage,
    decimal? AssessmentFraction);

/// <summary>A stage as the rules see it.</summary>
public sealed record StageRule(Guid Id, string Code, int SortOrder, IReadOnlyList<string> RequiredActions, JsonElement? AutoReject, bool Active);

/// <summary>The automatic rejection rule that fired and the figure it saw (written to the stage history as the rule).</summary>
public sealed record AutoRejectHit(string Metric, string Op, decimal Threshold, decimal Seen, string? ReasonCode);

/// <summary>Pure rules of pipelines and stage moves (FR-HRM-REC-05). No number is built in: every threshold is the customer's.</summary>
public static class PipelineRules
{
    /// <summary>The required actions that are not done yet, in the order the stage lists them.</summary>
    public static IReadOnlyList<string> MissingActions(IEnumerable<string> required, ApplicationFacts facts)
    {
        ArgumentNullException.ThrowIfNull(required);
        ArgumentNullException.ThrowIfNull(facts);
        List<string> missing = [];
        foreach (var action in required)
        {
            var done = action switch
            {
                PipelineCodes.ReviewResolved => facts.ReviewResolved,
                PipelineCodes.InterviewCompleted => facts.InterviewCompleted,
                PipelineCodes.ScorecardsSubmitted => facts.SubmittedScorecards > 0 && facts.OpenScorecards == 0,
                PipelineCodes.AssessmentReceived => facts.AssessmentReceived,
                PipelineCodes.ReferenceCheckCompleted => facts.ReferenceCheckCompleted,
                _ => true,
            };
            if (!done)
            {
                missing.Add(action);
            }
        }

        return missing;
    }

    /// <summary>The stage code is a short lower-case code.</summary>
    public static bool ValidCode(string? code) =>
        code is { Length: >= 1 and <= 40 } && code.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-') && char.IsAsciiLetterLower(code[0]);

    /// <summary>Problems of one stage as written (empty when it is acceptable): the code, the actions, the automatic rule.</summary>
    public static IReadOnlyList<string> CheckStage(string? code, IReadOnlyList<string>? actions, JsonElement? autoReject)
    {
        List<string> problems = [];
        if (!ValidCode(code))
        {
            problems.Add("code");
        }

        if (actions is not null && (actions.Any(a => !PipelineCodes.Actions.Contains(a, StringComparer.Ordinal)) || actions.Distinct(StringComparer.Ordinal).Count() != actions.Count))
        {
            problems.Add("requiredActions");
        }

        if (autoReject is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } rule && ParseRule(rule) is null)
        {
            problems.Add("autoReject");
        }

        return problems;
    }

    private static (string Metric, string Op, decimal Value, string? Reason)? ParseRule(JsonElement rule)
    {
        if (rule.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var allowed = new[] { "metric", "op", "value", "reasonCode" };
        if (rule.EnumerateObject().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal)))
        {
            return null;
        }

        if (!rule.TryGetProperty("metric", out var m) || m.ValueKind != JsonValueKind.String || !PipelineCodes.Metrics.Contains(m.GetString()!, StringComparer.Ordinal)
            || !rule.TryGetProperty("op", out var o) || o.ValueKind != JsonValueKind.String || o.GetString() is not ("lt" or "lte")
            || !rule.TryGetProperty("value", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetDecimal(out var value))
        {
            return null;
        }

        string? reason = null;
        if (rule.TryGetProperty("reasonCode", out var r) && r.ValueKind == JsonValueKind.String)
        {
            reason = r.GetString();
            if (string.IsNullOrWhiteSpace(reason) || reason.Length > 40)
            {
                return null;
            }
        }

        return (m.GetString()!, o.GetString()!, value, reason);
    }

    /// <summary>
    /// Whether the stage's automatic rejection rule fires on what is known (REC-05). A metric that is not known yet never fires. The assessment figure is a
    /// fraction of its maximum (a score of 6 of 10 is 0.6); the rule's value is in the same unit as the metric.
    /// </summary>
    public static AutoRejectHit? EvaluateAutoReject(JsonElement? rule, ApplicationFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (rule is not { } r || ParseRule(r) is not { } parsed)
        {
            return null;
        }

        var seen = parsed.Metric == PipelineCodes.MetricAssessmentScore ? facts.AssessmentFraction : facts.ScorecardAverage;
        if (seen is not { } figure)
        {
            return null;
        }

        var fires = parsed.Op == "lt" ? figure < parsed.Value : figure <= parsed.Value;
        return fires ? new AutoRejectHit(parsed.Metric, parsed.Op, parsed.Value, figure, parsed.Reason) : null;
    }

    /// <summary>The stage after the given one in the pipeline's order, ignoring retired stages; null at the end.</summary>
    public static StageRule? NextStage(IEnumerable<StageRule> stages, Guid? currentId)
    {
        ArgumentNullException.ThrowIfNull(stages);
        var ordered = stages.Where(s => s.Active).OrderBy(s => s.SortOrder).ToList();
        if (currentId is null)
        {
            return ordered.Count > 1 ? ordered[1] : null;
        }

        var index = ordered.FindIndex(s => s.Id == currentId);
        return index >= 0 && index + 1 < ordered.Count ? ordered[index + 1] : null;
    }

    /// <summary>The stage an application is in: its own, or the first active stage of its pipeline when it has none yet.</summary>
    public static StageRule? Effective(IEnumerable<StageRule> stages, Guid? stageId)
    {
        ArgumentNullException.ThrowIfNull(stages);
        var list = stages.ToList();
        return (stageId is { } id ? list.Find(s => s.Id == id) : null) ?? list.Where(s => s.Active).OrderBy(s => s.SortOrder).FirstOrDefault();
    }

    /// <summary>The percent to show for a fraction, for texts; kept out of the stored value.</summary>
    public static string Fraction(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}
