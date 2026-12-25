using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Trails;

/// <summary>Error keys of the trails (texts in <c>Erp.Hrm.Contracts/Trails/Localization</c>).</summary>
public static class TrailErrors
{
    public const string CompanyRequired = "errors.hrm.trail.company_required";
    public const string TargetInvalid = "errors.hrm.trail.target";
    public const string RuleEmpty = "errors.hrm.trail.rule_empty";
    public const string EmployeeUnknown = "errors.hrm.trail.employee_unknown";
    public const string TooManyEmployees = "errors.hrm.trail.too_many_employees";
    public const string UnitUnknown = "errors.hrm.trail.unit_unknown";
    public const string TooEarly = "errors.hrm.trail.too_early";
    public const string LastDayRequired = "errors.hrm.trail.last_day_required";
    public const string ToBeforeFrom = "errors.hrm.trail.to_before_from";
    public const string ReasonRequired = "errors.hrm.trail.reason_required";
    public const string ReasonTooLong = "errors.hrm.trail.reason_too_long";
    public const string Nobody = "errors.hrm.trail.nobody";
    public const string Own = "errors.hrm.trail.own";
    public const string OwnApproval = "errors.hrm.trail.own_approval";
    public const string Ended = "errors.hrm.trail.ended";
    public const string TooLate = "errors.hrm.trail.approval_too_late";

    public const string NumberRequired = "errors.hrm.trail.number_required";
    public const string NumberRange = "errors.hrm.trail.number_range";
    public const string PauseOff = "errors.hrm.trail.pause_off";

    // Who sees what (R-1949).
    public const string TooManyViewers = "errors.hrm.trail.viewers.too_many";
    public const string ViewerRoleUnknown = "errors.hrm.trail.viewers.role_unknown";
    public const string ViewerRoleTwice = "errors.hrm.trail.viewers.role_twice";
    public const string ViewerRoleBarred = "errors.hrm.trail.viewers.role_barred";
    public const string ViewerReach = "errors.hrm.trail.viewers.reach";
    public const string ViewerTimesNeedRoute = "errors.hrm.trail.viewers.times_need_route";
    public const string ViewerNothing = "errors.hrm.trail.viewers.nothing";

    public const string EnglishRequired = "errors.hrm.trail.notice.english_required";
    public const string LanguageInvalid = "errors.hrm.trail.notice.language_invalid";
    public const string TextRequired = "errors.hrm.trail.notice.text_required";
    public const string NoDraft = "errors.hrm.trail.notice.no_draft";
    public const string NoNotice = "errors.hrm.trail.notice.none";
    public const string NotCurrent = "errors.hrm.trail.notice.not_current";
    public const string DecisionInvalid = "errors.hrm.trail.notice.decision_invalid";
    public const string NothingToWithdraw = "errors.hrm.trail.notice.nothing_to_withdraw";
    public const string WithdrawInstead = "errors.hrm.trail.notice.withdraw_instead";

    // The switch (R-1935).
    public const string NotLicensed = "errors.hrm.trail.switch.not_licensed";
    public const string LegalReviewMissing = "errors.hrm.trail.switch.legal_review_missing";
    public const string RulesMissing = "errors.hrm.trail.switch.rules_missing";
    public const string NoticeMissing = "errors.hrm.trail.switch.notice_missing";
    public const string LegalReviewInUse = "errors.hrm.trail.switch.legal_review_in_use";
    public const string LegalDateInvalid = "errors.hrm.trail.switch.legal_date_invalid";

    // What a phone sends (R-1938).
    public const string PhoneOnly = "errors.hrm.trail.phone_only";
    public const string KeyRequired = "errors.hrm.trail.key_required";
    public const string SessionUnknown = "errors.hrm.trail.session_unknown";
    public const string BatchInvalid = "errors.hrm.trail.batch_invalid";
    public const string BatchTooLarge = "errors.hrm.trail.batch_too_large";

    /// <summary>The company does not record now: a switch, the licence, the rules, the notice or the legal review is missing.</summary>
    public const string Off = "errors.hrm.trail.off";

