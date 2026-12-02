using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.Checklists;

namespace Erp.Hrm.Application.Compliance;

/// <summary>The statuses of a compliance task (hrm.compliance_tasks.status).</summary>
public static class ComplianceStatuses
{
    public const string Upcoming = "upcoming";
    public const string Due = "due";
    public const string Filed = "filed";
    public const string Overdue = "overdue";
    public const string NotApplicable = "not_applicable";

    public static bool IsOpen(string status) => status is Upcoming or Due or Overdue;
}

/// <summary>Localization keys of refusals of the compliance services.</summary>
public static class ComplianceErrors
{
    public const string CodeRequired = "errors.hrm.compliance.code_required";
    public const string CodeTaken = "errors.hrm.compliance.code_taken";
    public const string NameRequired = "errors.hrm.compliance.name_required";
    public const string AuthorityRequired = "errors.hrm.compliance.authority_required";
    public const string CompanyRequired = "errors.hrm.compliance.company_required";
    public const string RecurrenceInvalid = "errors.hrm.compliance.recurrence_invalid";
    public const string LeadDaysInvalid = "errors.hrm.compliance.lead_days_invalid";
    public const string DatesOrder = "errors.hrm.compliance.dates_order";
    public const string RoleUnknown = "errors.hrm.compliance.role_unknown";
    public const string TemplateUnknown = "errors.hrm.compliance.template_unknown";
    public const string NotOpen = "errors.hrm.compliance.task_not_open";
    public const string ProofRequired = "errors.hrm.compliance.proof_required";
    public const string ProofNotClean = "errors.hrm.compliance.proof_not_clean";
    public const string FiledOnInvalid = "errors.hrm.compliance.filed_on_invalid";
    public const string ReasonRequired = "errors.hrm.compliance.reason_required";
    public const string OwnerUnknown = "errors.hrm.compliance.owner_unknown";
    public const string KindInvalid = "errors.hrm.compliance.kind_invalid";
    public const string ColumnsInvalid = "errors.hrm.compliance.columns_invalid";
    public const string ColumnUnknown = "errors.hrm.compliance.column_unknown";
    public const string FileTypeInvalid = "errors.hrm.compliance.file_type_invalid";
    public const string PackTemplateLocked = "errors.hrm.compliance.pack_template_kind_locked";
    public const string UnknownRegister = "errors.hrm.compliance.register_unknown";
    public const string RunRequired = "errors.hrm.compliance.run_required";
    public const string RunNotFinal = "errors.hrm.compliance.run_not_final";
    public const string PeriodRequired = "errors.hrm.compliance.period_required";
    public const string RangeTooLong = "errors.hrm.compliance.range_too_long";
    public const string TemplateNotRegister = "errors.hrm.compliance.template_not_register";
    public const string PackRefused = "errors.hrm.compliance.pack_template_refused";
}

/// <summary>
/// The recurrence of an obligation, as the customer or a validated pack states it (no value is built in; AS-4): <c>frequency</c> (monthly, quarterly, half_yearly, annual), <c>anchorMonth</c>
/// (1 to 12, the month a yearly cycle starts in; 1 for a calendar-year cycle), <c>dueMonthsAfter</c> (0 to 12 months after the month the period ends in) and <c>dueDay</c> (1 to 31, clamped to the
/// month's last day). A period due in the month it ends in must be due on its last day (dueDay 31).
/// S1.54b (gap G5, CR-126): <c>weekly</c> takes instead <c>weekEndsOn</c> (1 Monday to 7 Sunday, the last day of each week) and <c>dueDaysAfter</c> (0 to 60 days after
/// the week's last day); the monthly fields are not given. Both are the customer's or a pack's (a tax deposit due seven days after each week ending on Sunday is
/// <c>{frequency: weekly, weekEndsOn: 7, dueDaysAfter: 7}</c>), never the product's.
/// </summary>
public sealed record Recurrence(string Frequency, int AnchorMonth, int DueMonthsAfter, int DueDay, int? WeekEndsOn = null, int? DueDaysAfter = null)
{
    public const string Weekly = "weekly";

    public int Months => Frequency switch { "monthly" => 1, "quarterly" => 3, "half_yearly" => 6, _ => 12 };

    public bool IsWeekly => Frequency == Weekly;
}

/// <summary>One period of an obligation with its dates and label.</summary>
public sealed record CompliancePeriod(string Label, DateOnly Start, DateOnly End, DateOnly Due);

/// <summary>Pure rules of the compliance calendar (slice S1.46a Build item 1; FR-HRM-CPL-01). No statutory deadline rule lives here: periods and due dates follow the stated recurrence.</summary>
public static class ComplianceRules
{
    public static readonly string[] Frequencies = ["weekly", "monthly", "quarterly", "half_yearly", "annual"];
    public const int MostDueDaysAfter = 60;
    public const int MostLeadDays = 90;
    public const int MostLeads = 6;
    public const int MostNote = 500;

