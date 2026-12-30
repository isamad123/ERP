using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Checklists;
using Erp.Hrm.Application.Forms;

namespace Erp.Hrm.Application.Performance;

/// <summary>One band of the customer's outcome rules: a final score from <see cref="Min"/> to <see cref="Max"/> (both included) suggests <see cref="Suggestion"/>.</summary>
public sealed record OutcomeBand(decimal Min, decimal Max, string Suggestion);

/// <summary>The combined answers of one anonymous group, as numbers and comments with no name, no time and no order of arrival.</summary>
public sealed record AggregateBlock(string BlockId, string Kind, int Count, decimal? Average, IReadOnlyDictionary<string, int>? Counts);

/// <summary>One comment of an anonymous group; <see cref="BlockId"/> names the question, never the person.</summary>
public sealed record AggregateComment(string BlockId, string Text);

/// <summary>The combined result of an anonymous group: how many answered, their average score, per block averages and counts, and the comments sorted by question and text.</summary>
public sealed record ReviewAggregate(int Count, decimal? AverageScore, IReadOnlyList<AggregateBlock> Blocks, IReadOnlyList<AggregateComment> Comments);

/// <summary>
/// Pure rules of reviews (slice S1.49b; FR-HRM-PRF-04, PRF-09, CR-113): which review types are anonymous and which form role each type answers, the minimum number of respondents, the combined result of
/// an anonymous group (decimal, with no name and no order that could point to a person), the final rating and the customer's outcome bands. No number is built in: the minimum, the bands and the
/// rating scale are the customer's data.
/// </summary>
public static class ReviewRules
{
    public const string TypeInvalid = "errors.hrm.performance.review_type_invalid";
    public const string ReviewerRequired = "errors.hrm.performance.reviewer_required";
    public const string ReviewerUnknown = "errors.hrm.performance.reviewer_unknown";
    public const string ReviewerIsSubject = "errors.hrm.performance.reviewer_is_subject";
    public const string ReviewerDuplicate = "errors.hrm.performance.reviewer_duplicate";
    public const string GroupComplete = "errors.hrm.performance.group_complete";
    public const string EndedByKind = "errors.hrm.performance.ended_by_kind";
    public const string TypeNotInCycle = "errors.hrm.performance.review_type_not_in_cycle";
    public const string ProposeOnlyPeers = "errors.hrm.performance.propose_only_peers";
    public const string AssignmentUnknown = "errors.hrm.performance.assignment_unknown";
    public const string NotProposed = "errors.hrm.performance.not_proposed";
    public const string OwnProposalDecision = "errors.hrm.performance.own_proposal_decision";
    public const string AssignmentNotOpen = "errors.hrm.performance.assignment_not_open";
    public const string AssignmentClosed = "errors.hrm.performance.assignment_closed";
    public const string NotYourReview = "errors.hrm.performance.not_your_review";
    public const string ReviewNotOpen = "errors.hrm.performance.review_not_open";
    public const string FormNotReady = "errors.hrm.performance.review_form_not_ready";
    public const string AlreadySubmitted = "errors.hrm.performance.review_already_submitted";
    public const string NothingToSign = "errors.hrm.performance.nothing_to_sign";
    public const string SignoffWaiting = "errors.hrm.performance.signoff_waiting";
    public const string SignedOff = "errors.hrm.performance.already_signed_off";
    public const string NotSignedOff = "errors.hrm.performance.not_signed_off";
    public const string AlreadyAcknowledged = "errors.hrm.performance.already_acknowledged";
    public const string OnlySubjectAcknowledges = "errors.hrm.performance.only_subject_acknowledges";
    public const string OutcomeRulesInvalid = "errors.hrm.performance.outcome_rules_invalid";
    public const string NotEligibleLeft = "errors.hrm.performance.outcome_not_active";
    public const string NotEligibleNoSuggestion = "errors.hrm.performance.outcome_no_suggestion";

    public const int MaxBands = 20;
    public const int MaxText = 2000;

    public static IReadOnlyList<string> Types { get; } = ["self", "manager", "skip_level", "peer", "360"];

    /// <summary>The types a person puts on someone's review by hand (self is automatic).</summary>
    public static IReadOnlyList<string> AssignableTypes { get; } = ["manager", "skip_level", "peer", "360"];

    public static IReadOnlyList<string> Suggestions { get; } = ["increment", "bonus", "promotion", "none"];

