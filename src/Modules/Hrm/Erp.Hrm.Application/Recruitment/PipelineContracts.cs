using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>One stage as a recruiter or HR writes it; the order of the list is the order of the stages. A stage sent with its id is changed in place.</summary>
public sealed record StageWrite(
    Guid? Id,
    string? Code,
    JsonElement? Name,
    string? OwnerRole,
    IReadOnlyList<string>? RequiredActions,
    JsonElement? AutoReject,
    bool? NotifyCandidate,
    JsonElement? Message);

/// <summary>A pipeline with its stages (slice S1.66b item 9). Automatic rejection and blind scoring are off unless the pipeline switches them on.</summary>
public sealed record PipelineWrite(
    Guid? CompanyId,
    string? Code,
    JsonElement? Name,
    string? EmploymentType,
    bool? IsDefault,
    bool? AutoRejectEnabled,
    bool? BlindScoring,
    IReadOnlyList<StageWrite>? Stages,
    long? RowVersion);

/// <summary>Moves an application into a stage of its pipeline (null means the next one).</summary>
public sealed record StageMove(Guid? StageId, string? Reason, long? RowVersion);

/// <summary>Rejects an application with a code of the option list <c>hrm.reject_reasons</c> and a reason in words.</summary>
public sealed record StageReject(string? ReasonCode, string? Reason, long? RowVersion);

public sealed record BoardQuery(Guid PostingId, Guid? StageId, int Page, int PageSize);

/// <summary>Pipelines, the board and the movement of applications between stages (FR-HRM-REC-05).</summary>
public interface IPipelineService
{
    Task<PeopleResult> ListAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(PipelineWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid id, PipelineWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> ArchiveAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken);

    /// <summary>The board of a posting: its stages as columns, the count of active applications in each and a page of cards.</summary>
    Task<PeopleResult> BoardAsync(BoardQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> MoveAsync(Guid applicationId, StageMove move, CancellationToken cancellationToken);

    Task<PeopleResult> RejectAsync(Guid applicationId, StageReject reject, CancellationToken cancellationToken);

    Task<PeopleResult> WithdrawAsync(Guid applicationId, RecruitmentAction action, CancellationToken cancellationToken);

    Task<PeopleResult> ReopenAsync(Guid applicationId, RecruitmentAction action, CancellationToken cancellationToken);

    Task<PeopleResult> HistoryAsync(Guid applicationId, CancellationToken cancellationToken);
}

/// <summary>The recruiter's confirmation of parser suggestions: the fields taken over into the candidate's profile.</summary>
public sealed record ParsedConfirm(IReadOnlyList<string>? Fields, long? RowVersion);

/// <summary>A held request to merge one candidate into another (a duplicate), with the reason.</summary>
public sealed record MergeWrite(Guid? SourceId, Guid? TargetId, string? Reason);

/// <summary>Resume parsing suggestions and duplicate candidates (FR-HRM-REC-04).</summary>
public interface ICandidateTools
{
    /// <summary>Reads the application's scanned resume with the local parser and keeps the suggestions on the application. Nothing is written to the candidate.</summary>
    Task<PeopleResult> ParseAsync(Guid applicationId, CancellationToken cancellationToken);

    /// <summary>Takes the named suggested fields over into the candidate's profile (the recruiter has looked at them).</summary>
    Task<PeopleResult> ConfirmParsedAsync(Guid applicationId, ParsedConfirm confirm, CancellationToken cancellationToken);

    /// <summary>The other candidates who share the e-mail, phone or identifier hash, in the caller's view only.</summary>
    Task<PeopleResult> DuplicatesAsync(Guid candidateId, CancellationToken cancellationToken);

    Task<PeopleResult> MergePreviewAsync(Guid sourceId, Guid targetId, CancellationToken cancellationToken);

