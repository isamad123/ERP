using Erp.Kernel.Contracts.Privacy;

namespace Erp.Hrm.Application.Privacy;

/// <summary>
/// The pure rules of the privacy tools (slice S1.53a Build items 3 and 4, rulings Q2 and Q3; GHR-05, FR-HRM-PRV-04). Given what every module holds about a person,
/// the retention period of each category, the end of the person's last employment and whether any of their files is under legal hold, they say for each category
/// whether an erasure may go ahead now, and if not why. They never decide a period: periods are the customer's (or a validated country pack's) settings, and a
/// category whose period is unknown is never erased.
/// </summary>
public static class PrivacyRules
{
    public const string Identity = "identity";

    public const string KindAccess = "access";
    public const string KindErasure = "erasure";
    public const string KindRetention = "retention";

    public const string Submitted = "submitted";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
    public const string Expired = "expired";

    // Outcomes of a category in a plan.
    public const string Allowed = "allowed";
    public const string Refused = "refused";
    public const string Kept = "kept";
    public const string Nothing = "nothing";

    // Reasons (localization keys).
    public const string ActiveEmployment = "privacy.refused.active_employment";
    public const string LegalHold = "privacy.refused.legal_hold";
    public const string RetentionRunning = "privacy.refused.retention";
    public const string RetentionNotSet = "privacy.refused.retention_not_set";
    public const string KeptRecordsRunning = "privacy.refused.kept_records_retention";
    /// <summary>Why the identity stays when a confidential category holds it: it names neither the records nor a day (S1.93, R-2844).</summary>
    public const string LinkedRecords = "privacy.refused.linked_records";
    public const string RetentionFallback = "privacy.warning.retention_fallback";
    public const string RetentionUnvalidated = "privacy.warning.retention_unvalidated";

    // Errors.
    public const string ReasonRequired = "errors.hrm.privacy.reason_required";
    public const string TextTooLong = "errors.hrm.privacy.text_too_long";
    public const string UnknownCategory = "errors.hrm.privacy.unknown_category";
    public const string NothingAllowed = "errors.hrm.privacy.nothing_allowed";
    public const string NotWaiting = "errors.hrm.privacy.not_waiting";
    public const string NotApproved = "errors.hrm.privacy.not_approved";
    public const string Pending = "errors.hrm.privacy.pending";
    public const string OwnRequest = "errors.hrm.privacy.own_request";
    public const string ReceivedInFuture = "errors.hrm.privacy.received_in_future";

    /// <summary>A category with what every module holds of it (records added up; the first module's own block wins).</summary>
    public sealed record CategoryState(PersonalDataCategory Category, int Records, string? Blocked);

    /// <summary>A retention period in months (0: not set) and the settings layer it came from (<c>pack</c> means a country pack's value).</summary>
    public sealed record Period(int Months, string Layer);

    /// <summary>The facts about the person the plan needs.</summary>
    public sealed record Facts(bool ActiveEmployment, DateOnly? LastEnded, bool LegalHold, DateOnly Today);

    /// <summary>One category's line of a plan. <paramref name="Records"/> is null for a confidential category: the number is not told.</summary>
    public sealed record PlanItem(string Category, string Action, string Outcome, int? Records, string? Reason, DateOnly? RetainUntil, IReadOnlyList<string> Warnings, string? Until = null);

    /// <summary>
    /// The categories an erasure covers: the ones asked for (every category when none is named) plus every category that follows the identity when the identity is
    /// asked for (the kernel's account and audit values), in a stable order.
    /// </summary>
    public static IReadOnlyList<CategoryState> Requested(IReadOnlyList<CategoryState> all, IReadOnlyCollection<string> asked)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(asked);
        if (asked.Count == 0)
        {
            return all;
        }