    /// <summary>Peer and 360 answers are anonymous; self, manager and skip-level answers are named (the database holds the same rule).</summary>
    public static bool IsAnonymous(string reviewType) => reviewType is "peer" or "360";

    /// <summary>The phase of the round whose deadline is the date of a review of this kind.</summary>
    public static string PhaseOf(string reviewType) => reviewType == "self" ? "self_review" : "manager_review";

    /// <summary>The reminder days of the setting <c>hrm.prf.reminder_days</c> (1 to 90, the longest first).</summary>
    public static IReadOnlyList<int> Leads(IEnumerable<string> values) => ChecklistRules.Leads(values);

    /// <summary>The reminder stage a waiting review is in (<c>before:N</c>), or null: none has begun, none is set, or the deadline has come (then the notice of the phase speaks).</summary>
    public static string? ReminderOn(DateOnly? due, DateOnly today, IEnumerable<int> leads) =>
        due is { } d && d > today && ChecklistRules.StageOn(d, today, leads) is { } stage && stage.StartsWith("before:", StringComparison.Ordinal) ? stage : null;

    public static bool IsNewReminder(string? stage, string? lastSent, IEnumerable<int> leads) => ChecklistRules.IsNew(stage, lastSent, leads);

    /// <summary>The form role whose sections a type answers: the person themself answers the employee sections, every other reviewer the manager sections.</summary>
    public static string RoleOf(string reviewType) => reviewType == "self" ? FormRoles.Employee : FormRoles.Manager;

    /// <summary>The fewest people whose answers are ever combined, whatever the setting: the answer of a single person is that person's, so a minimum of 1 would not be anonymous (R-392).</summary>
    public const int AbsoluteFloor = 2;

    /// <summary>Anonymous answers are shown only when at least the minimum number answered (and never fewer than <see cref="AbsoluteFloor"/>); a minimum of 0 (not set) means they are never shown (Q3).</summary>
    public static bool MinimumMet(int answered, int minimum) => minimum > 0 && answered >= Math.Max(minimum, AbsoluteFloor);

    /// <summary>Whether an assignment in this status may still bring an answer: a waiting proposal too. Only a submitted, declined or cancelled one is finished (R-3571).</summary>
    public static bool StillAsked(string status) => status is not ("submitted" or "declined" or "cancelled");

    /// <summary>
    /// Whether the combined result of an anonymous kind is shown (R-3571): once, when nobody of that kind is still asked, and with at least the smallest number of answers. Until then not even the number of
    /// answers is said.
    /// </summary>
    public static bool CombinedShown(bool stillAsked, int answered, int minimum) => !stillAsked && MinimumMet(answered, minimum);

