using System.Text.Json;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Publications;

namespace Erp.Hrm.Application.Publications;

/// <summary>A file sent with a publication (a PDF).</summary>
public sealed record PublicationFile(string FileName, byte[] Content);

/// <summary>The query of the publication list.</summary>
public sealed record PublicationQuery(Guid? CompanyId, string? Status, string? PolicyCode, int Page, int PageSize);

/// <summary>
/// The policy publication service behind the endpoints (slice S1.24c; FR-HRM-DOC-06). Every answer is a <see cref="PeopleResult"/> the endpoints turn into HTTP.
/// </summary>
public interface IPublicationService
{
    Task<PeopleResult> ListAsync(PublicationQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Makes a draft with its file.</summary>
    Task<PeopleResult> CreateAsync(PublicationWrite write, PublicationFile? file, CancellationToken cancellationToken);

    /// <summary>Changes a draft; a new file replaces the old one.</summary>
    Task<PeopleResult> UpdateAsync(Guid id, PublicationWrite write, PublicationFile? file, CancellationToken cancellationToken);

    /// <summary>A draft of the next version of a published publication (same policy, same audience and titles; its file is the old one until a new file is sent).</summary>
    Task<PeopleResult> NewVersionAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Works out the audience, publishes, replaces the version it supersedes and tells the audience.</summary>
    Task<PeopleResult> PublishAsync(Guid id, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> WithdrawAsync(Guid id, PublicationWithdraw request, CancellationToken cancellationToken);

    /// <summary>What reaches the signed-in employee.</summary>
    Task<PeopleResult> MineAsync(CancellationToken cancellationToken);

    Task<PeopleResult> AcknowledgeAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> ReportAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>Pure rules of publications (slice S1.24c): the audience rule's allowed attributes, the acceptance percent, the reminder days and the field checks.</summary>
public static class PublicationRules
{
    public static readonly string[] AudienceAttributes = [PolicyRules.Location, PolicyRules.Branch, PolicyRules.Grade, PolicyRules.EmployeeType, PolicyRules.Unit];

    /// <summary>The employment statuses an audience is made of.</summary>
    public static readonly string[] AudienceStatuses = ["active", "on_notice"];

    public static (PolicyRule? Rule, string? Error) ParseRule(JsonElement? json) =>
        json is { } rule && rule.ValueKind == JsonValueKind.Object ? PolicyRules.Parse(rule, AudienceAttributes) : (new PolicyRule([]), null);

    /// <summary>Acceptance in percent with one decimal; an empty audience is 0.</summary>
    public static decimal Percent(int acknowledged, int audience) =>
        audience <= 0 ? 0m : Math.Round(acknowledged * 100m / audience, 1, MidpointRounding.AwayFromZero);

    /// <summary>True when the next reminder of a person is due: the days (ascending) after joining the audience at which reminders go, one per interval.</summary>
    public static bool ReminderDue(DateOnly addedOn, DateOnly today, int remindersSent, IReadOnlyList<int> days)
    {
        ArgumentNullException.ThrowIfNull(days);
        return remindersSent >= 0 && remindersSent < days.Count && today.DayNumber - addedOn.DayNumber >= days[remindersSent];
    }

    public static IReadOnlyList<int> NormalizeDays(IEnumerable<int> days) => [.. (days ?? throw new ArgumentNullException(nameof(days))).Where(d => d is > 0 and <= 365).Distinct().Order()];

    /// <summary>A code is lower-case letters, digits, underscore and hyphen, 1 to 40 long.</summary>
    public static bool CodeOk(string? code) => !string.IsNullOrEmpty(code) && code.Length <= 40 && code.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-');

    public static bool TitleOk(IReadOnlyDictionary<string, string>? title) => title is not null && title.Any(t => t.Key is "en" or "ur" && !string.IsNullOrWhiteSpace(t.Value) && t.Value.Length <= 200);

    /// <summary>A policy file is a PDF.</summary>
    public static bool IsPdf(PublicationFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return file.Content.Length > 4 && file.Content[0] == (byte)'%' && file.Content[1] == (byte)'P' && file.Content[2] == (byte)'D' && file.Content[3] == (byte)'F';
    }
}