    /// <summary>The person has not accepted the notice, or has declined or withdrawn.</summary>
    public const string NoConsent = "errors.hrm.trail.no_consent";

    // Looking (R-1941 to R-1943).
    public const string EmploymentRequired = "errors.hrm.trail.employment_required";
    public const string DateRequired = "errors.hrm.trail.date_required";
    public const string RangeOrder = "errors.hrm.trail.range_order";
    public const string RangeTooLong = "errors.hrm.trail.range_too_long";
    public const string PurposeRequired = "errors.hrm.trail.purpose_required";
    public const string PurposeTooLong = "errors.hrm.trail.purpose_too_long";
    public const string UseNotAcknowledged = "errors.hrm.trail.use_not_acknowledged";
    public const string UseVersion = "errors.hrm.trail.use_version";
    public const string CaseRequired = "errors.hrm.trail.case_required";
}

/// <summary>One role and what it sees of whose trails (R-1949): <see cref="Reach"/> is <c>direct</c> or <c>below</c>; the times need the route.</summary>
public sealed record TrailViewerWrite(string? Role, string? Reach, bool? Periods, bool? Route, bool? Times);

/// <summary>
/// A version of the company's trail rules as a holder of <c>hrm.trails.configure</c> writes it (R-1934): every number is the company's own. <see cref="BasedOn"/> is the version number they saw
/// (0 or empty for the first), so two people never overwrite each other. <see cref="Viewers"/> left out keeps who sees what as it is (the first version: <see cref="TrailViewerRules.Start"/>);
/// an empty list shows trails to no supervisor.
/// </summary>
public sealed record TrailPolicyWrite(
    Guid? CompanyId,
    int? SampleIntervalMinutes,
    int? MinMovementM,
    int? AccuracyCeilingM,
    int? MaxPointsPerDay,
    int? MaxMinutesPerDay,
    int? GraceMinutes,
    int? RetentionDays,
    int? DisplayDelayMinutes,
    int? BatteryFloorPercent,
    bool? PauseAllowed,
    int? PausesPerDay,
    int? PauseMaxMinutes,
    int? ApprovalAbove,
    IReadOnlyList<Guid>? ProtectedEmploymentIds,
    string? Reason,
    int? BasedOn,
    IReadOnlyList<TrailViewerWrite?>? Viewers = null);

/// <summary>
/// A trail assignment as its maker writes it (R-1930): exactly one target from <see cref="ValidFrom"/> to the day before <see cref="ValidTo"/>, with a reason. <see cref="RowVersion"/> is the
/// version changed, when this is a change.
/// </summary>
public sealed record TrailAssignmentWrite(
    Guid? CompanyId,
    string? TargetKind,
    IReadOnlyList<Guid>? EmploymentIds,
    JsonElement? Rule,
    Guid? OrgUnitId,
    bool? IncludeSubUnits,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    string? Reason,
    long? RowVersion = null);

/// <summary>Ends an assignment now (R-1931).</summary>
public sealed record TrailAssignmentEnd(long? RowVersion);

/// <summary>The company's trail rules, versioned; a change that keeps longer or loosens a safeguard waits for a second person (R-1934).</summary>
public interface ITrailPolicyService
{
    Task<PeopleResult> GetAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> SaveAsync(TrailPolicyWrite write, CancellationToken cancellationToken);
}

/// <summary>Who may be recorded (R-1930 to R-1933, FR-XM-32). Answers never hold a position.</summary>
public interface ITrailAssignmentService
{
    Task<PeopleResult> ListAsync(Guid? companyId, bool includeEnded, CancellationToken cancellationToken);