    /// <summary>Holds the merge for a second person (maker-checker); applying it moves the applications and keeps every consent row.</summary>
    Task<PeopleResult> RequestMergeAsync(MergeWrite write, CancellationToken cancellationToken);
}

public sealed record InterviewWrite(
    int? Round,
    DateTimeOffset? StartsAt,
    DateTimeOffset? EndsAt,
    string? Mode,
    string? Link,
    string? Location,
    IReadOnlyList<Guid>? Panel,
    Guid? TemplateId,
    string? Language,
    long? RowVersion);

public sealed record InterviewChange(DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, string? Mode, string? Link, string? Location, string? Reason, long? RowVersion);

public sealed record PanelResponse(string? Response, long? RowVersion);

public sealed record AvailabilityQuery(Guid ApplicationId, IReadOnlyList<Guid> Employments, DateTimeOffset From, DateTimeOffset To);

public sealed record InterviewQuery(Guid? ApplicationId, bool Mine, DateTimeOffset? From, DateTimeOffset? To, string? Status, int Page, int PageSize);

/// <summary>Interviews, their panels, availability and invitations (FR-HRM-REC-06). No calendar integration: the invitation is an .ics file.</summary>
public interface IInterviewService
{
    Task<PeopleResult> ListAsync(InterviewQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> ScheduleAsync(Guid applicationId, InterviewWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RescheduleAsync(Guid id, InterviewChange change, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken);

    Task<PeopleResult> CompleteAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken);

    Task<PeopleResult> RespondAsync(Guid id, PanelResponse response, CancellationToken cancellationToken);

    Task<PeopleResult> AvailabilityAsync(AvailabilityQuery query, CancellationToken cancellationToken);

    /// <summary>The calendar file of an interview, for a panel member or a recruiter who may read it.</summary>
    Task<(PeopleResult Result, string? Ics)> IcsAsync(Guid id, CancellationToken cancellationToken);
}

public sealed record TemplateWrite(Guid? CompanyId, string? Code, JsonElement? Name, JsonElement? Competencies, int? ScaleMin, int? ScaleMax, long? RowVersion);

public sealed record RatingWrite(string? Competency, decimal? Rating, string? Comment);

public sealed record ScorecardWrite(IReadOnlyList<RatingWrite>? Ratings, string? Comment, string? Recommendation, long? RowVersion);

public sealed record CompareQuery(Guid PostingId, IReadOnlyList<Guid>? Applications);

/// <summary>Scorecard templates, interviewers' own scorecards and the combined view (FR-HRM-REC-07, BR-13).</summary>
public interface IScorecardService
{
    Task<PeopleResult> TemplatesAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateTemplateAsync(TemplateWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateTemplateAsync(Guid id, TemplateWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> MineAsync(string? status, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> SaveAsync(Guid id, ScorecardWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(Guid id, ScorecardWrite write, CancellationToken cancellationToken);

    /// <summary>The scorecards of an application as far as the caller may see them (blind scoring: an interviewer sees others only after their own is submitted).</summary>
    Task<PeopleResult> SummaryAsync(Guid applicationId, CancellationToken cancellationToken);

    /// <summary>Side by side results of several applications of a posting, for readers of all scores.</summary>
    Task<PeopleResult> CompareAsync(CompareQuery query, CancellationToken cancellationToken);
}

public sealed record AssessmentWrite(Guid? StageId, string? Kind, string? Provider, decimal? Score, decimal? MaxScore, string? Summary);

/// <summary>A result an assessment provider's connector pushes with an API key of scope <c>hrm.assessments.push</c>; it names the application by its id.</summary>
public sealed record AssessmentPush(Guid? ApplicationId, string? Kind, string? Provider, decimal? Score, decimal? MaxScore, string? Summary);

public interface IAssessmentService
{
    Task<PeopleResult> ListAsync(Guid applicationId, CancellationToken cancellationToken);

    Task<PeopleResult> AddAsync(Guid applicationId, AssessmentWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> PushAsync(AssessmentPush push, CancellationToken cancellationToken);
}

public sealed record ConsentRecord(string? Action, string? Note);

public sealed record CheckContact(string? Name, string? Relationship, string? Email, string? Phone);

public sealed record CheckWrite(string? Kind, CheckContact? Contact, Guid? ConsentId);

public sealed record CheckUpdate(string? Status, string? Result, long? RowVersion);

/// <summary>Reference and background checks: tracking only, with the candidate's consent first and a restricted result (FR-HRM-REC-09).</summary>
public interface IReferenceCheckService
{
    Task<PeopleResult> ListAsync(Guid applicationId, CancellationToken cancellationToken);

    /// <summary>Records, as a recruiter, that the candidate agreed to reference checks (kind <c>reference_check</c>, channel <c>recruiter</c>).</summary>
    Task<PeopleResult> RecordConsentAsync(Guid applicationId, ConsentRecord record, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(Guid applicationId, CheckWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid id, CheckUpdate update, CancellationToken cancellationToken);

    Task<PeopleResult> RevealContactAsync(Guid id, CancellationToken cancellationToken);
}
