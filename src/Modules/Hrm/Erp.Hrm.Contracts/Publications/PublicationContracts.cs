using System.Text.Json;

namespace Erp.Hrm.Contracts.Publications;

/// <summary>
/// Permissions of policy publications (slice S1.24c, CR-080 detail; FR-HRM-DOC-06). The generated reads and writes of the tables are closed: the publication service makes, publishes,
/// replaces and withdraws publications and records acknowledgements; the codes the generated ones had are kept. An employee needs only <see cref="Acknowledge"/> to see and accept what reaches them.
/// </summary>
public static class PublicationPermissions
{
    public const string Read = "hrm.policy_publications.read";

    /// <summary>Make a draft (file, titles, audience rule), change it and start a new version.</summary>
    public const string Create = "hrm.policy_publications.create";

    /// <summary>Change a draft (the code the generated update had).</summary>
    public const string Update = "hrm.policy_publications.update";

    /// <summary>Publish a draft to its audience.</summary>
    public const string Publish = "hrm.policy_publications.publish";

    /// <summary>Withdraw a published publication.</summary>
    public const string Withdraw = "hrm.policy_publications.withdraw";

    /// <summary>The employee's own page of what reaches them and the "I have read and accept" (the code the generated create of acknowledgements had).</summary>
    public const string Acknowledge = "hrm.policy_acknowledgements.create";

    public static IReadOnlyList<string> HandWritten { get; } = [Read, Create, Update, Publish, Withdraw, Acknowledge];
}

/// <summary>Owner type, events, job and settings of policy publications (slice S1.24c).</summary>
public static class PublicationEvents
{
    public const string OwnerType = "hrm.policy_publications";
    public const string Published = "hrm.policy.published";
    public const string Reminder = "hrm.policy.reminder";
    public const string DailyJob = "hrm.policy_audience_daily";

    /// <summary>Company setting: days after a person joined the audience at which a reminder goes if they have not accepted (a list, for example 7 and 14).</summary>
    public const string ReminderSetting = "hrm.policies.reminder_days";

    /// <summary>The export type of a publication's report (an <c>IExportRowReader</c>).</summary>
    public const string ExportType = "hrm.policy_publication_report";
}

/// <summary>Statuses of a publication (the data design lists them).</summary>
public static class PublicationStatuses
{
    public const string Draft = "draft";
    public const string Published = "published";
    public const string Withdrawn = "withdrawn";
    public const string Superseded = "superseded";
}

/// <summary>Error titles (localization keys, <c>Publications/Localization/publications.*.json</c>).</summary>
public static class PublicationErrors
{
    public const string TitleRequired = "errors.hrm.publications.title_required";
    public const string CodeRequired = "errors.hrm.publications.code_required";
    public const string FileRequired = "errors.hrm.publications.file_required";
    public const string FileNotAllowed = "errors.hrm.publications.file_not_allowed";
    public const string WrongStatus = "errors.hrm.publications.wrong_status";
    public const string NotInAudience = "errors.hrm.publications.not_in_audience";
    public const string NoAcknowledgement = "errors.hrm.publications.no_acknowledgement";
    public const string RuleInvalid = "errors.hrm.publications.rule_invalid";
    public const string EmptyAudience = "errors.hrm.publications.empty_audience";
    public const string ReasonRequired = "errors.hrm.publications.reason_required";
    public const string NotLatest = "errors.hrm.publications.not_latest_version";
    public const string CompanyRequired = "errors.hrm.publications.company_required";
    public const string NoEmployment = "errors.hrm.publications.no_employment";
    public const string CodeExists = "errors.hrm.publications.code_exists";
    public const string NoNewFile = "errors.hrm.publications.no_new_file";
    public const string NewVersionOpen = "errors.hrm.publications.new_version_open";
}

/// <summary>A new draft or a change to one. <c>AudienceRule</c> is the S1.23a rule document (<c>{"conditions": [...]}</c>) with the attributes location, branch, grade, employee_type and unit; the company is the publication's own.</summary>
public sealed record PublicationWrite(Guid? CompanyId, string? PolicyCode, IReadOnlyDictionary<string, string>? Title, JsonElement? AudienceRule, bool? RequiresAck, long? RowVersion);

/// <summary>One publication as the screens show it.</summary>
public sealed record PublicationEntry(
    Guid Id,
    Guid CompanyId,
    string? PolicyCode,
    int Version,
    IReadOnlyDictionary<string, string> Title,
    string Status,
    bool RequiresAck,
    JsonElement AudienceRule,
    DateTimeOffset? PublishedAt,
    DateTimeOffset? WithdrawnAt,
    string? WithdrawReason,
    Guid? SupersedesId,
    Guid FileId,
    int Audience,
    int Acknowledged,
    long RowVersion);

public sealed record PublicationPage(IReadOnlyList<PublicationEntry> Items, int Total);

/// <summary>What reaches the signed-in employee: a published publication that asks for acceptance, with whether and when they accepted it.</summary>
public sealed record MyPublication(Guid Id, string? PolicyCode, int Version, IReadOnlyDictionary<string, string> Title, DateTimeOffset? PublishedAt, bool RequiresAck, bool Acknowledged, DateTimeOffset? AcknowledgedAt, Guid FileId);

/// <summary>One person in a report: the employment, who, in which unit and, if accepted, when.</summary>
public sealed record PublicationPerson(Guid EmploymentId, string EmployeeNo, string? Name, Guid? UnitId, IReadOnlyDictionary<string, string> Unit, DateTimeOffset? AcknowledgedAt);

/// <summary>The report of a publication: audience count, accepted, not yet, percent (one decimal), the people who have not yet accepted and those who have.</summary>
public sealed record PublicationReport(PublicationEntry Publication, int Audience, int Acknowledged, int Pending, decimal Percent, IReadOnlyList<PublicationPerson> NotYet, IReadOnlyList<PublicationPerson> Done);

public sealed record PublicationWithdraw(string? Reason, long? RowVersion);

public sealed record PublicationAction(long? RowVersion);
