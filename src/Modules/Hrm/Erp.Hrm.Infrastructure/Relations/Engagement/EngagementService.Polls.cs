using Erp.Hrm.Application.Generated;
using Erp.BuildingBlocks.Application.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Engagement;

internal sealed partial class EngagementService
{
    private static readonly Regex CodePattern = new("^[a-z0-9_]{1,40}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static List<(string Code, string Text)>? Choices(IReadOnlyList<ChoiceWrite>? options)
    {
        if (options is null || options.Count is < 2 or > EngagementRules.MaxOptions)
        {
            return null;
        }

        var list = new List<(string, string)>();
        foreach (var o in options)
        {
            var code = o.Code?.Trim();
            var text = Clean(o.Text, 200);
            if (code is null || !CodePattern.IsMatch(code) || text is null || list.Any(x => x.Item1 == code))
            {
                return null;
            }

            list.Add((code, text));
        }

        return list;
    }

    private static List<(string Code, string Text)> OptionsOf(JsonDocument options) =>
        [.. options.RootElement.EnumerateArray().Select(o => (o.GetProperty("code").GetString()!, o.GetProperty("text").GetString()!))];

    private static object Body(Poll p) => new
    {
        id = p.Id, companyId = p.CompanyId, question = p.Question, status = p.Status, multiple = p.Multiple, anonymous = p.Anonymous, closesOn = p.ClosesOn, openedAt = p.OpenedAt,
        options = OptionsOf(p.Options).Select(o => new { code = o.Code, text = o.Text }), audienceRule = p.AudienceRule.RootElement.Clone(), rowVersion = p.RowVersion,
    };

    public async Task<PeopleResult> PollsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.PollsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await CompanyAsync(companyId, cancellationToken).ConfigureAwait(false) is not { } company)
        {
            return Done(Array.Empty<object>()); // a company that is not the caller's answers like one with nothing in it
        }

