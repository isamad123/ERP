using System.Text.Json;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Contracts.Separations;

namespace Erp.Hrm.Application.Separations;

/// <summary>The notice and last working day worked out for a separation.</summary>
public sealed record NoticePlan(int NoticeDays, DateOnly FullNoticeDay, DateOnly LastWorkingDay, int? ShortfallDays);

/// <summary>
/// The pure rules of separations (slice S1.25b; FR-HRM-ONB-03, -06, -12, -14): the notice days of a <c>notice_period</c> policy by length of service, the last working day (submission plus notice, or
/// the day asked for with the shortfall in days, ruling Q6: days only, never money), the letters proposed for an exit kind, and the checks of a probation proposal. No clock, no database, no
/// number of its own: every number comes from a policy or from the request.
/// </summary>
public static class SeparationRules
{
    public const string NoticePolicyType = "notice_period";
    public const int MostNote = 1000;

    /// <summary>Whole months of service on a date (the day of the month counts: 1 Jan to 31 Jan is 0 months, to 1 Feb is 1).</summary>
    public static int ServiceMonths(DateOnly serviceStart, DateOnly asOf)
    {
        if (asOf <= serviceStart)
        {
            return 0;
        }

        var months = ((asOf.Year - serviceStart.Year) * 12) + asOf.Month - serviceStart.Month;
        return asOf.Day < serviceStart.Day ? Math.Max(0, months - 1) : months;
    }

    /// <summary>The first (only: the type has cardinality one) matching policy of a resolution, or null.</summary>
    public static PolicyMatch? FirstMatch(PolicyResolution? resolution) => resolution is { Matches.Count: > 0 } ? resolution.Matches[0] : null;

    /// <summary>The days of notice the policy gives for a length of service: the band with the greatest <c>serviceMonthsFrom</c> not above the months of service; null when the policy has no band for it.</summary>
    public static int? NoticeDays(PolicyMatch? policy, int serviceMonths)
    {
        if (policy is null || policy.Parameters.ValueKind != JsonValueKind.Object || !policy.Parameters.TryGetProperty("bands", out var bands) || bands.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        int? best = null;
        var from = -1;
        foreach (var band in bands.EnumerateArray())
        {
            if (band.ValueKind == JsonValueKind.Object && band.TryGetProperty("serviceMonthsFrom", out var f) && f.TryGetInt32(out var start)
                && band.TryGetProperty("days", out var d) && d.TryGetInt32(out var days) && start <= serviceMonths && start > from)
            {
                best = days;
                from = start;
            }
        }

        return best;
    }

    /// <summary>
    /// Last working day: with no day asked for, the submission date plus the notice; a day asked for is the last working day (earlier than the notice records the shortfall in days, later records none).
    /// A day before the submission date is refused by the caller.
    /// </summary>
    public static NoticePlan Plan(DateOnly submittedOn, int noticeDays, DateOnly? requested)
    {
        var full = submittedOn.AddDays(noticeDays);
        var last = requested ?? full;
        var shortfall = last < full ? full.DayNumber - last.DayNumber : (int?)null;
        return new NoticePlan(noticeDays, full, last, shortfall);
    }

    /// <summary>The letter types proposed for an exit (they are made only when HR asks; a type the customer switched off is left out by the caller).</summary>
    public static IReadOnlyList<string> ProposedLetters(string kind) => kind switch
    {
        SeparationStatuses.Resignation => ["resignation_acceptance", "relieving", "experience"],
        "death" => [],
        "absconding" => ["relieving"],
        _ => ["relieving", "experience"],
    };

    /// <summary>Whether a separation of this status is still open (it blocks a second one for the employment).</summary>
    public static bool IsOpen(string status) => status is SeparationStatuses.Submitted or SeparationStatuses.Accepted;

    /// <summary>Checks a probation proposal against the record's last day and the policy's longest extension in months (null: no limit). Maps a field to localization keys.</summary>
    public static Dictionary<string, string[]> CheckProposal(ProbationProposal proposal, DateOnly currentEnd, int? extensionMonthsMax)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (proposal.Outcome is null || !SeparationStatuses.Outcomes.Contains(proposal.Outcome))
        {
            errors["outcome"] = [SeparationErrors.OutcomeInvalid];
            return errors;
        }

        if (proposal.Comments is { Length: > MostNote })
        {
            errors["comments"] = [SeparationErrors.NoteTooLong];
        }

        if (proposal.Outcome == "not_confirm" && string.IsNullOrWhiteSpace(proposal.Comments))
        {
            errors["comments"] = [SeparationErrors.CommentsRequired];
        }

        if (proposal.Outcome == "extend")
        {
            if (proposal.ExtendTo is not { } to || to <= currentEnd)
            {
                errors["extendTo"] = [SeparationErrors.ExtensionDate];
            }
            else if (extensionMonthsMax is { } max && to > currentEnd.AddMonths(max))
            {
                errors["extendTo"] = [SeparationErrors.ExtensionTooLong];
            }
        }

        return errors;
    }
}
