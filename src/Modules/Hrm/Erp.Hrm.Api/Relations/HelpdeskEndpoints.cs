using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Relations;
using Erp.Kernel.Contracts.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Relations;

/// <summary>
/// The HR helpdesk and knowledge base (slice S1.72c; FR-HRM-ERL-05, -08): the setup of queues, categories and canned responses, the requester's tickets, the agents' queue and the
/// reports, and the articles. The service checks the caller's permission, queue membership and ownership; a ticket the caller may not read answers 404. Licence key
/// <c>hrm.relations</c> (R-1450).
/// </summary>
public static class HelpdeskEndpoints
{
    private const string Base = "/api/hrm/helpdesk";
    private const string Tickets = "hrm.helpdesk_tickets";
    private const string Setup = "hrm.helpdesk_categories";
    private const string Kb = "hrm.kb_articles";

    private static readonly EntitlementMetadata Licence = new(CaseNames.Entitlement, "hrm");

    public static IEndpointRouteBuilder MapHrmHelpdeskEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Setup (hrm.helpdesk.manage)
        Tag(app.MapGet(Base + "/queues", async ([FromQuery] Guid? companyId, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.QueuesAsync(companyId, ct).ConfigureAwait(false))), "catalog", Setup, HelpdeskPermissions.Manage);
        Tag(app.MapPost(Base + "/queues", async (QueueWrite body, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateQueueAsync(body, ct).ConfigureAwait(false))), "create", Setup, HelpdeskPermissions.Manage);
        Tag(app.MapPost(Base + "/queues/{id:guid}/members/{userId:guid}", async (Guid id, Guid userId, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddQueueMemberAsync(id, userId, ct).ConfigureAwait(false))), "record_action", Setup, HelpdeskPermissions.Manage);
        Tag(app.MapDelete(Base + "/queues/{id:guid}/members/{userId:guid}", async (Guid id, Guid userId, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RemoveQueueMemberAsync(id, userId, ct).ConfigureAwait(false))), "record_action", Setup, HelpdeskPermissions.Manage);
        Tag(app.MapGet(Base + "/categories", async ([FromQuery] Guid? companyId, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CategoriesAsync(companyId, ct).ConfigureAwait(false))), "catalog", Setup, HelpdeskPermissions.ReadOwn);
        Tag(app.MapPost(Base + "/categories", async (CategoryWrite body, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateCategoryAsync(body, ct).ConfigureAwait(false))), "create", Setup, HelpdeskPermissions.Manage);
        Tag(app.MapPut(Base + "/categories/{id:guid}", async (Guid id, CategoryWrite body, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateCategoryAsync(id, body, ct).ConfigureAwait(false))), "record_action", Setup, HelpdeskPermissions.Manage);
        Tag(app.MapPost(Base + "/categories/{id:guid}/retire", async (Guid id, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireCategoryAsync(id, ct).ConfigureAwait(false))), "record_action", Setup, HelpdeskPermissions.Manage);
        Tag(app.MapGet(Base + "/canned", async ([FromQuery] Guid? categoryId, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CannedAsync(categoryId, ct).ConfigureAwait(false))), "catalog", Setup, HelpdeskPermissions.Agent);
        Tag(app.MapPost(Base + "/canned", async (CannedWrite body, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateCannedAsync(body, ct).ConfigureAwait(false))), "create", Setup, HelpdeskPermissions.Manage);
        Tag(app.MapPost(Base + "/canned/{id:guid}/retire", async (Guid id, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireCannedAsync(id, ct).ConfigureAwait(false))), "record_action", Setup, HelpdeskPermissions.Manage);

