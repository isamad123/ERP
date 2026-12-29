using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Relations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Relations;

/// <summary>
/// Announcements, polls, surveys and the directory (slice S1.72c instalment 2; FR-HRM-ERL-06, -07, NTF-13). The service checks the permission, the audience and the minimum group;
/// whatever the caller may not see answers 404. Licence key <c>hrm.relations</c> (R-1450). Survey answers carry no person (R-1550, R-1552).
/// </summary>
public static class EngagementEndpoints
{
    private const string Base = "/api/hrm/engagement";
    private const string Announcements = "hrm.announcements";
    private const string Polls = "hrm.polls";
    private const string Surveys = "hrm.surveys";
    private const string Directory = "hrm.employments";

    private static readonly EntitlementMetadata Licence = new(CaseNames.Entitlement, "hrm");

    public static IEndpointRouteBuilder MapHrmEngagementEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Announcements
        Tag(app.MapGet(Base + "/announcements", async ([FromQuery] Guid? companyId, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AnnouncementsAsync(companyId, ct).ConfigureAwait(false))), "catalog", Announcements, EngagementPermissions.AnnouncementsManage);
        Tag(app.MapPost(Base + "/announcements", async (AnnouncementWrite body, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAnnouncementAsync(body, ct).ConfigureAwait(false))), "create", Announcements, EngagementPermissions.AnnouncementsManage);
        Tag(app.MapPut(Base + "/announcements/{id:guid}", async (Guid id, AnnouncementWrite body, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAnnouncementAsync(id, body, ct).ConfigureAwait(false))), "record_action", Announcements, EngagementPermissions.AnnouncementsManage);
        Tag(app.MapPost(Base + "/announcements/{id:guid}/publish", async (Guid id, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PublishAnnouncementAsync(id, ct).ConfigureAwait(false))), "record_action", Announcements, EngagementPermissions.AnnouncementsManage);
        Tag(app.MapPost(Base + "/announcements/{id:guid}/withdraw", async (Guid id, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WithdrawAnnouncementAsync(id, ct).ConfigureAwait(false))), "record_action", Announcements, EngagementPermissions.AnnouncementsManage);
        Tag(app.MapGet(Base + "/announcements/{id:guid}/tracking", async (Guid id, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TrackingAsync(id, ct).ConfigureAwait(false))), "record_action", Announcements, EngagementPermissions.AnnouncementsManage);
        Tag(app.MapGet(Base + "/my/announcements", async (IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyAnnouncementsAsync(ct).ConfigureAwait(false))), "catalog", Announcements, EngagementPermissions.AnnouncementsRead);
        Tag(app.MapPost(Base + "/my/announcements/{id:guid}/acknowledge", async (Guid id, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AcknowledgeAsync(id, ct).ConfigureAwait(false))), "record_action", Announcements, EngagementPermissions.AnnouncementsRead);