        var rows = await (await InScopeAsync(db.Set<Poll>().AsNoTracking(), PollAccess.Scope, "manage", cancellationToken).ConfigureAwait(false)).Where(p => p.CompanyId == company).OrderByDescending(p => p.Id).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(Body));
    }

    public async Task<PeopleResult> CreatePollAsync(PollWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(EngagementPermissions.PollsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await CompanyAsync(write.CompanyId, cancellationToken).ConfigureAwait(false) is not { } company)
        {
            return PeopleResult.NotFound;
        }

        var (error, draft) = await CheckPollAsync(company, write, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return PeopleResult.Invalid(error);
        }

        var now = Now();
        var row = new Poll { Id = Guid.CreateVersion7(now), CompanyId = company, Status = "draft", RowVersion = 1, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId };
        draft!(row);
        if (!await AllowedAsync(row, PollAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(Body(row));
    }

    /// <summary>What a poll must hold, for a new one and a corrected draft: the error, or what writes it onto the row.</summary>
    private async Task<(string? Error, Action<Poll>? Write)> CheckPollAsync(Guid company, PollWrite write, CancellationToken ct)
    {
        var question = Clean(write.Question, 500);
        if (question is null)
        {
            return (TitleInvalid, null);
        }

        var options = Choices(write.Options);
        if (options is null)
        {
            return (OptionsInvalid, null);
        }

        var (rule, valid) = CheckRule(write.AudienceRule);
        var today = await TodayAsync(company, ct).ConfigureAwait(false);
        if (!valid)
        {
            return (AudienceInvalid, null);
        }

        if (write.ClosesOn is not { } closes || closes < today)
        {
            return (ScheduleInvalid, null);
        }

        return (null, row =>
        {
            row.Question = question;
            row.Multiple = write.Multiple ?? false;
            row.Anonymous = write.Anonymous ?? true;
            row.Options = JsonSerializer.SerializeToDocument(options.Select(o => new { code = o.Code, text = o.Text }));
            row.AudienceRule = JsonSerializer.SerializeToDocument(rule);
            row.ClosesOn = closes;
        });
    }

    public async Task<PeopleResult> UpdatePollAsync(Guid id, PollWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var (row, failure) = await DraftAsync<Poll>(id, EngagementPermissions.PollsManage, PollAccess.Scope, p => p.Status, p => p.RowVersion, write.RowVersion, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return failure!;
        }

        var (error, draft) = await CheckPollAsync(row.CompanyId, write, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return PeopleResult.Invalid(error);
        }

        draft!(row);
        EmploymentApplier.Bump(row, Now(), actor.UserId);
        return await SaveDraftAsync(Body(row), cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> DeletePollAsync(Guid id, long? rowVersion, CancellationToken cancellationToken)
    {
        var (row, failure) = await DraftAsync<Poll>(id, EngagementPermissions.PollsManage, PollAccess.Scope, p => p.Status, p => p.RowVersion, rowVersion, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return failure!;
        }

        db.Remove(row);
        return await SaveDraftAsync(new { id }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> OpenPollAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.PollsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Poll>().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await AllowedAsync(row, PollAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = Now();
        var today = await TodayAsync(row.CompanyId, cancellationToken).ConfigureAwait(false);
        if (row.Status != "draft")
        {
            return PeopleResult.Conflict(NotDraft);
        }

        if (row.ClosesOn < today)
        {
            return PeopleResult.Invalid(ScheduleInvalid);
        }

        row.Status = "open";
        row.OpenedAt = now;
        EmploymentApplier.Bump(row, now, actor.UserId);
        var meet = await EngagementSupport.AudienceAsync(db, org, row.CompanyId, row.AudienceRule.RootElement, today, cancellationToken).ConfigureAwait(false);
        var users = await EngagementSupport.UsersAsync(db, meet.Select(a => a.EmploymentId).ToList(), cancellationToken).ConfigureAwait(false);
        foreach (var user in users.Values.Where(u => u is not null))
        {
            EngagementSupport.Notify(db, EngagementNames.PollEvent, EngagementNames.PollAggregate, row.Id, row.CompanyId, "/polls/" + row.Id.ToString("D"), user!.Value, now, actor.UserId);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(Body(row));
    }

    public async Task<PeopleResult> ClosePollAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.PollsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Poll>().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await AllowedAsync(row, PollAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status == "open")
        {
            // one transaction from the row lock to the commit: an answer that arrives after the lock waits for it and is then refused, never left in the holds (second re-check S1)
            await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
            await EngagementClose.ClosePollAsync(db, row, Now(), actor.UserId, await keys.GetAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (row.Status != "closed")
        {
            return PeopleResult.Conflict(NotOpen);
        }

        return Done(Body(row));
    }

    public async Task<PeopleResult> PollResultsAsync(Guid id, string? by, CancellationToken cancellationToken)
    {
        _ = by; // a vote holds no segment: a poll's result is never split (R-1552)
        if (!await MayAsync(EngagementPermissions.PollsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var poll = await db.Set<Poll>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
        if (poll is null || !await AllowedAsync(poll, PollAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (poll.Anonymous && poll.Status != "closed")
        {
            return PeopleResult.Conflict(NotClosed); // an open result that moves would show how the next person voted (R-1552)
        }

        var votes = await db.Set<PollVote>().AsNoTracking().Where(v => v.PollId == id).Select(v => v.Choices).ToListAsync(cancellationToken).ConfigureAwait(false);
        var min = await MinGroupAsync(cancellationToken).ConfigureAwait(false);
        var total = votes.Count;
        await accessLog.RecordAsync("hrm.polls", id, ["results"], "view", total, cancellationToken).ConfigureAwait(false);
        var reach = (await EngagementSupport.AudienceAsync(db, org, poll.CompanyId, poll.AudienceRule.RootElement, await TodayAsync(poll.CompanyId, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false)).Count;
        if (poll.Anonymous && total < EngagementRules.OverallFloor(min))
        {
            return Done(new { pollId = id, anonymous = true, shown = false, reason = "below_minimum_group", asked = reach, responses = (int?)null, responseRate = (string?)null, options = Array.Empty<object>() });
        }

        var counts = votes.SelectMany(v => v.RootElement.EnumerateArray().Select(c => c.GetString() ?? string.Empty)).GroupBy(c => c, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return Done(new
        {
            pollId = id,
            anonymous = poll.Anonymous,
            shown = true,
            reason = (string?)null,
            asked = reach,
            responses = (int?)total,
            responseRate = (string?)EngagementRules.Percent(total, reach),
            options = OptionsOf(poll.Options).Select(o => new { code = o.Code, text = o.Text, count = counts.GetValueOrDefault(o.Code), percent = EngagementRules.Percent(counts.GetValueOrDefault(o.Code), total) }),
        });
    }

    public async Task<PeopleResult> MyPollsAsync(CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.PollsVote, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnEmploymentAsync(cancellationToken).ConfigureAwait(false);
        if (own is null)
        {
            return Done(Array.Empty<object>());
        }

        var today = await TodayAsync(own.CompanyId, cancellationToken).ConfigureAwait(false);
        var open = await db.Set<Poll>().AsNoTracking().Where(p => p.CompanyId == own.CompanyId && p.Status == "open" && p.ClosesOn >= today).OrderBy(p => p.ClosesOn).Take(50).ToListAsync(cancellationToken).ConfigureAwait(false);
        var voted = (await db.Set<PollReceipt>().AsNoTracking().Where(r => r.EmploymentId == own.Id).Select(r => r.PollId).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var list = new List<object>();
        foreach (var p in open)
        {
            if (await Helpdesk.HelpdeskAudience.MeetsAsync(db, org, own.Id, p.AudienceRule.RootElement, today, cancellationToken).ConfigureAwait(false))
            {
                list.Add(new { poll = Body(p), voted = voted.Contains(p.Id) });
            }
        }

        return Done(list);
    }

    public async Task<PeopleResult> VoteAsync(Guid id, PollVoteWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(EngagementPermissions.PollsVote, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnEmploymentAsync(cancellationToken).ConfigureAwait(false);
        if (own is null)
        {
            return PeopleResult.Invalid(EmploymentRequired);
        }

        var poll = await db.Set<Poll>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == id && p.CompanyId == own.CompanyId, cancellationToken).ConfigureAwait(false);
        var today = await TodayAsync(own.CompanyId, cancellationToken).ConfigureAwait(false);
        if (poll is null || !await Helpdesk.HelpdeskAudience.MeetsAsync(db, org, own.Id, poll.AudienceRule.RootElement, today, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound; // a poll that does not ask the caller answers like one that does not exist
        }

        if (poll.Status != "open" || poll.ClosesOn < today)
        {
            return PeopleResult.Conflict(NotOpen);
        }

        var codes = OptionsOf(poll.Options).Select(o => o.Code).ToHashSet(StringComparer.Ordinal);
        var chosen = write.Choices?.Select(c => c?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).ToList() ?? [];
        if (chosen.Count == 0 || chosen.Any(c => !codes.Contains(c)) || (!poll.Multiple && chosen.Count != 1))
        {
            return PeopleResult.Invalid(ChoiceInvalid);
        }

        var now = Now();
        var stamp = EngagementRules.DayStamp(now);
        var system = PublicRequestActor.SystemUserId;
        await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
        if (!await EngagementClose.LockOpenForAnswerAsync(db, "polls", id, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(NotOpen); // closed while this vote was being made (R2)
        }

        db.Add(new PollReceipt { Id = Guid.CreateVersion7(stamp), CompanyId = own.CompanyId, PollId = id, EmploymentId = own.Id, VotedOn = today, CreatedAt = stamp, CreatedBy = poll.Anonymous ? system : actor.UserId });
        if (poll.Anonymous)
        {
            // an anonymous vote waits in the holding table until the poll closes (R-1566): a random id, the day only, the system as author, no voter
            db.Add(new PollHold { Id = Guid.NewGuid(), CompanyId = own.CompanyId, PollId = id, Choices = HoldSeal.Seal(await keys.GetAsync(cancellationToken).ConfigureAwait(false), JsonSerializer.Serialize(chosen), HoldSeal.ChoicesBound(codes), EngagementNames.PollHoldChoicesPurpose), VotedOn = poll.ClosesOn, RowVersion = 1, CreatedAt = HoldSeal.ConstantStamp(poll.ClosesOn), CreatedBy = system, UpdatedAt = HoldSeal.ConstantStamp(poll.ClosesOn), UpdatedBy = system });
        }
        else
        {
            db.Add(new PollVote { Id = Guid.CreateVersion7(now), CompanyId = own.CompanyId, PollId = id, Choices = JsonSerializer.SerializeToDocument(chosen), VoterEmploymentId = own.Id, VotedOn = today, CreatedAt = now, CreatedBy = actor.UserId });
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            return PeopleResult.Conflict(AlreadyAnswered);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return Done(new { pollId = id, voted = true });
    }
}