    /// <summary>A code as a whole-text ILIKE pattern (backslash, % and _ escaped), so codes compare without case and without a culture.</summary>
    public static string Like(string code) => code.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>The recurrence of a JSON value, or the field error key.</summary>
    public static (Recurrence? Value, string? Error) ParseRecurrence(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            return (null, ComplianceErrors.RecurrenceInvalid);
        }

        if (!json.TryGetProperty("frequency", out var f) || f.ValueKind != JsonValueKind.String || !Frequencies.Contains(f.GetString(), StringComparer.Ordinal))
        {
            return (null, ComplianceErrors.RecurrenceInvalid);
        }

        var weekly = f.GetString() == Recurrence.Weekly;
        var allowed = weekly ? new[] { "frequency", "weekEndsOn", "dueDaysAfter" } : new[] { "frequency", "anchorMonth", "dueMonthsAfter", "dueDay" };
        if (json.EnumerateObject().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal)))
        {
            return (null, ComplianceErrors.RecurrenceInvalid);
        }

        if (weekly)
        {
            var ends = Whole(json, "weekEndsOn", null);
            var days = Whole(json, "dueDaysAfter", null);
            return ends is not (>= 1 and <= 7) || days is not (>= 0 and <= MostDueDaysAfter)
                ? (null, ComplianceErrors.RecurrenceInvalid)
                : (new Recurrence(Recurrence.Weekly, 1, 0, 1, ends, days), null);
        }

        var anchor = Whole(json, "anchorMonth", 1);
        var after = Whole(json, "dueMonthsAfter", null);
        var day = Whole(json, "dueDay", null);
        if (anchor is not (>= 1 and <= 12) || after is not (>= 0 and <= 12) || day is not (>= 1 and <= 31) || (after == 0 && day != 31))
        {
            return (null, ComplianceErrors.RecurrenceInvalid);
        }

        return (new Recurrence(f.GetString()!, anchor.Value, after.Value, day.Value), null);
    }

    private static int? Whole(JsonElement json, string name, int? missing) =>
        !json.TryGetProperty(name, out var v) ? missing : v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    public static JsonElement ToJson(Recurrence r) => r.IsWeekly
        ? JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["frequency"] = r.Frequency, ["weekEndsOn"] = r.WeekEndsOn!.Value, ["dueDaysAfter"] = r.DueDaysAfter!.Value })
        : JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["frequency"] = r.Frequency, ["anchorMonth"] = r.AnchorMonth, ["dueMonthsAfter"] = r.DueMonthsAfter, ["dueDay"] = r.DueDay });

    /// <summary>The lead days of a JSON list (whole numbers 1 to 90, at most six, no repeats), largest first; null with the error key for a bad value. Absent means no reminder before the due date.</summary>
    public static (IReadOnlyList<int>? Value, string? Error) ParseLeads(JsonElement? json)
    {
        if (json is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } list)
        {
            return ([], null);
        }

        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > MostLeads)
        {
            return (null, ComplianceErrors.LeadDaysInvalid);
        }

        var days = new List<int>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var d) || d is < 1 or > MostLeadDays || days.Contains(d))
            {
                return (null, ComplianceErrors.LeadDaysInvalid);
            }

            days.Add(d);
        }

        return ([.. days.OrderByDescending(d => d)], null);
    }

    /// <summary>
    /// The periods of an obligation whose due date falls between <paramref name="dueFrom"/> and <paramref name="dueTo"/> (both included), limited by the obligation's own start and end dates:
    /// a period that ends before <c>startsOn</c> or starts after <c>endsOn</c> makes no task.
    /// </summary>
    public static IReadOnlyList<CompliancePeriod> Periods(Recurrence r, DateOnly dueFrom, DateOnly dueTo, DateOnly? startsOn, DateOnly? endsOn)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (r.IsWeekly)
        {
            return WeeklyPeriods(r, dueFrom, dueTo, startsOn, endsOn);
        }

        var result = new List<CompliancePeriod>();
        var step = r.Months;
        // The first month index (year*12 + month-1) to look at: well before the earliest due date, so a period due late is found.
        var first = dueFrom.Year * 12 + dueFrom.Month - 1 - (12 + 12);
        var last = dueTo.Year * 12 + dueTo.Month - 1;
        for (var m = first; m <= last; m++)
        {
            if (((m % 12) + 1 - r.AnchorMonth + 12) % step != 0)
            {
                continue;
            }

            var start = new DateOnly(m / 12, (m % 12) + 1, 1);
            var endMonth = m + step - 1;
            var end = LastDay(endMonth);
            var dueMonth = endMonth + r.DueMonthsAfter;
            var due = new DateOnly(dueMonth / 12, (dueMonth % 12) + 1, Math.Min(r.DueDay, DateTime.DaysInMonth(dueMonth / 12, (dueMonth % 12) + 1)));
            if (due < dueFrom || due > dueTo || (startsOn is { } s && end < s) || (endsOn is { } e && start > e))
            {
                continue;
            }

            result.Add(new CompliancePeriod(Label(r, start), start, end, due));
        }

        return result;
    }

    /// <summary>
    /// S1.54b G5: the weeks (seven days ending on <see cref="Recurrence.WeekEndsOn"/>, ISO day numbers 1 Monday to 7 Sunday) whose due date, <see cref="Recurrence.DueDaysAfter"/>
    /// days after the week's last day, falls between the two dates, limited like the other frequencies by the obligation's own start and end. Label <c>W2027-03-14</c> (the week's last day).
    /// </summary>
    private static List<CompliancePeriod> WeeklyPeriods(Recurrence r, DateOnly dueFrom, DateOnly dueTo, DateOnly? startsOn, DateOnly? endsOn)
    {
        var result = new List<CompliancePeriod>();
        var after = r.DueDaysAfter!.Value;
        var firstEnd = dueFrom.AddDays(-after);
        var iso = firstEnd.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)firstEnd.DayOfWeek;
        firstEnd = firstEnd.AddDays((r.WeekEndsOn!.Value - iso + 7) % 7);
        for (var end = firstEnd; end.AddDays(after) <= dueTo; end = end.AddDays(7))
        {
            var start = end.AddDays(-6);
            if ((startsOn is { } s && end < s) || (endsOn is { } e && start > e))
            {
                continue;
            }

            result.Add(new CompliancePeriod("W" + end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), start, end, end.AddDays(after)));
        }

        return result;
    }

    private static DateOnly LastDay(int monthIndex) => new(monthIndex / 12, (monthIndex % 12) + 1, DateTime.DaysInMonth(monthIndex / 12, (monthIndex % 12) + 1));

    /// <summary>The label of a period: monthly <c>2027-03</c>; quarterly <c>2027-Q1</c> and half-yearly <c>2027-H2</c> counted in the cycle year that starts in the anchor month; annual <c>2027</c> or <c>2027-2028</c>.</summary>
    public static string Label(Recurrence r, DateOnly start)
    {
        var cycleYear = start.Month >= r.AnchorMonth ? start.Year : start.Year - 1;
        var index = (start.Month - r.AnchorMonth + 12) % 12 / r.Months + 1;
        var year = cycleYear.ToString(CultureInfo.InvariantCulture);
        return r.Frequency switch
        {
            Recurrence.Weekly => "W" + start.AddDays(6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "monthly" => start.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            "quarterly" => $"{year}-Q{index}",
            "half_yearly" => $"{year}-H{index}",
            _ => r.AnchorMonth == 1 ? year : $"{year}-{(cycleYear + 1).ToString(CultureInfo.InvariantCulture)}",
        };
    }

    /// <summary>The status an open task has on <paramref name="today"/>: overdue after its due date, due from the first reminder day, else upcoming.</summary>
    public static string StatusOn(DateOnly due, DateOnly today, IReadOnlyList<int> leads) =>
        today > due ? ComplianceStatuses.Overdue : today >= due.AddDays(-(leads.Count == 0 ? 0 : leads.Max())) ? ComplianceStatuses.Due : ComplianceStatuses.Upcoming;

    /// <summary>The reminder stage of an open task today (before:N, due or overdue), or null before the first one; each stage goes once (see <see cref="IsNew"/>).</summary>
    public static string? StageOn(DateOnly due, DateOnly today, IReadOnlyList<int> leads) => ChecklistRules.StageOn(due, today, leads);

    public static bool IsNew(string? stage, string? lastSent, IReadOnlyList<int> leads) => ChecklistRules.IsNew(stage, lastSent, leads);

    // ------------------------------------------------------------------ registers

    public const string MusterRoll = "muster_roll";
    public const string WageRegister = "wage_register";
    public static readonly string[] RegisterKinds = [MusterRoll, WageRegister];
    public static readonly string[] FileTypes = ["csv", "xlsx", "pdf"];
    public const int MostColumns = 40;

    /// <summary>The columns of the neutral muster roll (a monthly summary per employee over the attendance days); <c>employeeName</c> joins first and last name.</summary>
    public static IReadOnlyList<string> MusterColumns { get; } =
    [
        "employeeNo", "employeeName", "month", "presentDays", "absentDays", "lateDays", "halfDays", "leaveDays", "holidayDays", "weeklyOffDays", "dutyDays", "incompleteDays",
        "workedMinutes", "lateMinutes", "earlyMinutes", "overtimeMinutes",
    ];

    /// <summary>The fixed columns of the neutral wage register (one row per employee of a finalized pay run); a component's amount is the column <c>component:&lt;code&gt;</c>.</summary>
    public static IReadOnlyList<string> WageColumns { get; } = ["employeeNo", "employeeName", "workedDays", "paidDays", "gross", "deductions", "net", "employerCost"];

    public static readonly Regex ComponentColumn = new("^component:[A-Za-z0-9_.-]{1,40}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static bool KnownColumn(string registerKind, string field) =>
        registerKind switch
        {
            MusterRoll => MusterColumns.Contains(field, StringComparer.Ordinal),
            WageRegister => WageColumns.Contains(field, StringComparer.Ordinal) || ComponentColumn.IsMatch(field),
            _ => false,
        };
}
