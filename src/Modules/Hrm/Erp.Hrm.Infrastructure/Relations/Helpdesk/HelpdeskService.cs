using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Sync;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Helpdesk;

/// <summary>
/// The HR helpdesk (slice S1.72c items 14; FR-HRM-ERL-05, -08, WSP-17). <b>Who sees a ticket:</b> its requester (internal notes never), the agents of its queue, and holders of
/// <c>hrm.helpdesk.manage</c> (every ticket of the company); anybody else gets "not found". Message bodies are sealed with the customer's key. The service-level clock of a
/// category is a parameter with no default; its working basis stands still on the company's days off (<see cref="HelpdeskSla"/>). Nothing here applies an outcome to a person's record.
/// </summary>
internal sealed partial class HelpdeskService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    INumberAllocator numbers,
    IFieldEncryptorProvider keys,
    EmploymentApplier applier,
    CaseCalendar calendar,
    IOrgStructure org,
    ICurrentClientAction currentAction,
    IClientActions actions) : IHelpdeskService
{
    public const string Stale = "errors.data.concurrency";
    public const string CodeInvalid = "errors.hrm.helpdesk.code_invalid";
    public const string NameInvalid = "errors.hrm.helpdesk.name_invalid";
    public const string CodeTaken = "errors.hrm.helpdesk.code_taken";
    public const string QueueInvalid = "errors.hrm.helpdesk.queue_invalid";
    public const string HoursInvalid = "errors.hrm.helpdesk.hours_invalid";
    public const string BasisInvalid = "errors.hrm.helpdesk.basis_invalid";
    public const string RoutingInvalid = "errors.hrm.helpdesk.routing_invalid";
    public const string CategoryInvalid = "errors.hrm.helpdesk.category_invalid";
    public const string SubjectInvalid = "errors.hrm.helpdesk.subject_invalid";
    public const string BodyInvalid = "errors.hrm.helpdesk.body_invalid";
    public const string PriorityInvalid = "errors.hrm.helpdesk.priority_invalid";
    public const string ChannelInvalid = "errors.hrm.helpdesk.channel_invalid";
    public const string EmploymentRequired = "errors.hrm.helpdesk.employment_required";
    public const string RequesterHasNoUser = "errors.hrm.helpdesk.requester_has_no_user";
    public const string TicketClosed = "errors.hrm.helpdesk.ticket_closed";
    public const string MoveInvalid = "errors.hrm.helpdesk.move_invalid";
    public const string NotAgent = "errors.hrm.helpdesk.not_agent";
    public const string AssigneeInvalid = "errors.hrm.helpdesk.assignee_invalid";
    public const string NotResolved = "errors.hrm.helpdesk.not_resolved";
    public const string AlreadyRated = "errors.hrm.helpdesk.already_rated";
    public const string ScoreInvalid = "errors.hrm.helpdesk.score_invalid";
    public const string MergeInvalid = "errors.hrm.helpdesk.merge_invalid";
    public const string CannedInvalid = "errors.hrm.helpdesk.canned_invalid";

    public const int MaxText = 20000;
    public const int MaxSubject = 200;
    public const int MaxSuggestions = 3;

    private static readonly string[] Current = ["active", "on_notice"];

    // ================================================================== who is the caller

    private async Task<bool> IsManagerAsync(CancellationToken ct) => await permissions.HasPermissionAsync(HelpdeskPermissions.Manage, ct).ConfigureAwait(false);

    private async Task<Employment?> OwnEmploymentAsync(CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && Current.Contains(e.Status)).OrderBy(e => e.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    private static readonly string[] Staff = [HelpdeskPermissions.Manage, HelpdeskPermissions.Agent];

    /// <summary>Whether the caller manages the helpdesk of this company: a right given for another company does not count here (S1.84c, R-2600).</summary>
    private Task<bool> IsManagerOfAsync(Guid company, CancellationToken ct) => MayInAsync(company, ct, HelpdeskPermissions.Manage);

    /// <summary>Whether one of the rights is held for this company.</summary>
    private async Task<bool> MayInAsync(Guid company, CancellationToken ct, params string[] rights)
    {
        foreach (var right in rights)
        {
            if (await caller.CoversCompanyAsync(right, company, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Those of the companies one of the rights is held for.</summary>
    private async Task<List<Guid>> CompaniesAsync(IEnumerable<Guid> companies, CancellationToken ct, params string[] rights)
    {
        var held = new List<Guid>();
        foreach (var company in companies.Distinct())
        {
            if (await MayInAsync(company, ct, rights).ConfigureAwait(false))
            {
                held.Add(company);
            }
        }

        return held;
    }

    /// <summary>The company the caller works in: the one asked for when the caller manages its helpdesk, else their own employment's.</summary>
    private async Task<Guid?> CompanyAsync(Guid? asked, CancellationToken ct)
    {
        if (asked is { } company && await IsManagerOfAsync(company, ct).ConfigureAwait(false))
        {
            return company;
        }

        return (await OwnEmploymentAsync(ct).ConfigureAwait(false))?.CompanyId ?? asked;
    }

    /// <summary>Whether the caller works the ticket's queue: a manager, or an agent who is a member of it.</summary>
    private async Task<bool> IsAgentOfAsync(Guid queueId, CancellationToken ct)
    {
        var company = await db.Set<HelpdeskQueue>().AsNoTracking().Where(q => q.Id == queueId).Select(q => (Guid?)q.CompanyId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (company is not { } c)
        {
            return false;
        }

        if (await IsManagerOfAsync(c, ct).ConfigureAwait(false))
        {
            return true;
        }

        return await MayInAsync(c, ct, HelpdeskPermissions.Agent).ConfigureAwait(false)
            && await db.Set<HelpdeskQueueMember>().AsNoTracking().AnyAsync(m => m.QueueId == queueId && m.UserId == actor.UserId && m.RemovedAt == null, ct).ConfigureAwait(false);
    }

    private DateTimeOffset Now() => new(clock.UtcNow.UtcTicks / 10 * 10, TimeSpan.Zero);

    private static string? Code(string? raw)
    {
        var code = raw?.Trim();
        return code is { Length: > 0 and <= 60 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? code : null;
    }

    private static bool NameOk(IReadOnlyDictionary<string, string>? name) =>
        name is not null && name.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en) && en.Length <= 200 && name.Values.All(v => v.Length <= 200);

    private static Dictionary<string, string> Names(JsonDocument name) => Policies.PolicyAttributeReader.Names(name);

    private static JsonDocument NameJson(IReadOnlyDictionary<string, string> name) => JsonSerializer.SerializeToDocument(name.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value.Trim()));

    private static PeopleResult Done(object body) => new(PeopleOutcome.Done, Body: body);

    private static PeopleResult Created(object body) => new(PeopleOutcome.Created, Body: body);

    // ================================================================== setup

    public async Task<PeopleResult> QueuesAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await IsManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var rows = await db.Set<HelpdeskQueue>().AsNoTracking().Where(q => companyId == null || q.CompanyId == companyId).OrderBy(q => q.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var managed = await CompaniesAsync(rows.Select(q => q.CompanyId), cancellationToken, HelpdeskPermissions.Manage).ConfigureAwait(false);
        rows = [.. rows.Where(q => managed.Contains(q.CompanyId))];
        var members = await db.Set<HelpdeskQueueMember>().AsNoTracking().Where(m => m.RemovedAt == null).Select(m => new { m.QueueId, m.UserId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(q => new
        {
            q.Id, q.CompanyId, q.Code, Name = Names(q.NameI18n), q.Status, q.RowVersion,
            Members = members.Where(m => m.QueueId == q.Id).Select(m => m.UserId).ToList(),
        }).ToList());
    }

    public async Task<PeopleResult> CreateQueueAsync(QueueWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await IsManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (Code(write.Code) is not { } code || write.CompanyId is not { } company)
        {
            return PeopleResult.Invalid(CodeInvalid);
        }

        if (!await IsManagerOfAsync(company, cancellationToken).ConfigureAwait(false) || !await CaseTypeService.CompanyExistsAsync(db, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound; // a company this customer does not have: the same answer as for anything else it does not show
        }

        if (!NameOk(write.Name))
        {
            return PeopleResult.Invalid(NameInvalid);
        }

        if (await db.Set<HelpdeskQueue>().AnyAsync(q => q.CompanyId == company && q.Code == code, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(CodeTaken);
        }

        var now = Now();
        var row = new HelpdeskQueue
        {
            Id = Guid.CreateVersion7(now), CompanyId = company, Code = code, NameI18n = NameJson(write.Name!), Status = "active",
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { row.Id, row.Code });
    }

    public async Task<PeopleResult> AddQueueMemberAsync(Guid queueId, Guid userId, CancellationToken cancellationToken)
    {
        if (!await IsManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var queue = await db.Set<HelpdeskQueue>().AsNoTracking().FirstOrDefaultAsync(q => q.Id == queueId, cancellationToken).ConfigureAwait(false);
        if (queue is null || !await IsManagerOfAsync(queue.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // An agent is a person of the company with a current employment and a user (their own employment, so a leaver keeps no seat).
        var known = await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.UserRef == userId && e.CompanyId == queue.CompanyId && Current.Contains(e.Status), cancellationToken).ConfigureAwait(false);
        if (!known)
        {
            return PeopleResult.Invalid(AssigneeInvalid);
        }

        if (await db.Set<HelpdeskQueueMember>().AnyAsync(m => m.QueueId == queueId && m.UserId == userId && m.RemovedAt == null, cancellationToken).ConfigureAwait(false))
        {
            return Done(new { queueId, userId });
        }

        var now = Now();
        db.Add(new HelpdeskQueueMember
        {
            Id = Guid.CreateVersion7(now), CompanyId = queue.CompanyId, QueueId = queueId, UserId = userId,
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { queueId, userId });
    }

    public async Task<PeopleResult> RemoveQueueMemberAsync(Guid queueId, Guid userId, CancellationToken cancellationToken)
    {
        if (!await IsManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<HelpdeskQueueMember>().FirstOrDefaultAsync(m => m.QueueId == queueId && m.UserId == userId && m.RemovedAt == null, cancellationToken).ConfigureAwait(false);
        if (row is null || !await IsManagerOfAsync(row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = Now();
        row.RemovedAt = now;
        EmploymentApplier.Bump(row, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.NoContent);
    }

    public async Task<PeopleResult> CategoriesAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var company = await CompanyAsync(companyId, cancellationToken).ConfigureAwait(false);
        if (company is not { } of
            || (of != (await OwnEmploymentAsync(cancellationToken).ConfigureAwait(false))?.CompanyId && !await MayInAsync(of, cancellationToken, [.. Staff, HelpdeskPermissions.ReadOwn]).ConfigureAwait(false)))
        {
            return PeopleResult.NotFound;
        }

        var manager = await IsManagerOfAsync(of, cancellationToken).ConfigureAwait(false);
        var rows = await db.Set<HelpdeskCategory>().AsNoTracking().Where(c => c.CompanyId == company && (manager || c.Status == "active")).OrderBy(c => c.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(c => new
        {
            c.Id, c.CompanyId, c.Code, Name = Names(c.NameI18n), c.QueueId, c.ResponseHours, c.ResolutionHours, c.HoursBasis, c.Status, c.RowVersion,
            Routing = manager ? (JsonElement?)c.Routing.RootElement.Clone() : null,
        }).ToList());
    }

    private async Task<PeopleResult?> CheckCategoryAsync(CategoryWrite write, Guid company, CancellationToken ct)
    {
        if (!NameOk(write.Name))
        {
            return PeopleResult.Invalid(NameInvalid);
        }

        if (write.ResponseHours is not > 0 || write.ResolutionHours is not > 0 || write.ResponseHours > 8760 || write.ResolutionHours > 8760)
        {
            return PeopleResult.Invalid(HoursInvalid);
        }

        if (write.HoursBasis is not ("working" or "calendar"))
        {
            return PeopleResult.Invalid(BasisInvalid);
        }

        if (write.QueueId is not { } queue || !await db.Set<HelpdeskQueue>().AsNoTracking().AnyAsync(q => q.Id == queue && q.CompanyId == company && q.Status == "active", ct).ConfigureAwait(false))
        {
            return PeopleResult.Invalid(QueueInvalid);
        }

        if (write.Routing is { } routing)
        {
            if (routing.ValueKind != JsonValueKind.Array)
            {
                return PeopleResult.Invalid(RoutingInvalid);
            }

            var queues = await db.Set<HelpdeskQueue>().AsNoTracking().Where(q => q.CompanyId == company && q.Status == "active").Select(q => q.Code).ToListAsync(ct).ConfigureAwait(false);
            foreach (var entry in routing.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("rule", out var rule) || !entry.TryGetProperty("queueCode", out var qc)
                    || qc.ValueKind != JsonValueKind.String || !queues.Contains(qc.GetString()!)
                    || Application.Publications.PublicationRules.ParseRule(rule).Rule is null)
                {
                    return PeopleResult.Invalid(RoutingInvalid);
                }
            }
        }

        return null;
    }

    public async Task<PeopleResult> CreateCategoryAsync(CategoryWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await IsManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (Code(write.Code) is not { } code || write.CompanyId is not { } company)
        {
            return PeopleResult.Invalid(CodeInvalid);
        }

        if (!await IsManagerOfAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await CheckCategoryAsync(write, company, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        if (await db.Set<HelpdeskCategory>().AnyAsync(c => c.CompanyId == company && c.Code == code, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(CodeTaken);
        }

        var now = Now();
        var row = new HelpdeskCategory
        {
            Id = Guid.CreateVersion7(now), CompanyId = company, Code = code, NameI18n = NameJson(write.Name!), QueueId = write.QueueId!.Value,
            ResponseHours = write.ResponseHours!.Value, ResolutionHours = write.ResolutionHours!.Value, HoursBasis = write.HoursBasis!,
            Routing = write.Routing is { } r ? JsonSerializer.SerializeToDocument(r) : JsonDocument.Parse("[]"), Status = "active",
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { row.Id, row.Code });
    }

    public async Task<PeopleResult> UpdateCategoryAsync(Guid id, CategoryWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await IsManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<HelpdeskCategory>().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await IsManagerOfAsync(row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await CheckCategoryAsync(write, row.CompanyId, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        // The tickets already raised keep the clock they were given (the deadlines are on the ticket); only new tickets follow the change.
        row.NameI18n = NameJson(write.Name!);
        row.QueueId = write.QueueId!.Value;
        row.ResponseHours = write.ResponseHours!.Value;
        row.ResolutionHours = write.ResolutionHours!.Value;
        row.HoursBasis = write.HoursBasis!;
        row.Routing = write.Routing is { } r ? JsonSerializer.SerializeToDocument(r) : row.Routing;
        EmploymentApplier.Bump(row, Now(), actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(new { row.Id, row.RowVersion });
    }

    public async Task<PeopleResult> RetireCategoryAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await IsManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<HelpdeskCategory>().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await IsManagerOfAsync(row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        row.Status = "retired";
        EmploymentApplier.Bump(row, Now(), actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.NoContent);
    }

    public async Task<PeopleResult> CannedAsync(Guid? categoryId, CancellationToken cancellationToken)
    {
        var anyAgent = await IsManagerAsync(cancellationToken).ConfigureAwait(false) || await permissions.HasPermissionAsync(HelpdeskPermissions.Agent, cancellationToken).ConfigureAwait(false);
        if (!anyAgent)
        {
            return PeopleResult.NotFound;
        }

        var rows = await db.Set<HelpdeskCanned>().AsNoTracking().Where(c => c.Status == "active" && (categoryId == null || c.CategoryId == null || c.CategoryId == categoryId)).OrderBy(c => c.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var held = await CompaniesAsync(rows.Select(c => c.CompanyId), cancellationToken, Staff).ConfigureAwait(false);
        rows = [.. rows.Where(c => held.Contains(c.CompanyId))];
        return Done(rows.Select(c => new { c.Id, c.Code, Title = Names(c.TitleI18n), Body = Names(c.BodyI18n), c.CategoryId }).ToList());
    }

    public async Task<PeopleResult> CreateCannedAsync(CannedWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await IsManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (Code(write.Code) is not { } code || write.CompanyId is not { } company)
        {
            return PeopleResult.Invalid(CodeInvalid);
        }

        if (!await IsManagerOfAsync(company, cancellationToken).ConfigureAwait(false) || !await CaseTypeService.CompanyExistsAsync(db, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!NameOk(write.Title) || write.Body is null || !write.Body.TryGetValue("en", out var en) || string.IsNullOrWhiteSpace(en) || write.Body.Values.Any(v => v.Length > MaxText))
        {
            return PeopleResult.Invalid(CannedInvalid);
        }

        if (write.CategoryId is { } cat && !await db.Set<HelpdeskCategory>().AsNoTracking().AnyAsync(c => c.Id == cat && c.CompanyId == company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Invalid(CategoryInvalid);
        }

        if (await db.Set<HelpdeskCanned>().AnyAsync(c => c.CompanyId == company && c.Code == code, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(CodeTaken);
        }

        var now = Now();
        var row = new HelpdeskCanned
        {
            Id = Guid.CreateVersion7(now), CompanyId = company, Code = code, TitleI18n = NameJson(write.Title!), BodyI18n = NameJson(write.Body), CategoryId = write.CategoryId,
            Status = "active", CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { row.Id, row.Code });
    }

    public async Task<PeopleResult> RetireCannedAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await IsManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<HelpdeskCanned>().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await IsManagerOfAsync(row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        row.Status = "retired";
        EmploymentApplier.Bump(row, Now(), actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.NoContent);
    }
}
