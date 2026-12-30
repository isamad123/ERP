using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>A requisition as written by the hiring manager, recruiter or HR (create and change of a draft). A change leaves what it does not name; <paramref name="Clear"/> empties
/// positionId, gradeId, locationId, employmentType, neededBy, justification or hiringManagerEmploymentId (G15).</summary>
public sealed record RequisitionWrite(
    Guid? CompanyId,
    Guid? PositionId,
    Guid? OrgUnitId,
    Guid? GradeId,
    Guid? LocationId,
    string? JobTitle,
    string? EmploymentType,
    int? Headcount,
    DateOnly? NeededBy,
    string? Justification,
    Guid? HiringManagerEmploymentId,
    Guid? RecruiterUserId,
    long? RowVersion,
    IReadOnlyList<string>? Clear = null);

/// <summary>Sending a draft for approval; the exception reason is needed when the vacancy or budget check fails.</summary>
public sealed record RequisitionSubmit(string? ExceptionReason, long? RowVersion);

/// <summary>An action on a record that needs only its row version and, for some, a reason.</summary>
public sealed record RecruitmentAction(long? RowVersion, string? Reason);

public sealed record RequisitionQuery(Guid? CompanyId, string? Status, int Page, int PageSize);

/// <summary>Requisitions (FR-HRM-REC-01, FR-XM-32): list, read, draft, check, submit to document type <c>hrm.requisition</c>, cancel and close.</summary>
public interface IRequisitionService
{
    /// <summary>
    /// Finds a colleague of a company for a requisition's hiring manager or an interview's panel (G1 line A24, R-3266): name and employee number of current employees, for whoever manages
    /// requisitions or interviews there. A recruiter reads no employee records for it.
    /// </summary>
    Task<PeopleResult> PeopleAsync(Guid? companyId, string? search, CancellationToken cancellationToken);

    Task<PeopleResult> ListAsync(RequisitionQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(RequisitionWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid id, RequisitionWrite write, CancellationToken cancellationToken);

    /// <summary>The vacancy or budget check as it stands now, written nowhere.</summary>
    Task<PeopleResult> CheckAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(Guid id, RequisitionSubmit submit, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken);

    Task<PeopleResult> CloseAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken);
}

/// <summary>A choice of a choice question: its code and its label in the posting's languages.</summary>
public sealed record QuestionOption(string? Code, IReadOnlyDictionary<string, string>? Label);

/// <summary>One screening question as a recruiter writes it.</summary>
public sealed record QuestionWrite(string? Kind, bool? Required, JsonElement? Text, IReadOnlyList<QuestionOption>? Options, JsonElement? Knockout);

/// <summary>The questions of a posting, replaced as a set while it is a draft.</summary>
public sealed record QuestionsWrite(IReadOnlyList<QuestionWrite>? Questions, long? RowVersion);

/// <summary>
/// A posting as a recruiter writes it. <paramref name="ClosesOn"/> and <paramref name="PublicOn"/> are days of the company's calendar and come before the moments
/// (R-3532); <paramref name="Audience"/> is one of <see cref="PostingAudience"/>, <c>internal_first</c> with the day it goes on the careers page (R-3530).
/// </summary>
public sealed record PostingWrite(
    Guid? RequisitionId,
    string? Title,
    string? Description,
    Guid? LocationId,
    string? EmploymentType,
    string? TemplateCode,
    string? Language,
    DateTimeOffset? OpensAt,
    DateTimeOffset? ClosesAt,
    JsonElement? Custom,
    long? RowVersion,
    DateOnly? ClosesOn = null,
    string? Audience = null,
    DateOnly? PublicOn = null);

public sealed record PostingQuery(Guid? CompanyId, Guid? RequisitionId, string? Status, int Page, int PageSize);

/// <summary>Postings (FR-HRM-REC-02): draft from a requisition (and a template), questions, publish, unpublish (back to draft before any application), close.</summary>
public interface IPostingService
{
    Task<PeopleResult> ListAsync(PostingQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(PostingWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid id, PostingWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> SetQuestionsAsync(Guid id, QuestionsWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> PublishAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken);

    Task<PeopleResult> UnpublishAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken);

    Task<PeopleResult> CloseAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken);
}

public sealed record CandidateQuery(Guid? CompanyId, Guid? PostingId, string? Search, int Page, int PageSize);

public sealed record ApplicationQuery(Guid? CompanyId, Guid? PostingId, string? Status, bool? ReviewNeeded, int Page, int PageSize);

/// <summary>A recruiter's decision on an application in the review queue: keep it (the knockout was looked at) or reject it with a reason.</summary>
public sealed record ApplicationReview(string? Decision, string? Reason, long? RowVersion);

/// <summary>Candidates and applications as staff see them (FR-HRM-REC-03, -04): scope by the company of the applications, field security on personal values, the sealed identifier only through the reveal (access-logged).</summary>
public interface ICandidateService
{
    Task<PeopleResult> CandidatesAsync(CandidateQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> CandidateAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> RevealIdAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> ApplicationsAsync(ApplicationQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> ApplicationAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> ReviewAsync(Guid id, ApplicationReview review, CancellationToken cancellationToken);
}
