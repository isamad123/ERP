using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Relations;

/// <summary>A helpdesk queue (slice S1.72c): a company's group of agents.</summary>
public sealed record QueueWrite(Guid? CompanyId, string? Code, IReadOnlyDictionary<string, string>? Name);

/// <summary>A category: what a request is about, its queue and its service levels (no default hours, AS-4).</summary>
public sealed record CategoryWrite(
    Guid? CompanyId,
    string? Code,
    IReadOnlyDictionary<string, string>? Name,
    Guid? QueueId,
    int? ResponseHours,
    int? ResolutionHours,
    string? HoursBasis,
    JsonElement? Routing);

/// <summary>A canned response in both languages, optionally for one category.</summary>
public sealed record CannedWrite(Guid? CompanyId, string? Code, IReadOnlyDictionary<string, string>? Title, IReadOnlyDictionary<string, string>? Body, Guid? CategoryId);

/// <summary>A new request: the category, what it is about and the first message; an agent may raise it for another person (<see cref="ForEmploymentId"/>, channel hr).</summary>
public sealed record TicketCreate(Guid? CategoryId, string? Subject, string? Body, string? Priority, string? Channel, Guid? ForEmploymentId);

/// <summary>A message on a ticket: a reply, or an internal note (agents only), optionally started from a canned response.</summary>
public sealed record TicketMessage(string? Body, bool? Internal, string? CannedCode);

/// <summary>A move of a ticket: <c>pending_requester</c>, <c>open</c>, <c>resolved</c>, <c>closed</c>.</summary>
public sealed record TicketStatusChange(string? Status);

/// <summary>The requester's satisfaction answer.</summary>
public sealed record TicketRating(int? Score, string? Comment);

/// <summary>An article or a new language or version of it.</summary>
public sealed record ArticleWrite(Guid? CompanyId, string? Code, string? Language, string? Title, string? Body, JsonElement? AudienceRule, string? Keywords);

/// <summary>The helpdesk's services (slice S1.72c items 14 and 15; FR-HRM-ERL-05, -08).</summary>
public interface IHelpdeskService
{
    // ---- setup (hrm.helpdesk.manage)
    Task<PeopleResult> QueuesAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateQueueAsync(QueueWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> AddQueueMemberAsync(Guid queueId, Guid userId, CancellationToken cancellationToken);

    Task<PeopleResult> RemoveQueueMemberAsync(Guid queueId, Guid userId, CancellationToken cancellationToken);

    Task<PeopleResult> CategoriesAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateCategoryAsync(CategoryWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateCategoryAsync(Guid id, CategoryWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RetireCategoryAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CannedAsync(Guid? categoryId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateCannedAsync(CannedWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RetireCannedAsync(Guid id, CancellationToken cancellationToken);

    // ---- the requester
    Task<PeopleResult> SuggestAsync(string? subject, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(TicketCreate write, CancellationToken cancellationToken);

    Task<PeopleResult> MineAsync(CancellationToken cancellationToken);

    Task<PeopleResult> RateAsync(Guid id, TicketRating rating, CancellationToken cancellationToken);

    // ---- the requester and the agents
    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> ReplyAsync(Guid id, TicketMessage message, CancellationToken cancellationToken);

    // ---- the agents
    Task<PeopleResult> QueueTicketsAsync(Guid? queueId, string? status, int page, int pageSize, CancellationToken cancellationToken);

    Task<PeopleResult> AssignAsync(Guid id, Guid? userId, CancellationToken cancellationToken);

    Task<PeopleResult> MoveAsync(Guid id, TicketStatusChange change, CancellationToken cancellationToken);

    Task<PeopleResult> MergeAsync(Guid id, Guid intoId, CancellationToken cancellationToken);

    Task<PeopleResult> LinkAsync(Guid id, Guid linkedId, CancellationToken cancellationToken);

    // ---- reports (hrm.helpdesk.reports)
    Task<PeopleResult> ReportAsync(Guid? companyId, DateOnly? firstDay, DateOnly? lastDay, CancellationToken cancellationToken);
}

/// <summary>The knowledge base (slice S1.72c item 15).</summary>
public interface IKnowledgeBaseService
{
    Task<PeopleResult> ListAsync(Guid? companyId, string? search, bool manage, CancellationToken cancellationToken);

    /// <summary>One article by its code: in the reader's own company, or in <paramref name="companyId"/> for somebody who writes the articles there (R-2928).</summary>
    Task<PeopleResult> GetAsync(string code, string? language, Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(ArticleWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> NewVersionAsync(Guid id, ArticleWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> PublishAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> RetireAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> VoteAsync(string code, bool helpful, CancellationToken cancellationToken);
}
