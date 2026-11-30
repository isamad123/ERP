using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Forms;

/// <summary>A form as written (slice S1.48 Build item 1). <see cref="RowVersion"/> is required to change one. Purpose is one of appraisal, probation_review, goal_review, custom.</summary>
public sealed record FormRequest(Guid? CompanyId, string? Code, IReadOnlyDictionary<string, string>? NameI18n, string? Purpose, long? RowVersion);

/// <summary>The schema document of a draft version (scales and blocks, see <see cref="FormRules"/>); <see cref="RowVersion"/> is the version row's.</summary>
public sealed record FormSchemaRequest(JsonElement Schema, long? RowVersion);

/// <summary>Answers to save: the block id and its value. <see cref="RowVersion"/> is the response row's.</summary>
public sealed record FormAnswersRequest(JsonElement Answers, long? RowVersion);

/// <summary>The design side of the form designer: forms, draft versions, publishing and retiring (slice S1.48 Build item 1; FR-HRM-PRF-03).</summary>
public interface IFormService
{
    Task<PeopleResult> CreateAsync(FormRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid formId, FormRequest request, CancellationToken cancellationToken);

    /// <summary>A form with its versions (schemas included: the caller holds the design permission).</summary>
    Task<PeopleResult> DetailAsync(Guid formId, CancellationToken cancellationToken);

    /// <summary>Starts the next draft version from the latest one (refused while a draft is open).</summary>
    Task<PeopleResult> NewVersionAsync(Guid formId, CancellationToken cancellationToken);

    Task<PeopleResult> SaveSchemaAsync(Guid versionId, FormSchemaRequest request, CancellationToken cancellationToken);

    /// <summary>Publishes a draft: it is checked in full, becomes the form's active version and never changes again; the previous active version is retired.</summary>
    Task<PeopleResult> PublishAsync(Guid versionId, CancellationToken cancellationToken);

    /// <summary>Retires a form: no new response can start (responses already started keep their version).</summary>
    Task<PeopleResult> RetireAsync(Guid formId, CancellationToken cancellationToken);

    /// <summary>A version as a role sees it: its sections reduced to those the roles (employee, manager, hr) may see. Without roles, the caller's own.</summary>
    Task<PeopleResult> PreviewAsync(Guid versionId, IReadOnlyList<string>? roles, CancellationToken cancellationToken);
}

/// <summary>The response side as the endpoints use it (the same service backs the public contract <c>IFormResponseService</c>).</summary>
public interface IFormResponses
{
    Task<PeopleResult> StartAsync(Erp.Hrm.Contracts.Forms.FormResponseStartRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> ListAsync(Guid? subjectEmploymentId, string? contextType, Guid? contextId, CancellationToken cancellationToken);

    Task<PeopleResult> DetailAsync(Guid responseId, CancellationToken cancellationToken);

    Task<PeopleResult> SaveAsync(Guid responseId, FormAnswersRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(Guid responseId, bool startSignOff, CancellationToken cancellationToken);
}
