using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Relations.Helpdesk;

internal sealed partial class HelpdeskService
{
    private static readonly string[] AgeBands = ["0-1", "2-3", "4-7", "8+"];

    // ================================================================== the requester

    public async Task<PeopleResult> SuggestAsync(string? subject, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(HelpdeskPermissions.ReadOwn, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnEmploymentAsync(cancellationToken).ConfigureAwait(false);
        return own is null ? PeopleResult.Invalid(EmploymentRequired) : Done(await SuggestedAsync(own, subject, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The articles whose words the subject shares, readable by this person (deflection suggestions, no AI).</summary>
    internal async Task<IReadOnlyList<object>> SuggestedAsync(Employment person, string? subject, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, await applier.ZoneAsync(person.CompanyId, ct).ConfigureAwait(false)).DateTime);
        var articles = await db.Set<KbArticle>().AsNoTracking().Where(a => a.CompanyId == person.CompanyId && a.Status == "published" && a.CurrentVersionId != null).ToListAsync(ct).ConfigureAwait(false);
        if (articles.Count == 0)
        {
            return [];
        }

        var current = await db.Set<KbArticleVersion>().AsNoTracking().Where(v => articles.Select(a => a.CurrentVersionId).Contains(v.Id)).ToListAsync(ct).ConfigureAwait(false);
        var candidates = new List<KbMatch.Candidate>();
        foreach (var a in articles)
        {
            var first = current.FirstOrDefault(v => v.Id == a.CurrentVersionId);
            if (first is null)
            {
                continue;
            }

            var rows = await db.Set<KbArticleVersion>().AsNoTracking().Where(v => v.ArticleId == a.Id && v.VersionNo == first.VersionNo).ToListAsync(ct).ConfigureAwait(false);
            if (!await HelpdeskAudience.MeetsAsync(db, org, person.Id, first.AudienceRule.RootElement, today, ct).ConfigureAwait(false))
            {
                continue;
            }

            candidates.Add(new KbMatch.Candidate(a.Code, string.Join(' ', rows.Select(r => r.Title)), string.Join(' ', rows.Select(r => r.Keywords)), a.HelpfulYes));
        }

        var codes = KbMatch.Suggest(subject ?? string.Empty, candidates, MaxSuggestions);
        return [.. codes.Select(c => (object)new { code = c, title = candidates.First(x => x.Code == c).Title })];
    }

    public async Task<PeopleResult> CreateAsync(TicketCreate write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var subject = write.Subject?.Trim();
        var body = write.Body?.Trim();
        var own = await OwnEmploymentAsync(cancellationToken).ConfigureAwait(false);
        var agent = await IsManagerAsync(cancellationToken).ConfigureAwait(false) || await permissions.HasPermissionAsync(HelpdeskPermissions.Agent, cancellationToken).ConfigureAwait(false);
        if (!agent && !await permissions.HasPermissionAsync(HelpdeskPermissions.ReadOwn, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (subject is not { Length: > 0 and <= MaxSubject })
        {
            return PeopleResult.Invalid(SubjectInvalid);
        }

        if (body is not { Length: > 0 and <= MaxText })
        {
            return PeopleResult.Invalid(BodyInvalid);
        }

        var priority = write.Priority ?? "normal";
        if (!HelpdeskCodes.Priorities.Contains(priority))
        {
            return PeopleResult.Invalid(PriorityInvalid);
        }

        var onBehalf = write.ForEmploymentId is not null;
        if (onBehalf && !agent)
        {
            return PeopleResult.Forbidden();
        }

        var channel = write.Channel ?? (onBehalf ? "hr" : "web");
        if (!HelpdeskCodes.Channels.Contains(channel) || (channel == "hr") != onBehalf)
        {
            return PeopleResult.Invalid(ChannelInvalid);
        }

        var requester = onBehalf ? await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == write.ForEmploymentId, cancellationToken).ConfigureAwait(false) : own;
        if (requester is null || (onBehalf && !await MayInAsync(requester.CompanyId, cancellationToken, Staff).ConfigureAwait(false)))
        {
            return PeopleResult.Invalid(EmploymentRequired);
        }

        if (requester.UserRef is not { } requesterUser)
        {
            return PeopleResult.Invalid(RequesterHasNoUser);
        }

        var category = write.CategoryId is { } cid
            ? await db.Set<HelpdeskCategory>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cid && c.CompanyId == requester.CompanyId && c.Status == "active", cancellationToken).ConfigureAwait(false)
            : null;
        if (category is null)
        {
            return PeopleResult.Invalid(CategoryInvalid);
        }

        var now = Now();
        var zone = await applier.ZoneAsync(requester.CompanyId, cancellationToken).ConfigureAwait(false);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var queueId = await RouteAsync(category, requester, today, cancellationToken).ConfigureAwait(false);
        var working = category.HoursBasis == "working";
        var off = new HashSet<DayOfWeek>();
        var holidays = new HashSet<DateOnly>();
        if (working)
        {
            (off, holidays) = await calendar.DaysOffAsync(requester.CompanyId, today, Math.Min(HelpdeskSla.MaxDaysSearched, (Math.Max(category.ResponseHours, category.ResolutionHours) / 8) + 120), cancellationToken).ConfigureAwait(false);
        }

        var responseDue = HelpdeskSla.DueAt(now, category.ResponseHours, working, zone, off, holidays);
        var resolutionDue = HelpdeskSla.DueAt(now, category.ResolutionHours, working, zone, off, holidays);
        if (responseDue is null || resolutionDue is null)
        {
            return PeopleResult.Invalid(HoursInvalid);
        }

        var suggested = await SuggestedAsync(requester, subject, cancellationToken).ConfigureAwait(false);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        HelpdeskTicket? ticket = null;
        ClientActionReceipt? receipt = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
            ticket = new HelpdeskTicket
            {
                Id = Guid.CreateVersion7(now), CompanyId = requester.CompanyId,
                TicketNo = await numbers.AssignAsync(new NumberRequest(HelpdeskNames.NumberType, requester.CompanyId, null, today), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false),
                CategoryId = category.Id, QueueId = queueId, RequesterEmploymentId = requester.Id, RequesterUserId = requesterUser, Subject = subject, Priority = priority, Channel = channel,
                OpenedAt = now, ResponseDueAt = responseDue.Value, ResolutionDueAt = resolutionDue.Value, Status = HelpdeskCodes.Open,
                KbSuggested = JsonSerializer.SerializeToDocument(suggested.Select(s => ((dynamic)s).code as string).ToList()), KbDeflected = false,
                CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
            };
            db.Add(ticket);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // the message's foreign key needs the ticket saved first
            db.Add(Message(ticket, onBehalf ? "agent" : "requester", body, null, now, enc));
            HelpdeskEvents.Notify(db, HelpdeskNames.NewEvent, ticket, await HelpdeskEvents.AgentsAsync(db, queueId, cancellationToken).ConfigureAwait(false), now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            // S1.71a (R-1661): a phone's command records its receipt with the ticket.
            receipt = currentAction.IsPresent
                ? await actions.RecordAsync(tx.GetDbTransaction(), new ClientActionResult(ClientActionOutcome.Accepted, 201, ticket.Id.ToString("D")), cancellationToken).ConfigureAwait(false)
                : null;
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
        var made = new { ticket!.Id, ticket.TicketNo, ticket.ResponseDueAt, ticket.ResolutionDueAt, suggested };
        if (receipt is null)
        {
            return Created(made);
        }

        var answer = JsonSerializer.SerializeToNode(receipt, JsonSerializerOptions.Web)!.AsObject();
        answer["request"] = JsonSerializer.SerializeToNode(made, JsonSerializerOptions.Web);
        return Created(answer);
    }

    /// <summary>The queue of a new ticket: the first routing rule of the category the requester meets, else the category's queue (finding: S1.23 attribute rules to queues).</summary>
    private async Task<Guid> RouteAsync(HelpdeskCategory category, Employment requester, DateOnly today, CancellationToken ct)
    {
        foreach (var entry in category.Routing.RootElement.EnumerateArray())
        {
            if (!await HelpdeskAudience.MeetsAsync(db, org, requester.Id, entry.GetProperty("rule"), today, ct).ConfigureAwait(false))
            {
                continue;
            }

            var code = entry.GetProperty("queueCode").GetString();
            var queue = await db.Set<HelpdeskQueue>().AsNoTracking().FirstOrDefaultAsync(q => q.CompanyId == category.CompanyId && q.Code == code && q.Status == "active", ct).ConfigureAwait(false);
            if (queue is not null)
            {
                return queue.Id;
            }
        }

        return category.QueueId;
    }

    private HelpdeskMessage Message(HelpdeskTicket t, string kind, string body, string? canned, DateTimeOffset now, IFieldEncryptor enc) => new()
    {
        Id = Guid.CreateVersion7(now), CompanyId = t.CompanyId, TicketId = t.Id, Kind = kind, AuthorUserId = actor.UserId, CapturedAt = now,
        Body = CaseSeal.Seal(enc, body, HelpdeskNames.MessagePurpose), CannedCode = canned, CreatedAt = now, CreatedBy = actor.UserId,
    };

    public async Task<PeopleResult> MineAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(HelpdeskPermissions.ReadOwn, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await db.Set<HelpdeskTicket>().AsNoTracking().Where(t => t.RequesterUserId == actor.UserId).OrderByDescending(t => t.OpenedAt).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(t => View(t, requester: true)).ToList());
    }

    private object View(HelpdeskTicket t, bool requester) => new
    {
        t.Id, t.TicketNo, t.Status, t.Priority, t.Subject, t.CategoryId, t.Channel, t.OpenedAt, t.ResponseDueAt, t.ResolutionDueAt, t.FirstResponseAt, t.ResolvedAt, t.ClosedAt,
        t.MergedIntoId, t.RowVersion,
        QueueId = requester ? (Guid?)null : t.QueueId,
        AssigneeUserId = requester ? null : t.AssigneeUserId,
        ResponseMissed = HelpdeskSla.Missed(t.ResponseDueAt, t.FirstResponseAt, clock.UtcNow),
        ResolutionMissed = HelpdeskSla.Missed(t.ResolutionDueAt, t.ResolvedAt, clock.UtcNow),
    };

    // ================================================================== reading one ticket

    private async Task<(HelpdeskTicket Ticket, bool Agent, bool Requester)?> ReadableAsync(Guid id, CancellationToken ct, bool track = false)
    {
        var query = track ? db.Set<HelpdeskTicket>() : db.Set<HelpdeskTicket>().AsNoTracking();
        var t = await query.FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
        if (t is null)
        {
            return null;
        }

        var agent = await IsAgentOfAsync(t.QueueId, ct).ConfigureAwait(false);
        var requester = await IsRequesterAsync(t, ct).ConfigureAwait(false);
        return agent || requester ? (t, agent, requester) : null;
    }

    /// <summary>The caller asked for this themselves, through whichever of their users: on their own request everybody is the requester, whatever their work on the helpdesk is (R-3479).</summary>
    private async Task<bool> IsRequesterAsync(HelpdeskTicket t, CancellationToken ct) =>
        t.RequesterUserId == actor.UserId
        || await (from own in db.Set<Employment>() join asked in db.Set<Employment>() on own.PersonId equals asked.PersonId where asked.Id == t.RequesterEmploymentId && own.UserRef == actor.UserId select own.Id)
            .AnyAsync(ct).ConfigureAwait(false);

    /// <summary>Whether somebody else than the requester has added a file to the ticket (R-3755).</summary>
    internal async Task<bool> FilesOfOthersAsync(Guid id, Erp.Kernel.Contracts.Documents.IRecordFiles files, CancellationToken ct)
    {
        var requester = await db.Set<HelpdeskTicket>().AsNoTracking().Where(t => t.Id == id).Select(t => new { t.RequesterUserId }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return requester is not null && await files.AddedByOthersAsync(HelpdeskNames.TicketFiles, id, requester.RequesterUserId, ct).ConfigureAwait(false);
    }

    /// <summary>What the signed-in person may do with a ticket's files: the same people as the ticket itself (G14).</summary>
    internal async Task<Erp.Kernel.Contracts.Documents.AttachmentOwnerAccess?> FileAccessAsync(Guid id, CancellationToken ct)
    {
        var company = await db.Set<HelpdeskTicket>().AsNoTracking().Where(t => t.Id == id).Select(t => (Guid?)t.CompanyId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (company is not { } of)
        {
            return null;
        }

        if (await ReadableAsync(id, ct).ConfigureAwait(false) is not { } r)
        {
            return new(of, false, false, false);
        }

        return new(of, true, r.Ticket.Status is not (HelpdeskCodes.Closed or HelpdeskCodes.Merged), true);
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await ReadableAsync(id, cancellationToken).ConfigureAwait(false) is not { } r)
        {
            return PeopleResult.NotFound;
        }

        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var agentView = r.Agent && !r.Requester; // internal notes are for the others who work on the request
        var messages = await db.Set<HelpdeskMessage>().AsNoTracking().Where(m => m.TicketId == id && (agentView || m.Kind != "internal")).OrderBy(m => m.CapturedAt).ThenBy(m => m.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var rating = await db.Set<HelpdeskRating>().AsNoTracking().FirstOrDefaultAsync(x => x.TicketId == id, cancellationToken).ConfigureAwait(false);
        var links = agentView ? await db.Set<HelpdeskTicketLink>().AsNoTracking().Where(l => l.TicketId == id || l.LinkedTicketId == id).ToListAsync(cancellationToken).ConfigureAwait(false) : [];
        return Done(new
        {
            Ticket = View(r.Ticket, requester: !agentView), InternalNotes = agentView,
            Messages = messages.Select(m => new { m.Id, m.Kind, m.AuthorUserId, m.CapturedAt, Body = CaseSeal.Open(enc, m.Body, HelpdeskNames.MessagePurpose), m.CannedCode }).ToList(),
            Rating = rating is null ? null : new { rating.Score, rating.RatedAt },
            Links = links.Select(l => l.TicketId == id ? l.LinkedTicketId : l.TicketId).ToList(),
            Kb = r.Ticket.KbSuggested.RootElement.Clone(),
        });
    }

    // ================================================================== writing on a ticket

    public async Task<PeopleResult> ReplyAsync(Guid id, TicketMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (await ReadableAsync(id, cancellationToken, track: true).ConfigureAwait(false) is not { } r)
        {
            return PeopleResult.NotFound;
        }

        var text = message.Body?.Trim();
        if (text is not { Length: > 0 and <= MaxText })
        {
            return PeopleResult.Invalid(BodyInvalid);
        }

        var t = r.Ticket;
        if (t.Status is HelpdeskCodes.Closed or HelpdeskCodes.Merged)
        {
            return PeopleResult.Conflict(TicketClosed);
        }

        var internalNote = message.Internal == true;
        var asAgent = r.Agent && !r.Requester; // an agent writing on their own ticket is the requester: never a first response, never an internal note
        if (internalNote && !asAgent)
        {
            return PeopleResult.Forbidden();
        }

        var kind = internalNote ? "internal" : asAgent ? "agent" : "requester";

        var now = Now();
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        string? canned = message.CannedCode;
        if (canned is not null && !await db.Set<HelpdeskCanned>().AsNoTracking().AnyAsync(c => c.CompanyId == t.CompanyId && c.Code == canned && c.Status == "active", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Invalid(CannedInvalid);
        }

        db.Add(Message(t, kind, text, canned, now, enc));
        switch (kind)
        {
            case "agent":
                t.FirstResponseAt ??= now;
                if (t.Status == HelpdeskCodes.Open)
                {
                    t.Status = HelpdeskCodes.PendingRequester;
                }

                HelpdeskEvents.Notify(db, HelpdeskNames.UpdatedEvent, t, [t.RequesterUserId], now, actor.UserId);
                break;
            case "requester":
                if (t.Status is HelpdeskCodes.PendingRequester or HelpdeskCodes.Resolved)
                {
                    t.Status = HelpdeskCodes.Open;
                    t.ResolvedAt = null;
                }

                var told = await HelpdeskEvents.AgentsAsync(db, t.QueueId, cancellationToken).ConfigureAwait(false);
                if (t.AssigneeUserId is { } assignee)
                {
                    told.Add(assignee);
                }

                HelpdeskEvents.Notify(db, HelpdeskNames.RequesterEvent, t, told, now, actor.UserId);
                break;
        }

        EmploymentApplier.Bump(t, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { t.Id, t.Status });
    }

    public async Task<PeopleResult> RateAsync(Guid id, TicketRating rating, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rating);
        var t = await db.Set<HelpdeskTicket>().FirstOrDefaultAsync(x => x.Id == id && x.RequesterUserId == actor.UserId, cancellationToken).ConfigureAwait(false);
        if (t is null)
        {
            return PeopleResult.NotFound;
        }

        if (t.Status is not (HelpdeskCodes.Resolved or HelpdeskCodes.Closed))
        {
            return PeopleResult.Conflict(NotResolved);
        }

        if (rating.Score is not (>= 1 and <= 5) || rating.Comment?.Length > 2000)
        {
            return PeopleResult.Invalid(ScoreInvalid);
        }

        if (await db.Set<HelpdeskRating>().AnyAsync(x => x.TicketId == id, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(AlreadyRated);
        }

        var now = Now();
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        db.Add(new HelpdeskRating
        {
            Id = Guid.CreateVersion7(now), CompanyId = t.CompanyId, TicketId = id, Score = rating.Score.Value,
            Comment = string.IsNullOrWhiteSpace(rating.Comment) ? null : CaseSeal.Seal(enc, rating.Comment.Trim(), HelpdeskNames.RatingPurpose), RatedAt = now, CreatedAt = now, CreatedBy = actor.UserId,
        });
        if (t.Status == HelpdeskCodes.Resolved)
        {
            t.Status = HelpdeskCodes.Closed; // the satisfaction answer closes a resolved ticket (R-1452)
            t.ClosedAt = now;
            EmploymentApplier.Bump(t, now, actor.UserId);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { id, rating.Score });
    }

    // ================================================================== the agents

    public async Task<PeopleResult> QueueTicketsAsync(Guid? queueId, string? status, int page, int pageSize, CancellationToken cancellationToken)
    {
        if (!await IsManagerAsync(cancellationToken).ConfigureAwait(false) && !await permissions.HasPermissionAsync(HelpdeskPermissions.Agent, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // Every ticket of the companies whose helpdesk the caller manages, and those of the queues the caller works as an agent of the queue's company.
        var queues = await db.Set<HelpdeskQueue>().AsNoTracking().Select(x => new { x.Id, x.CompanyId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var managed = await CompaniesAsync(queues.Select(x => x.CompanyId), cancellationToken, HelpdeskPermissions.Manage).ConfigureAwait(false);
        var agentIn = await CompaniesAsync(queues.Select(x => x.CompanyId), cancellationToken, HelpdeskPermissions.Agent).ConfigureAwait(false);
        var member = await db.Set<HelpdeskQueueMember>().AsNoTracking().Where(m => m.UserId == actor.UserId && m.RemovedAt == null).Select(m => m.QueueId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var worked = queues.Where(x => managed.Contains(x.CompanyId) || (agentIn.Contains(x.CompanyId) && member.Contains(x.Id))).Select(x => x.Id).ToList();
        var query = db.Set<HelpdeskTicket>().AsNoTracking().Where(t => worked.Contains(t.QueueId));
        if (queueId is { } q)
        {
            query = query.Where(t => t.QueueId == q);
        }

        query = status is null or "live" ? query.Where(t => t.Status == HelpdeskCodes.Open || t.Status == HelpdeskCodes.PendingRequester) : query.Where(t => t.Status == status);
        var size = Math.Clamp(pageSize, 1, 200);
        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderBy(t => t.ResolutionDueAt).ThenBy(t => t.Id).Skip((Math.Max(page, 1) - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(new { total, items = rows.Select(t => View(t, requester: t.RequesterUserId == actor.UserId)).ToList() });
    }

    public async Task<PeopleResult> AssignAsync(Guid id, Guid? userId, CancellationToken cancellationToken)
    {
        if (await ReadableAsync(id, cancellationToken, track: true).ConfigureAwait(false) is not { Agent: true } r)
        {
            return PeopleResult.NotFound;
        }

        var t = r.Ticket;
        var target = userId ?? actor.UserId;
        if (t.Status is HelpdeskCodes.Closed or HelpdeskCodes.Merged)
        {
            return PeopleResult.Conflict(TicketClosed);
        }

        if (!await db.Set<HelpdeskQueueMember>().AsNoTracking().AnyAsync(m => m.QueueId == t.QueueId && m.UserId == target && m.RemovedAt == null, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Invalid(AssigneeInvalid);
        }

        t.AssigneeUserId = target;
        EmploymentApplier.Bump(t, Now(), actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(new { t.Id, t.AssigneeUserId });
    }

    public async Task<PeopleResult> MoveAsync(Guid id, TicketStatusChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadableAsync(id, cancellationToken, track: true).ConfigureAwait(false) is not { Agent: true } r)
        {
            return PeopleResult.NotFound;
        }

        var t = r.Ticket;
        if (change.Status is null || change.Status == HelpdeskCodes.Merged || !HelpdeskTransitions.Allowed(t.Status, change.Status))
        {
            return PeopleResult.Conflict(MoveInvalid);
        }

        var now = Now();
        t.Status = change.Status;
        if (change.Status == HelpdeskCodes.Resolved)
        {
            t.ResolvedAt = now;
        }
        else if (change.Status == HelpdeskCodes.Closed)
        {
            t.ClosedAt = now;
        }
        else if (change.Status == HelpdeskCodes.Open)
        {
            t.ResolvedAt = null;
        }

        EmploymentApplier.Bump(t, now, actor.UserId);
        HelpdeskEvents.Notify(db, HelpdeskNames.UpdatedEvent, t, [t.RequesterUserId], now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(new { t.Id, t.Status });
    }

    public async Task<PeopleResult> MergeAsync(Guid id, Guid intoId, CancellationToken cancellationToken)
    {
        if (id == intoId || await ReadableAsync(id, cancellationToken, track: true).ConfigureAwait(false) is not { Agent: true } r)
        {
            return id == intoId ? PeopleResult.Conflict(MergeInvalid) : PeopleResult.NotFound;
        }

        var target = await ReadableAsync(intoId, cancellationToken).ConfigureAwait(false);
        if (target is not { Agent: true })
        {
            return PeopleResult.NotFound;
        }

        var t = r.Ticket;
        if (t.CompanyId != target.Value.Ticket.CompanyId || !HelpdeskCodes.IsLive(target.Value.Ticket.Status) || !HelpdeskTransitions.Allowed(t.Status, HelpdeskCodes.Merged))
        {
            return PeopleResult.Conflict(MergeInvalid);
        }

        var now = Now();
        t.Status = HelpdeskCodes.Merged;
        t.MergedIntoId = intoId;
        EmploymentApplier.Bump(t, now, actor.UserId);
        HelpdeskEvents.Notify(db, HelpdeskNames.UpdatedEvent, t, [t.RequesterUserId], now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(new { t.Id, t.Status, t.MergedIntoId });
    }

    public async Task<PeopleResult> LinkAsync(Guid id, Guid linkedId, CancellationToken cancellationToken)
    {
        if (id == linkedId)
        {
            return PeopleResult.Conflict(MergeInvalid);
        }

        if (await ReadableAsync(id, cancellationToken).ConfigureAwait(false) is not { Agent: true } a || await ReadableAsync(linkedId, cancellationToken).ConfigureAwait(false) is not { Agent: true } b)
        {
            return PeopleResult.NotFound;
        }

        if (a.Ticket.CompanyId != b.Ticket.CompanyId)
        {
            return PeopleResult.Conflict(MergeInvalid);
        }

        if (await db.Set<HelpdeskTicketLink>().AnyAsync(l => (l.TicketId == id && l.LinkedTicketId == linkedId) || (l.TicketId == linkedId && l.LinkedTicketId == id), cancellationToken).ConfigureAwait(false))
        {
            return Done(new { id, linkedId });
        }

        var now = Now();
        db.Add(new HelpdeskTicketLink { Id = Guid.CreateVersion7(now), CompanyId = a.Ticket.CompanyId, TicketId = id, LinkedTicketId = linkedId, MadeBy = actor.UserId, MadeAt = now, CreatedAt = now, CreatedBy = actor.UserId });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { id, linkedId });
    }

    // ================================================================== reports

    public async Task<PeopleResult> ReportAsync(Guid? companyId, DateOnly? firstDay, DateOnly? lastDay, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(HelpdeskPermissions.Reports, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var company = await CompanyAsync(companyId, cancellationToken).ConfigureAwait(false);
        if (company is not { } of || !await MayInAsync(of, cancellationToken, HelpdeskPermissions.Reports).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = clock.UtcNow;
        var start = firstDay is { } f ? new DateTimeOffset(f.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : DateTimeOffset.MinValue;
        var end = lastDay is { } tt ? new DateTimeOffset(tt.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : DateTimeOffset.MaxValue;
        var q = db.Set<HelpdeskTicket>().AsNoTracking().Where(t => t.CompanyId == company && t.OpenedAt >= start && t.OpenedAt < end);
        var total = await q.CountAsync(cancellationToken).ConfigureAwait(false);
        var byStatus = await q.GroupBy(t => t.Status).Select(g => new { Key = g.Key, Count = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var byCategory = await q.GroupBy(t => t.CategoryId).Select(g => new { Key = g.Key, Count = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var live = q.Where(t => t.Status == HelpdeskCodes.Open || t.Status == HelpdeskCodes.PendingRequester);
        var openedTimes = await live.Select(t => t.OpenedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ageing = openedTimes.GroupBy(o => HelpdeskFigures.Band(HelpdeskFigures.AgeDays(o, now))).ToDictionary(g => g.Key, g => g.Count());

        // Hit rate of the first answer: tickets answered, or whose answer is overdue; hit = answered in time. Same for resolution.
        var responseDone = await q.CountAsync(t => t.FirstResponseAt != null || t.ResponseDueAt < now, cancellationToken).ConfigureAwait(false);
        var responseHit = await q.CountAsync(t => t.FirstResponseAt != null && t.FirstResponseAt <= t.ResponseDueAt, cancellationToken).ConfigureAwait(false);
        var resolutionDone = await q.CountAsync(t => t.ResolvedAt != null || t.ResolutionDueAt < now, cancellationToken).ConfigureAwait(false);
        var resolutionHit = await q.CountAsync(t => t.ResolvedAt != null && t.ResolvedAt <= t.ResolutionDueAt, cancellationToken).ConfigureAwait(false);
        var ratings = await (from r in db.Set<HelpdeskRating>().AsNoTracking() join t in q on r.TicketId equals t.Id select r.Score).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(new
        {
            Total = total,
            ByStatus = byStatus.ToDictionary(x => x.Key, x => x.Count),
            ByCategory = byCategory.ToDictionary(x => x.Key.ToString("D"), x => x.Count),
            Ageing = AgeBands.ToDictionary(b => b, b => ageing.GetValueOrDefault(b)),
            ResponseHitRate = HelpdeskFigures.Rate(responseHit, responseDone),
            ResolutionHitRate = HelpdeskFigures.Rate(resolutionHit, resolutionDone),
            Satisfaction = new { Count = ratings.Count, Average = HelpdeskFigures.Average(ratings.Sum(), ratings.Count) },
        });
    }
}
