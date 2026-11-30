using System.Text.Json;
using Erp.Hrm.Contracts.Documents;

namespace Erp.Hrm.Application.Documents;

/// <summary>A document type's details as the vault reads them from the attributes of its option list item (slice S1.24 ruling Q2).</summary>
public sealed record DocumentTypeInfo(string Code, IReadOnlyDictionary<string, string> Label, string Category, bool Expires, IReadOnlyList<int>? ReminderDays, string FieldClass, bool HrOnly, bool IsActive, bool IsSystem, Guid ItemId, long RowVersion)
{
    public bool Restricted => FieldClass == VaultRules.Restricted;
}

/// <summary>
/// The pure rules of the employee document vault (slice S1.24a; FR-HRM-DOC-01 to DOC-03): the type's attributes with their defaults, date checks, which
/// reminder an expiry date is due for, when an unanswered request reminds, and which file kinds the vault takes. No clock, no database.
/// </summary>
public static class VaultRules
{
    public const string Personal = "personal";
    public const string Restricted = "restricted";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> Categories = ["identity", "education", "employment", "medical", "other"];
    public static readonly IReadOnlyList<int> DefaultReminderDays = [60, 30, 7];

    /// <summary>The largest number of employments one request names.</summary>
    public const int MostPerRequest = 500;
    public const int MostRequestNote = 1000;
    public const int MostReminderDays = 6;
    public const int MostReminderLead = 365;

    /// <summary>A type from its option list item (an unknown field class is the guarded one, <c>restricted</c>: S1.24a review M3): category, whether it expires, its own reminder days (none: the company's), the field class and whether the employee may not see it.</summary>
    public static DocumentTypeInfo TypeOf(string code, IReadOnlyDictionary<string, string> label, JsonElement attributes, bool isActive, Guid itemId, long rowVersion)
    {
        string Text(string name, string fallback) => attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : fallback;
        bool Flag(string name) => attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        var category = Text("category", Other);
        var fieldClass = Text("fieldClass", Personal);
        IReadOnlyList<int>? days = null;
        if (attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty("reminderDays", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            days = [.. list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out _)).Select(e => e.GetInt32()).Where(d => d is >= 0 and <= MostReminderLead).Distinct().OrderByDescending(d => d)];
        }

        return new DocumentTypeInfo(code, label, Categories.Contains(category) ? category : Other, Flag("expires"), days, fieldClass == Personal ? Personal : Restricted, Flag("hrOnly"), isActive, Flag("system"), itemId, rowVersion);
    }

    /// <summary>The attributes JSON a type is stored with (the inverse of <see cref="TypeOf"/>).</summary>
    public static Dictionary<string, object?> AttributesOf(string category, bool expires, IReadOnlyList<int>? reminderDays, string fieldClass, bool hrOnly)
    {
        var attributes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["category"] = category, ["expires"] = expires, ["fieldClass"] = fieldClass, ["hrOnly"] = hrOnly };
        if (reminderDays is not null)
        {
            attributes["reminderDays"] = reminderDays.Distinct().OrderByDescending(d => d).ToArray();
        }

        return attributes;
    }

    /// <summary>Checks the details of a type write; the error is a field and a localization key.</summary>
    public static Dictionary<string, string[]> CheckType(DocumentTypeWrite write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (write.Category is { } category && !Categories.Contains(category))
        {
            errors["category"] = [VaultErrors.AttributesInvalid];
        }

        if (write.FieldClass is { } fieldClass && fieldClass is not (Personal or Restricted))
        {
            errors["fieldClass"] = [VaultErrors.AttributesInvalid];
        }

        if (write.ReminderDays is { } days && (days.Count > MostReminderDays || days.Any(d => d is < 0 or > MostReminderLead)))
        {
            errors["reminderDays"] = [VaultErrors.AttributesInvalid];
        }

        return errors;
    }

    /// <summary>Checks the dates of a paper: an issue date is not after the expiry date; a type that expires needs an expiry date when the paper is handed in.</summary>
    public static Dictionary<string, string[]> CheckDates(DateOnly? issue, DateOnly? expiry, bool typeExpires, bool handingIn)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (issue is { } i && expiry is { } e && i > e)
        {
            errors["expiryDate"] = [VaultErrors.DateOrder];
        }

        if (handingIn && typeExpires && expiry is null)
        {
            errors["expiryDate"] = [VaultErrors.ExpiryRequired];
        }

        return errors;
    }

    /// <summary>The days a paper still has (negative when it has expired), or null without an expiry date.</summary>
    public static int? DaysLeft(DateOnly? expiry, DateOnly today) => expiry is { } e ? e.DayNumber - today.DayNumber : null;

    /// <summary>A request is overdue when it is still open (requested or rejected) and its due date is before today.</summary>
    public static bool IsOverdue(string status, DateOnly? due, DateOnly today) => due is { } d && d < today && status is VaultStatuses.Requested or VaultStatuses.Rejected;

    /// <summary>
    /// The reminders an expiry date is due for today. <paramref name="intervals"/> are days before expiry; an interval is due once the expiry date is within it and
    /// the date has not passed. Of the intervals due and not yet sent only the nearest one is announced (a paper filed 20 days before expiry gets the 30-day reminder,
    /// not also the 60-day one); all of them are recorded as sent so none comes later. Intervals sent already are in <paramref name="sent"/>.
    /// </summary>
    public static (int? Announce, IReadOnlyList<int> Record) ReminderDue(IReadOnlyList<int> intervals, DateOnly expiry, DateOnly today, IReadOnlySet<int> sent)
    {
        ArgumentNullException.ThrowIfNull(intervals);
        ArgumentNullException.ThrowIfNull(sent);
        var left = expiry.DayNumber - today.DayNumber;
        if (left < 0)
        {
            return (null, []);
        }

        var due = intervals.Distinct().Where(d => left <= d && !sent.Contains(d)).OrderBy(d => d).ToList();
        return due.Count == 0 ? (null, []) : (due[0], due);
    }

    /// <summary>True on the days an unanswered request reminds: the day after its due date, then every <paramref name="repeatDays"/> days.</summary>
    public static bool OverdueReminderToday(DateOnly due, DateOnly today, int repeatDays)
    {
        var late = today.DayNumber - due.DayNumber;
        return late >= 1 && repeatDays >= 1 && (late - 1) % repeatDays == 0;
    }

    /// <summary>The kind of a file from its content type (pdf, jpeg, png), or null for any other.</summary>
    public static string? FileKind(string contentType) => contentType.Trim().ToUpperInvariant() switch
    {
        "APPLICATION/PDF" => "pdf",
        "IMAGE/JPEG" or "IMAGE/JPG" => "jpeg",
        "IMAGE/PNG" => "png",
        _ => null,
    };

    /// <summary>The numbers of a list setting whose items are written as text ("60", "30").</summary>
    public static IReadOnlyList<int> DaysOfSetting(IEnumerable<string> items, IReadOnlyList<int> fallback)
    {
        ArgumentNullException.ThrowIfNull(items);
        var days = items.Select(s => int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : -1).Where(d => d is >= 0 and <= MostReminderLead).Distinct().OrderByDescending(d => d).ToList();
        return days.Count == 0 ? fallback : days;
    }
}