        var withIdentity = asked.Contains(Identity);
        return [.. all.Where(c => asked.Contains(c.Category.Code) || (withIdentity && c.Category.RetentionOf == Identity))];
    }

    /// <summary>
    /// The period of a category (ruling Q3): its own setting when set; otherwise the longest period set for any category, with a warning; otherwise none. A value
    /// that is not a country pack's carries the "not validated" warning, because the law decides the minimum and only a professional can confirm it (AS-4, R-203).
    /// </summary>
    public static (int? Months, IReadOnlyList<string> Warnings) PeriodOf(string retentionKey, IReadOnlyDictionary<string, Period> periods)
    {
        ArgumentNullException.ThrowIfNull(periods);
        if (periods.TryGetValue(retentionKey, out var own) && own.Months > 0)
        {
            return (own.Months, own.Layer == "pack" ? [] : [RetentionUnvalidated]);
        }

        var longest = periods.Values.Where(p => p.Months > 0).Select(p => p.Months).DefaultIfEmpty(0).Max();
        return longest > 0 ? (longest, [RetentionFallback, RetentionUnvalidated]) : (null, []);
    }

    /// <summary>The last day a category's records must be kept: the end of the person's last employment plus the period.</summary>
    public static DateOnly RetainUntil(DateOnly lastEnded, int months) => lastEnded.AddMonths(months);

    /// <summary>
    /// The plan of an erasure (ruling Q2). For each requested category in turn: a kept category stays with its reason; a category the person has no record of
    /// needs nothing; otherwise it is refused while a module blocks it, while any of the person's files is under legal hold, while the person is still employed,
    /// while its period is unknown or still running, and (for the identity and what follows it) while a category whose records must stay attributable to the
    /// person is still within its own period. Everything else is allowed.
    /// </summary>
    public static IReadOnlyList<PlanItem> Plan(IReadOnlyList<CategoryState> all, IReadOnlyCollection<string> asked, IReadOnlyDictionary<string, Period> periods, Facts facts)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(facts);
        var items = new List<PlanItem>();

        // A module's own block of a category that follows the identity holds the whole identity group back (review S1.53a finding 4): the identity, the account and the
        // audit values go together, never the person without the sign-in account that names them.
        var groupBlock = all.FirstOrDefault(c => c.Category.RetentionOf == Identity && c.Records > 0 && c.Blocked is not null)?.Blocked;
        foreach (var state in Requested(all, asked))
        {
            var category = state.Category;
            if (category.Action == PersonalDataActions.Keep)
            {
                items.Add(new PlanItem(category.Code, category.Action, Kept, category.Confidential ? null : state.Records, category.KeepReason, null, []));
                continue;
            }

            if (state.Records == 0)
            {
                items.Add(new PlanItem(category.Code, category.Action, Nothing, 0, null, null, []));
                continue;
            }

            string? refusal = state.Blocked ?? (facts.LegalHold ? LegalHold : facts.ActiveEmployment ? ActiveEmployment : null);
            var (months, warnings) = PeriodOf(category.RetentionOf, periods);
            DateOnly? until = null;
            if (refusal is null && facts.LastEnded is not { } ended)
            {
                refusal = ActiveEmployment; // never employed and not ended: treated as not ended (nothing tells when the retention starts)
            }
            else if (refusal is null && months is null)
            {
                refusal = RetentionNotSet;
            }
            else if (refusal is null)
            {
                until = RetainUntil(facts.LastEnded!.Value, months!.Value);
                if (facts.Today <= until)
                {
                    refusal = RetentionRunning;
                }
            }

            string? gate = null;
            if (refusal is null && category.RetentionOf == Identity)
            {
                foreach (var kept in all.Where(c => c.Category.AttributesIdentity && c.Records > 0 && !c.Category.Confidential))
                {
                    // S1.72b (CR-166, R-1296): a kept category its module blocks (a party to an open employee-relations case) holds the identity whatever its period.
                    if (kept.Blocked is not null)
                    {
                        refusal = kept.Blocked;
                        gate = kept.Category.Code;
                        break;
                    }

                    var (keptMonths, _) = PeriodOf(kept.Category.RetentionOf, periods);
                    if (keptMonths is null)
                    {
                        refusal = RetentionNotSet;
                        gate = kept.Category.Code;
                        break;
                    }

                    var keptUntil = RetainUntil(facts.LastEnded!.Value, keptMonths.Value);
                    if (facts.Today <= keptUntil)
                    {
                        refusal = KeptRecordsRunning;
                        gate = kept.Category.Code;
                        until = until is { } u && u > keptUntil ? u : keptUntil;
                        break;
                    }
                }
            }

            if (refusal is null && category.RetentionOf == Identity && groupBlock is not null)
            {
                refusal = groupBlock;
            }

            // Last, so that any other reason is told instead: a confidential category holds the identity back (its module's block, its period unknown or still running) without being named (S1.93, R-2844).
            if (refusal is null && category.RetentionOf == Identity && all.Any(c => HoldsBack(c, periods, facts)))
            {
                refusal = LinkedRecords;
                until = null;
            }

            items.Add(refusal is null
                ? new PlanItem(category.Code, category.Action, Allowed, state.Records, null, until, warnings)
                : new PlanItem(category.Code, category.Action, Refused, state.Records, refusal, until, warnings, gate));
        }

        return items;
    }

    private static bool HoldsBack(CategoryState state, IReadOnlyDictionary<string, Period> periods, Facts facts) =>
        state is { Category: { AttributesIdentity: true, Confidential: true }, Records: > 0 }
        && (state.Blocked is not null || PeriodOf(state.Category.RetentionOf, periods).Months is not { } months || facts.Today <= RetainUntil(facts.LastEnded!.Value, months));

    /// <summary>The category codes of a plan that may be applied.</summary>
    public static IReadOnlyList<string> AllowedCategories(IReadOnlyList<PlanItem> plan) => [.. plan.Where(i => i.Outcome == Allowed).Select(i => i.Category)];

    /// <summary>Adds up the holdings of the modules per category (a category no module holds has 0 records).</summary>
    public static IReadOnlyList<CategoryState> States(IReadOnlyList<PersonalDataCategory> categories, IReadOnlyList<PersonalDataHolding> holdings)
    {
        ArgumentNullException.ThrowIfNull(categories);
        ArgumentNullException.ThrowIfNull(holdings);
        return [.. categories.Select(c => new CategoryState(c, holdings.Where(h => h.Category == c.Code).Sum(h => h.Records), holdings.FirstOrDefault(h => h.Category == c.Code && h.Blocked is not null)?.Blocked))];
    }
}
