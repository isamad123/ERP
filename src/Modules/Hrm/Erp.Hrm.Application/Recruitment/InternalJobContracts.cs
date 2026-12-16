using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>One answer to a screening question of an internal posting; the value is the JSON the question's kind takes (text, number, choice code or yes/no).</summary>
public sealed record InternalAnswer(Guid? QuestionId, JsonElement Value);

/// <summary>
/// An employee's application to an internal posting (slice S1.66d item 22; FR-HRM-REC-15, MOB-110): consent to the processing under the privacy notice version in force, and the answers
/// to the posting's screening questions. Nothing else is asked: the name and the e-mail address come from the employee's own record.
/// </summary>
public sealed record InternalApplyRequest(string? NoticeVersion, bool? Consent, IReadOnlyList<InternalAnswer>? Answers);

/// <summary>
/// The internal postings of an employee's own company and the employee's own applications to them (slice S1.66d item 22; FR-HRM-REC-15, MOB-110, MOB-111). One store: the postings and
/// applications are the recruitment module's, and an employee who applies becomes a candidate row linked to their employment, so the application follows the pipeline like any other.
/// Every answer is about the signed-in user's own employments only; nothing takes an employee or company id from input.
/// </summary>
public interface IInternalJobService
{
    Task<PeopleResult> ListAsync(int page, int pageSize, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid postingId, CancellationToken cancellationToken);

    Task<PeopleResult> ApplyAsync(Guid postingId, InternalApplyRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> MineAsync(CancellationToken cancellationToken);

    Task<PeopleResult> WithdrawAsync(Guid applicationId, CancellationToken cancellationToken);
}