    /// <summary>
    /// Whether the group of an anonymous kind is complete (R-3557): its combined result is shown or was shown before, so nobody else is asked or proposed for that kind.
    /// </summary>
    public static bool GroupIsComplete(string reviewType, IReadOnlyCollection<string> statuses, int minimum, DateTimeOffset? shownAt = null)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        return IsAnonymous(reviewType) && (shownAt is not null || CombinedShown(statuses.Any(StillAsked), statuses.Count(s => s == "submitted"), minimum));
    }

    /// <summary>
    /// How many were invited to an anonymous kind (every approved assignment that was not cancelled), or null when the number would tell how many answered: nobody is asked any more and the result stays withheld. 0 when nobody was ever asked.
    /// </summary>
    public static int? InvitedShown(IReadOnlyCollection<string> statuses, int minimum)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        return statuses.Count == 0 || statuses.Any(StillAsked) || MinimumMet(statuses.Count(s => s == "submitted"), minimum) ? statuses.Count(s => s is "pending" or "submitted" or "declined") : null;
    }

    /// <summary>The smallest number as it is held to and said: 0 while the customer set none (then never shown), else at least <see cref="AbsoluteFloor"/> (G33: a page never promises "at least 0" or "at least 1").</summary>
    public static int HeldMinimum(int setting) => setting <= 0 ? 0 : Math.Max(setting, AbsoluteFloor);

    /// <summary>The next participant status after an answer is submitted: only forward, never back (not_started, goals_set, self_review, manager_review, signed_off).</summary>
    public static string StatusAfterSubmit(string current, string reviewType)
    {
        var target = reviewType switch { "self" => "self_review", "manager" => "manager_review", _ => current };
        string[] order = ["not_started", "goals_set", "self_review", "manager_review", "signed_off"];
        var from = Array.IndexOf(order, current);
        var to = Array.IndexOf(order, target);
        return from < 0 || to < 0 || to <= from ? current : target;
    }

    // ------------------------------------------------------------------ aggregates

    /// <summary>
    /// Combines the answers of one anonymous group. Numbers (ratings, competencies, numbers) are averaged in decimal to four places, yes or no and choices are counted, and every comment is
    /// listed by question and text only: the order of arrival, the time and the person are not kept.
    /// </summary>
    public static ReviewAggregate Aggregate(FormSchemaDocument schema, IReadOnlyList<JsonElement> answers, IReadOnlyList<decimal?> scores)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(answers);
        ArgumentNullException.ThrowIfNull(scores);
        var blocks = new List<AggregateBlock>();
        var comments = new List<AggregateComment>();
        foreach (var block in FormRules.Visible(schema, [FormRoles.Manager]).Where(b => b.Kind != FormBlockKinds.Section))
        {
            var values = answers.Select(a => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(block.Id, out var v) && v.ValueKind != JsonValueKind.Null ? v : (JsonElement?)null)
                .Where(v => v is not null).Select(v => v!.Value).ToList();
            switch (block.Kind)
            {
                case FormBlockKinds.Rating:
                case FormBlockKinds.Number:
                    var numbers = values.Select(Number).Where(n => n is not null).Select(n => n!.Value).ToList();
                    blocks.Add(new AggregateBlock(block.Id, block.Kind, numbers.Count, Average(numbers), null));
                    break;
                case FormBlockKinds.Competency:
                    var ratings = values.Select(v => v.ValueKind == JsonValueKind.Object && v.TryGetProperty("rating", out var r) ? Number(r) : null).Where(n => n is not null).Select(n => n!.Value).ToList();
                    blocks.Add(new AggregateBlock(block.Id, block.Kind, ratings.Count, Average(ratings), null));
                    comments.AddRange(values.Where(v => v.ValueKind == JsonValueKind.Object && v.TryGetProperty("comment", out var c) && c.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(c.GetString()))
                        .Select(v => new AggregateComment(block.Id, v.GetProperty("comment").GetString()!.Trim())));
                    break;
                case FormBlockKinds.YesNo:
                    blocks.Add(new AggregateBlock(block.Id, block.Kind, values.Count, null, new SortedDictionary<string, int>(StringComparer.Ordinal)
                    {
                        ["yes"] = values.Count(v => v.ValueKind == JsonValueKind.True),
                        ["no"] = values.Count(v => v.ValueKind == JsonValueKind.False),
                    }));
                    break;
                case FormBlockKinds.Choice:
                    blocks.Add(new AggregateBlock(block.Id, block.Kind, values.Count, null, Tally(values.Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!))));
                    break;
                case FormBlockKinds.MultiChoice:
                    blocks.Add(new AggregateBlock(block.Id, block.Kind, values.Count, null, Tally(values.Where(v => v.ValueKind == JsonValueKind.Array).SelectMany(v => v.EnumerateArray()).Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!))));
                    break;
                default:
                    comments.AddRange(values.Where(v => v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())).Select(v => new AggregateComment(block.Id, v.GetString()!.Trim())));
                    break;
            }
        }

        var present = scores.Where(s => s is not null).Select(s => s!.Value).ToList();
        return new ReviewAggregate(answers.Count, Average(present), blocks,
            [.. comments.OrderBy(c => c.BlockId, StringComparer.Ordinal).ThenBy(c => c.Text, StringComparer.Ordinal)]);
    }

    private static SortedDictionary<string, int> Tally(IEnumerable<string> picked)
    {
        var tally = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in picked)
        {
            tally[p] = tally.GetValueOrDefault(p) + 1;
        }

        return tally;
    }

    private static decimal? Average(List<decimal> numbers) =>
        numbers.Count == 0 ? null : decimal.Round(numbers.Sum() / numbers.Count, 4, MidpointRounding.AwayFromZero);

    private static decimal? Number(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetDecimal(out var d) => d,
        JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    };

    // ------------------------------------------------------------------ rating and outcomes

    /// <summary>The final rating shown with the exact score: the score rounded to the nearest whole point of the form's rating scale (half away from zero), kept inside the scale.</summary>
    public static string FinalRating(decimal score, FormScale? scale)
    {
        var step = decimal.Round(score, 0, MidpointRounding.AwayFromZero);
        if (scale is not null)
        {
            step = Math.Min(Math.Max(step, scale.Min), scale.Max);
        }

        return step.ToString("0", CultureInfo.InvariantCulture);
    }

    /// <summary>Every final rating a scale can give, lowest first (G8, R-3318); none without a scale: a rating is then any whole number.</summary>
    public static IReadOnlyList<string> Ratings(FormScale? scale) =>
        scale is null || scale.Max < scale.Min ? [] : [.. Enumerable.Range(scale.Min, scale.Max - scale.Min + 1).Select(n => FinalRating(n, scale))];

    /// <summary>The scale of the first weighted competency a form asks the manager (the scale its final rating is read on), or null.</summary>
    public static FormScale? RatingScale(FormSchemaDocument schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        var block = FormRules.Visible(schema, [FormRoles.Manager]).FirstOrDefault(b => b.Kind == FormBlockKinds.Competency && b.Weight is > 0m);
        return block?.Scale is { } code ? schema.Scales.FirstOrDefault(s => s.Code == code) : null;
    }

    /// <summary>Reads the customer's outcome bands: at most <see cref="MaxBands"/>, each with a minimum not above its maximum and a known suggestion, no two overlapping. Empty or absent means no suggestion is ever made.</summary>
    public static (IReadOnlyList<OutcomeBand>? Bands, string? Error) ParseOutcomeRules(JsonElement? json)
    {
        if (json is null || json.Value.ValueKind == JsonValueKind.Null)
        {
            return ([], null);
        }

        if (json.Value.ValueKind != JsonValueKind.Array || json.Value.GetArrayLength() > MaxBands)
        {
            return (null, OutcomeRulesInvalid);
        }

        var bands = new List<OutcomeBand>();
        foreach (var item in json.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("minScore", out var lo) || !item.TryGetProperty("maxScore", out var hi)
                || Number(lo) is not { } min || Number(hi) is not { } max || min > max
                || !item.TryGetProperty("suggestion", out var s) || s.ValueKind != JsonValueKind.String || !Suggestions.Contains(s.GetString()!))
            {
                return (null, OutcomeRulesInvalid);
            }

            bands.Add(new OutcomeBand(min, max, s.GetString()!));
        }

        var ordered = bands.OrderBy(b => b.Min).ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].Min <= ordered[i - 1].Max)
            {
                return (null, OutcomeRulesInvalid);
            }
        }

        return (bands, null);
    }

    public static string OutcomeRulesJson(IReadOnlyList<OutcomeBand> bands) =>
        JsonSerializer.Serialize(bands.Select(b => new { minScore = b.Min.ToString(CultureInfo.InvariantCulture), maxScore = b.Max.ToString(CultureInfo.InvariantCulture), suggestion = b.Suggestion }));

    /// <summary>The suggestion of the band the score falls in, or none (no rule, no suggestion).</summary>
    public static string SuggestionFor(decimal score, IReadOnlyList<OutcomeBand> bands) =>
        bands.FirstOrDefault(b => score >= b.Min && score <= b.Max)?.Suggestion ?? "none";

    /// <summary>
    /// The suggestion of a review whose rating may have been calibrated (R-3872): the bands are bands of the score, and the score belongs to the review, so another rating in force is read as the score it stands
    /// for. A rating in force that is no number (a form without a scale) leaves the review's own suggestion.
    /// </summary>
    public static string SuggestionInForce(decimal score, string? ownRating, string? ratingInForce, IReadOnlyList<OutcomeBand> bands) =>
        !string.Equals(ownRating, ratingInForce, StringComparison.Ordinal) && decimal.TryParse(ratingInForce, NumberStyles.Number, CultureInfo.InvariantCulture, out var calibrated)
            ? SuggestionFor(calibrated, bands)
            : SuggestionFor(score, bands);

    /// <summary>Whether a signed-off person is eligible for what the review suggests: still in service (not on notice) and the review suggests something.</summary>
    public static (bool Eligible, string? Reason) Eligibility(string employmentStatus, string suggestion)
    {
        if (employmentStatus != "active")
        {
            return (false, NotEligibleLeft);
        }

        return suggestion == "none" ? (false, NotEligibleNoSuggestion) : (true, null);
    }
}