    /// <summary>How many people an assignment would cover on its first day, who they are, and whether a second person is needed. Writes nothing.</summary>
    Task<PeopleResult> PreviewAsync(TrailAssignmentWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(TrailAssignmentWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> ChangeAsync(Guid id, TrailAssignmentWrite write, CancellationToken cancellationToken);

    /// <summary>Ends the assignment at once and closes the sessions of everybody no other assignment covers.</summary>
    Task<PeopleResult> EndAsync(Guid id, TrailAssignmentEnd ending, CancellationToken cancellationToken);
}

/// <summary>One language of a trail notice.</summary>
public sealed record TrailNoticeText(string? Language, string? Title, string? Body);

/// <summary>A draft of the next notice version, English and the company's other languages.</summary>
public sealed record TrailNoticeWrite(Guid? CompanyId, IReadOnlyList<TrailNoticeText>? Texts);

public sealed record TrailNoticePublish(Guid? CompanyId, int? VersionNo);

/// <summary>A person's answer to the notice they were shown: <c>accepted</c>, <c>declined</c> or <c>withdrawn</c>.</summary>
public sealed record TrailDecisionWrite(Guid? CompanyId, int? VersionNo, string? Language, string? Decision);

/// <summary>The trail notice and the person's own side of it (R-1936): what is recorded, whether they are assigned, their answer, and what the phone needs to record.</summary>
public interface ITrailNoticeService
{
    Task<PeopleResult> ListAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> DraftAsync(TrailNoticeWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> PublishAsync(TrailNoticePublish publish, CancellationToken cancellationToken);

    /// <summary>The caller's own state: the notice in their language, their answer, whether they are recorded and why not, the phone's rules and the running session.</summary>
    Task<PeopleResult> MineAsync(Guid? companyId, string? language, CancellationToken cancellationToken);

    /// <summary>Records the caller's answer; a withdrawal ends a running session at once.</summary>
    Task<PeopleResult> DecideAsync(TrailDecisionWrite decision, CancellationToken cancellationToken);
}

/// <summary>A point as the phone sends it; <see cref="At"/> is the phone's own clock.</summary>
public sealed record TrailPointWrite(DateTimeOffset? At, decimal? Latitude, decimal? Longitude, decimal? AccuracyM, bool? Mock);

public sealed record TrailGapWrite(string? Kind, DateTimeOffset? From, DateTimeOffset? To);

/// <summary>One batch of the mobile command <c>hrm.trail.points</c>: the session it belongs to, its points and its gaps.</summary>
public sealed record TrailBatch(Guid? CompanyId, Guid? SessionId, IReadOnlyList<TrailPointWrite>? Points, IReadOnlyList<TrailGapWrite>? Gaps);

/// <summary>The one way a position of a trail enters (R-1938).</summary>
public interface ITrailIngestion
{
    Task<PeopleResult> ReceiveAsync(TrailBatch batch, CancellationToken cancellationToken);
}

/// <summary>A supervisor's look at one person below them: at most seven days, and only what the company's rules show their role (R-1949).</summary>
public sealed record TrailTeamQuery(Guid? EmploymentId, DateOnly? From, DateOnly? To, string? Purpose);

/// <summary>HR's look at one person's one day, and the same as an export, which names its case.</summary>
public sealed record TrailDayQuery(Guid? EmploymentId, DateOnly? Date, string? Purpose);

public sealed record TrailUseAcknowledge(int? Version, string? Language);

/// <summary>Looking at trails (R-1941, R-1942, R-1949): the person their own, a supervisor what the company's rules show their role, HR one day of one person. Never a running session, except one's own.</summary>
public interface ITrailViews
{
    Task<PeopleResult> MineAsync(Guid? companyId, DateOnly? day, CancellationToken cancellationToken);

    Task<PeopleResult> TeamAsync(TrailTeamQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> PersonAsync(TrailDayQuery query, CancellationToken cancellationToken);

    /// <summary>The people the caller may look at (or assign) whom an assignment covers on a day, with their answer to the notice as a word.</summary>
    Task<PeopleResult> PeopleAsync(Guid? companyId, DateOnly? day, CancellationToken cancellationToken);

    Task<PeopleResult> UseAsync(CancellationToken cancellationToken);

    Task<PeopleResult> AcknowledgeUseAsync(TrailUseAcknowledge acknowledge, CancellationToken cancellationToken);
}