        // The requester
        Tag(app.MapGet(Base + "/suggestions", async ([FromQuery] string? subject, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SuggestAsync(subject, ct).ConfigureAwait(false))), "catalog", Tickets, HelpdeskPermissions.ReadOwn);
        Tag(app.MapPost(Base + "/tickets", async (TicketCreate body, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))).WithMetadata(new MobileCommandMetadata("hrm.helpdesk.ticket")), "create", Tickets, HelpdeskPermissions.ReadOwn);
        Tag(app.MapGet(Base + "/my-tickets", async (IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(ct).ConfigureAwait(false))), "catalog", Tickets, HelpdeskPermissions.ReadOwn);
        Tag(app.MapPost(Base + "/tickets/{id:guid}/rating", async (Guid id, TicketRating body, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RateAsync(id, body, ct).ConfigureAwait(false))), "record_action", Tickets, HelpdeskPermissions.ReadOwn);

        // The requester and the agents (the service tells them apart)
        Tag(app.MapGet(Base + "/tickets/{id:guid}", async (Guid id, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", Tickets, HelpdeskPermissions.ReadOwn);
        Tag(app.MapPost(Base + "/tickets/{id:guid}/messages", async (Guid id, TicketMessage body, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReplyAsync(id, body, ct).ConfigureAwait(false))), "record_action", Tickets, HelpdeskPermissions.ReadOwn);

        // The agents
        Tag(app.MapGet(Base + "/queue-tickets", async ([FromQuery] Guid? queueId, [FromQuery] string? status, [FromQuery] int? page, [FromQuery] int? pageSize, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.QueueTicketsAsync(queueId, status, page ?? 1, pageSize ?? 50, ct).ConfigureAwait(false))), "catalog", Tickets, HelpdeskPermissions.Agent);
        Tag(app.MapPost(Base + "/tickets/{id:guid}/assign", async (Guid id, [FromBody] HelpdeskAssign body, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AssignAsync(id, body.UserId, ct).ConfigureAwait(false))), "record_action", Tickets, HelpdeskPermissions.Agent);
        Tag(app.MapPost(Base + "/tickets/{id:guid}/status", async (Guid id, TicketStatusChange body, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MoveAsync(id, body, ct).ConfigureAwait(false))), "record_action", Tickets, HelpdeskPermissions.Agent);
        Tag(app.MapPost(Base + "/tickets/{id:guid}/merge", async (Guid id, HelpdeskMerge body, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MergeAsync(id, body.IntoId, ct).ConfigureAwait(false))), "record_action", Tickets, HelpdeskPermissions.Agent);
        Tag(app.MapPost(Base + "/tickets/{id:guid}/links", async (Guid id, HelpdeskLink body, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.LinkAsync(id, body.LinkedId, ct).ConfigureAwait(false))), "record_action", Tickets, HelpdeskPermissions.Agent);
        Tag(app.MapGet(Base + "/report", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, IHelpdeskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReportAsync(companyId, from, to, ct).ConfigureAwait(false))), "catalog", Tickets, HelpdeskPermissions.Reports);

        // The knowledge base
        Tag(app.MapGet(Base + "/kb", async ([FromQuery] Guid? companyId, [FromQuery] string? search, [FromQuery] bool? manage, IKnowledgeBaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, search, manage == true, ct).ConfigureAwait(false))), "catalog", Kb, HelpdeskPermissions.KbRead);
        Tag(app.MapGet(Base + "/kb/by-code/{code}", async (string code, [FromQuery] string? language, [FromQuery] Guid? companyId, IKnowledgeBaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(code, language, companyId, ct).ConfigureAwait(false))), "record_action", Kb, HelpdeskPermissions.KbRead);
        Tag(app.MapPost(Base + "/kb/by-code/{code}/vote", async (string code, HelpdeskVote body, IKnowledgeBaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.VoteAsync(code, body.Helpful, ct).ConfigureAwait(false))), "record_action", Kb, HelpdeskPermissions.KbRead);
        Tag(app.MapPost(Base + "/kb", async (ArticleWrite body, IKnowledgeBaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Kb, HelpdeskPermissions.KbManage);
        Tag(app.MapPost(Base + "/kb/{id:guid}/versions", async (Guid id, ArticleWrite body, IKnowledgeBaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NewVersionAsync(id, body, ct).ConfigureAwait(false))), "record_action", Kb, HelpdeskPermissions.KbManage);
        Tag(app.MapPost(Base + "/kb/{id:guid}/publish", async (Guid id, IKnowledgeBaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PublishAsync(id, ct).ConfigureAwait(false))), "record_action", Kb, HelpdeskPermissions.KbManage);
        Tag(app.MapPost(Base + "/kb/{id:guid}/retire", async (Guid id, IKnowledgeBaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireAsync(id, ct).ConfigureAwait(false))), "record_action", Kb, HelpdeskPermissions.KbManage);
        return app;
    }

    private static RouteHandlerBuilder Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Licence);
}

/// <summary>The agent a ticket is given to (empty: the caller).</summary>
public sealed record HelpdeskAssign(Guid? UserId);

/// <summary>The ticket another ticket is merged into.</summary>
public sealed record HelpdeskMerge(Guid IntoId);

/// <summary>The ticket another ticket is linked to.</summary>
public sealed record HelpdeskLink(Guid LinkedId);

/// <summary>A "was this helpful" answer.</summary>
public sealed record HelpdeskVote(bool Helpful);