        // Polls
        Tag(app.MapGet(Base + "/polls", async ([FromQuery] Guid? companyId, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PollsAsync(companyId, ct).ConfigureAwait(false))), "catalog", Polls, EngagementPermissions.PollsManage);
        Tag(app.MapPost(Base + "/polls", async (PollWrite body, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreatePollAsync(body, ct).ConfigureAwait(false))), "create", Polls, EngagementPermissions.PollsManage);
        Tag(app.MapPut(Base + "/polls/{id:guid}", async (Guid id, PollWrite body, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdatePollAsync(id, body, ct).ConfigureAwait(false))), "record_action", Polls, EngagementPermissions.PollsManage);
        Tag(app.MapDelete(Base + "/polls/{id:guid}", async (Guid id, [FromQuery] long? rowVersion, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DeletePollAsync(id, rowVersion, ct).ConfigureAwait(false))), "record_action", Polls, EngagementPermissions.PollsManage);
        Tag(app.MapPost(Base + "/polls/{id:guid}/open", async (Guid id, [FromQuery] long? rowVersion, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OpenPollAsync(id, rowVersion, ct).ConfigureAwait(false))), "record_action", Polls, EngagementPermissions.PollsManage);
        Tag(app.MapPost(Base + "/polls/{id:guid}/close", async (Guid id, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ClosePollAsync(id, ct).ConfigureAwait(false))), "record_action", Polls, EngagementPermissions.PollsManage);
        Tag(app.MapGet(Base + "/polls/{id:guid}/results", async (Guid id, [FromQuery] string? by, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PollResultsAsync(id, by, ct).ConfigureAwait(false))), "record_action", Polls, EngagementPermissions.SurveysResults);
        Tag(app.MapGet(Base + "/my/polls", async (IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyPollsAsync(ct).ConfigureAwait(false))), "catalog", Polls, EngagementPermissions.PollsVote);
        Tag(app.MapPost(Base + "/my/polls/{id:guid}/vote", async (Guid id, PollVoteWrite body, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.VoteAsync(id, body, ct).ConfigureAwait(false))), "record_action", Polls, EngagementPermissions.PollsVote);

        // Surveys
        Tag(app.MapGet(Base + "/surveys", async ([FromQuery] Guid? companyId, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SurveysAsync(companyId, ct).ConfigureAwait(false))), "catalog", Surveys, EngagementPermissions.SurveysManage);
        Tag(app.MapPost(Base + "/surveys", async (SurveyWrite body, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateSurveyAsync(body, ct).ConfigureAwait(false))), "create", Surveys, EngagementPermissions.SurveysManage);
        Tag(app.MapPut(Base + "/surveys/{id:guid}", async (Guid id, SurveyWrite body, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateSurveyAsync(id, body, ct).ConfigureAwait(false))), "record_action", Surveys, EngagementPermissions.SurveysManage);
        Tag(app.MapDelete(Base + "/surveys/{id:guid}", async (Guid id, [FromQuery] long? rowVersion, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DeleteSurveyAsync(id, rowVersion, ct).ConfigureAwait(false))), "record_action", Surveys, EngagementPermissions.SurveysManage);
        Tag(app.MapPost(Base + "/surveys/{id:guid}/open", async (Guid id, [FromQuery] long? rowVersion, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OpenSurveyAsync(id, rowVersion, ct).ConfigureAwait(false))), "record_action", Surveys, EngagementPermissions.SurveysManage);
        Tag(app.MapPost(Base + "/surveys/{id:guid}/close", async (Guid id, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CloseSurveyAsync(id, ct).ConfigureAwait(false))), "record_action", Surveys, EngagementPermissions.SurveysManage);
        Tag(app.MapGet(Base + "/surveys/{id:guid}/results", async (Guid id, [FromQuery] string? by, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SurveyResultsAsync(id, by, ct).ConfigureAwait(false))), "record_action", Surveys, EngagementPermissions.SurveysResults);
        Tag(app.MapGet(Base + "/my/surveys", async (IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MySurveysAsync(ct).ConfigureAwait(false))), "catalog", Surveys, EngagementPermissions.SurveysRespond);
        Tag(app.MapPost(Base + "/my/surveys/{id:guid}/respond", async (Guid id, SurveyAnswerWrite body, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RespondAsync(id, body, ct).ConfigureAwait(false))), "record_action", Surveys, EngagementPermissions.SurveysRespond);

        // Directory (the target filter of item 19: company, unit with its subtree, location, a search of number or title)
        Tag(app.MapGet("/api/hrm/directory", async ([FromQuery] Guid? companyId, [FromQuery] Guid? unitId, [FromQuery] Guid? locationId, [FromQuery] string? search, [FromQuery] int? limit, IEngagementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DirectoryAsync(companyId, unitId, locationId, search, limit, ct).ConfigureAwait(false))), "catalog", Directory, EngagementPermissions.DirectoryRead);
        return app;
    }

    private static RouteHandlerBuilder Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Licence);
}
