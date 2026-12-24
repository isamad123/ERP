using System.Text.Json;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Checklists;

namespace Erp.Hrm.Application.Checklists;

/// <summary>
/// The pure rules of checklists (slice S1.25a; FR-HRM-ONB-01, ONB-04): checking a template write, the due date of an item, which reminder an item is due for,
/// and which template an employee gets. No clock, no database.
/// </summary>
public static class ChecklistRules
{
    public const int MostItems = 100;
    public const int MostOffsetDays = 365;
    public const int MostNote = 1000;

    /// <summary>The attributes a template's applies rule may name: those of the policy assignment rules (S1.23a).</summary>
    public static IReadOnlyCollection<string> RuleAttributes { get; } = PolicyRules.Attributes;

    /// <summary>The due date of an item: the joining date or last working day plus the offset (negative offsets fall before it).</summary>
    public static DateOnly DueDate(DateOnly anchor, int offsetDays) => anchor.AddDays(offsetDays);

    /// <summary>Checks a template write. The result maps a field to localization keys; empty means valid. Titles need English; Urdu is optional.</summary>
    public static Dictionary<string, string[]> CheckTemplate(TemplateWrite write, bool isNew)
    {
        ArgumentNullException.ThrowIfNull(write);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (isNew && string.IsNullOrWhiteSpace(write.Code))
        {
            errors["code"] = [ChecklistErrors.CodeRequired];
        }

        if (write.Name is null || !write.Name.TryGetValue("en", out var en) || string.IsNullOrWhiteSpace(en))
        {
            errors["name"] = [ChecklistErrors.NameRequired];
        }

        if (isNew && write.Kind is not (ChecklistStatuses.Onboarding or ChecklistStatuses.Offboarding))
        {
            errors["kind"] = [ChecklistErrors.KindInvalid];
        }

        if (write.AppliesRule.ValueKind != JsonValueKind.Object || PolicyRules.Parse(write.AppliesRule, RuleAttributes).Error is not null)
        {
            errors["appliesRule"] = [ChecklistErrors.RuleInvalid];
        }

        var items = write.Items ?? [];
        if (items.Count == 0)
        {
            errors["items"] = [ChecklistErrors.ItemsRequired];
        }
        else if (items.Count > MostItems)
        {
            errors["items"] = [ChecklistErrors.TooManyItems];
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var key = "items[" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]";
            if (item.Title is null || !item.Title.TryGetValue("en", out var title) || string.IsNullOrWhiteSpace(title))
            {
                errors[key + ".title"] = [ChecklistErrors.TitleRequired];
            }

            if (item.OwnerKind is null || !ChecklistOwnerKinds.All.Contains(item.OwnerKind))
            {
                errors[key + ".ownerKind"] = [ChecklistErrors.OwnerKindInvalid];
            }
            else if (ChecklistOwnerKinds.RoleKinds.Contains(item.OwnerKind) && item.OwnerRoleId is null)
            {
                errors[key + ".ownerRoleId"] = [ChecklistErrors.RoleRequired];
            }

            if (!string.IsNullOrEmpty(item.ActionKind))
            {
                if (!ChecklistActionKinds.All.Contains(item.ActionKind))
                {
                    errors[key + ".actionKind"] = [ChecklistErrors.ActionKindInvalid];
                }
                else if (ChecklistActionKinds.NeedsReference.Contains(item.ActionKind) && string.IsNullOrWhiteSpace(item.ActionRef))
                {
                    errors[key + ".actionRef"] = [ChecklistErrors.ActionRefRequired];
                }

                // The form of an offboarding item is the leaver's confidential exit form (R-1742): nobody else can fill one in, so an item of another owner could never be done.
                if (write.Kind == ChecklistStatuses.Offboarding && item.ActionKind is ChecklistActionKinds.Form or ChecklistActionKinds.Survey && item.OwnerKind != ChecklistOwnerKinds.Employee)
                {
                    errors[key + ".ownerKind"] = [ChecklistErrors.FormOwnerOffboarding];
                }
            }

            if (Math.Abs(item.DueOffsetDays) > MostOffsetDays)
            {
                errors[key + ".dueOffsetDays"] = [ChecklistErrors.OffsetRange];
            }

            if (item.IsClearance && write.Kind == ChecklistStatuses.Onboarding)
            {
                errors[key + ".isClearance"] = [ChecklistErrors.ClearanceOnboarding];
            }
        }

        return errors;
    }

    /// <summary>
    /// The reminder stages of an item in order: "before:N" for each lead (largest first), "due" on the due date and "overdue" the day after. The stage an item is in today is the last
    /// one whose date has come (<see cref="StageOn"/>); a late checklist gets only the nearest one.
    /// </summary>
    public static IReadOnlyList<(string Stage, int DaysBeforeDue)> Stages(IEnumerable<int> leads) =>
    [
        .. leads.Where(d => d > 0).Distinct().OrderByDescending(d => d).Select(d => ("before:" + d.ToString(System.Globalization.CultureInfo.InvariantCulture), d)),
        ("due", 0),
        ("overdue", -1),
    ];

    /// <summary>The stage an open item is in on <paramref name="today"/>, or null while no stage has begun.</summary>
    public static string? StageOn(DateOnly due, DateOnly today, IEnumerable<int> leads)
    {
        string? current = null;
        foreach (var (stage, before) in Stages(leads))
        {
            if (today >= due.AddDays(-before))
            {
                current = stage;
            }
        }

        return current;
    }

    /// <summary>True when <paramref name="stage"/> comes after the last one sent (none sent: any stage is new).</summary>
    public static bool IsNew(string? stage, string? lastSent, IEnumerable<int> leads)
    {
        if (stage is null)
        {
            return false;
        }

        if (lastSent is null)
        {
            return true;
        }

        var order = Stages(leads).Select(s => s.Stage).ToList();
        var now = order.IndexOf(stage);
        var before = order.IndexOf(lastSent);
        return now > before; // an unknown last stage (a lead removed from the setting) counts as none: -1
    }

    /// <summary>Parses the reminder-days setting (text list); bad entries are dropped.</summary>
    public static IReadOnlyList<int> Leads(IEnumerable<string> values) =>
        [.. values.Select(v => int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : -1).Where(d => d is > 0 and <= 90).Distinct().OrderByDescending(d => d)];

    /// <summary>The progress of a checklist: items, closed ones (done, not applicable or waived) and open ones past their date.</summary>
    public static ChecklistProgress Progress(IEnumerable<(string Status, DateOnly Due)> items, DateOnly today)
    {
        var list = items.ToList();
        return new ChecklistProgress(list.Count, list.Count(i => i.Status != ChecklistStatuses.Pending), list.Count(i => i.Status == ChecklistStatuses.Pending && i.Due < today));
    }

    /// <summary>The title of an item in the reader's language, else English, else the first text there is.</summary>
    public static string TitleIn(IReadOnlyDictionary<string, string> title, string language) =>
        title.TryGetValue(language, out var own) && !string.IsNullOrEmpty(own) ? own : title.TryGetValue("en", out var en) ? en : title.Values.FirstOrDefault() ?? string.Empty;
}
