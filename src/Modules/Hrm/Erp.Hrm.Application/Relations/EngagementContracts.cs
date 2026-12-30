using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Relations;

/// <summary>An announcement draft or change (slice S1.72c instalment 2).</summary>
public sealed record AnnouncementWrite(Guid? CompanyId, string? Title, string? Body, JsonElement? AudienceRule, bool? RequiresAck, bool? Critical, DateTimeOffset? PublishAt, DateTimeOffset? ExpiresAt);

/// <summary>One choice of a poll or a choice question.</summary>
public sealed record ChoiceWrite(string? Code, string? Text);

/// <summary>A poll draft.</summary>
public sealed record PollWrite(Guid? CompanyId, string? Question, IReadOnlyList<ChoiceWrite>? Options, bool? Multiple, bool? Anonymous, JsonElement? AudienceRule, DateOnly? ClosesOn, long? RowVersion = null);

/// <summary>A vote: the codes ticked.</summary>
public sealed record PollVoteWrite(IReadOnlyList<string>? Choices);

/// <summary>One question of a survey: a rating (1 to 5), a choice or free text.</summary>
public sealed record SurveyQuestionWrite(string? Code, string? Text, string? Type, IReadOnlyList<ChoiceWrite>? Options);

/// <summary>A survey draft. Answers are always stored without a person (R-1552), so <c>Anonymous</c> must be true.</summary>
public sealed record SurveyWrite(Guid? CompanyId, string? Kind, string? Title, IReadOnlyList<SurveyQuestionWrite>? Questions, JsonElement? SegmentRule, bool? Anonymous, DateOnly? OpensOn, DateOnly? ClosesOn, string? BreakdownBy = null, long? RowVersion = null);

/// <summary>A survey answer sheet: a value per question code (a number, a choice code or text).</summary>
public sealed record SurveyAnswerWrite(IReadOnlyDictionary<string, JsonElement>? Answers);

/// <summary>Announcements, polls, surveys and the directory (slice S1.72c instalment 2; FR-HRM-ERL-06, -07, NTF-13).</summary>
public interface IEngagementService
{
    Task<PeopleResult> AnnouncementsAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAnnouncementAsync(AnnouncementWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAnnouncementAsync(Guid id, AnnouncementWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> PublishAnnouncementAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> WithdrawAnnouncementAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> TrackingAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> MyAnnouncementsAsync(CancellationToken cancellationToken);

    Task<PeopleResult> AcknowledgeAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> PollsAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> CreatePollAsync(PollWrite write, CancellationToken cancellationToken);

    /// <summary>A draft corrected (G14, R-3690): the rules of making one; an opened poll never changes.</summary>
    Task<PeopleResult> UpdatePollAsync(Guid id, PollWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> DeletePollAsync(Guid id, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> OpenPollAsync(Guid id, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> ClosePollAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> PollResultsAsync(Guid id, string? by, CancellationToken cancellationToken);

    Task<PeopleResult> MyPollsAsync(CancellationToken cancellationToken);

    Task<PeopleResult> VoteAsync(Guid id, PollVoteWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> SurveysAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateSurveyAsync(SurveyWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateSurveyAsync(Guid id, SurveyWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> DeleteSurveyAsync(Guid id, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> OpenSurveyAsync(Guid id, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> CloseSurveyAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> SurveyResultsAsync(Guid id, string? by, CancellationToken cancellationToken);

    Task<PeopleResult> MySurveysAsync(CancellationToken cancellationToken);

    Task<PeopleResult> RespondAsync(Guid id, SurveyAnswerWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> DirectoryAsync(Guid? companyId, Guid? unitId, Guid? locationId, string? search, int? limit, CancellationToken cancellationToken);
}
