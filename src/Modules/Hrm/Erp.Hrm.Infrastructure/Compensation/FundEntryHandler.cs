using System.Data.Common;
using System.Globalization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Kernel.Contracts.Access;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>An account that had money on the day of an allocation and is closed now, so it gets no profit (R-2650): who, and on what balance.</summary>
internal sealed record FundLeftOut(Guid AccountId, Guid EmploymentId, string EmployeeNo, string Name, string? NameLocal, decimal Balance, string CurrencyCode);

/// <summary>
/// The profit shares of a scheme's accounts on a date (pure rule over the balances); shared by the request (narrowed by the asker's data scope) and the approval (every account). An account closed since, because its
/// person moved to another company or was paid out, takes no entry any more: it is left out and named, and never stops the profit of the others (R-2650).
/// </summary>
internal static class FundProfit
{
    public static async Task<((IReadOnlyList<FundProfitShare> Shares, string? Problem) Result, int Accounts, IReadOnlyList<FundLeftOut> LeftOut)> SharesAsync(
        HrmDbContext db, Guid company, string scheme, decimal rate, DateOnly date, Func<IQueryable<ProvidentFundAccount>, Task<IQueryable<ProvidentFundAccount>>>? narrow, CancellationToken ct)
    {
        var query = db.Set<ProvidentFundAccount>().AsNoTracking().Where(a => a.CompanyId == company && a.SchemeCode == scheme && a.OpenedOn <= date && (a.ClosedOn == null || a.ClosedOn >= date));
        if (narrow is not null)
        {
            query = await narrow(query).ConfigureAwait(false);
        }

        var accounts = await query.OrderBy(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
        var ids = accounts.Select(a => a.Id).ToList();
        var sums = await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => ids.Contains(t.AccountId) && t.EntryDate <= date).GroupBy(t => t.AccountId)
            .Select(g => new { Id = g.Key, Sum = g.Sum(t => t.Amount) }).ToDictionaryAsync(x => x.Id, x => x.Sum, ct).ConfigureAwait(false);
        var open = accounts.Where(a => a.Status == "active").ToList();
        var closed = accounts.Where(a => a.Status != "active" && sums.GetValueOrDefault(a.Id) > 0m).ToDictionary(a => a.EmploymentId);
        var people = closed.Count == 0 ? [] : await (from e in db.Set<Employment>().AsNoTracking()
                                                     join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                                                     where closed.Keys.Contains(e.Id)
                                                     orderby e.EmployeeNo
                                                     select new { e.Id, e.EmployeeNo, Person = p }).ToListAsync(ct).ConfigureAwait(false);
        return (FundRules.Allocate(rate, open.Select(a => new FundBalanceView(a.Id, a.EmploymentId, sums.GetValueOrDefault(a.Id)))), open.Count,
            [.. people.Select(p => new FundLeftOut(closed[p.Id].Id, p.Id, p.EmployeeNo, People.PersonService.DisplayName(p.Person), p.Person.NameLocal, sums[closed[p.Id].Id], closed[p.Id].CurrencyCode.Trim()))]);
    }
}

/// <summary>
/// Applies a held fund entry when a second person approves it (slice S1.44b Build item 5, FR-HRM-CMP-04, FR-XM-32: the kernel refuses the requester; the account's holder never approves an entry of their own
/// account). The approver needs <c>hrm.provident_fund_ledger.approve</c>, the account inside their data scope and the salary class on the amount (they decide on money). Everything is checked again on the
/// approval's transaction, so a request that went stale (the balance moved, the account closed) is void and changes nothing. A profit allocation is worked out again from the balances of its date and must give the
/// total that was asked for.
/// </summary>
internal sealed class FundEntryHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor, IFieldAccess fields, IFieldEncryptorProvider keys) : IHeldChangeHandler
{
    public const string AllocationChanged = "errors.hrm.fund.allocation_changed";
    public const string ApproverCannotSee = "errors.hrm.fund.approver_cannot_see_amounts";

    public string Kind => FundEvents.EntryKind;

    public string ApprovePermission => FundPermissions.LedgerApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan)
        {
            return false;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var probe = new ProvidentFundAccount { CompanyId = plan.CompanyId, EmploymentId = Guid.Empty, CurrencyCode = string.Empty };
        if (plan.AccountId is { } id)
        {
            probe = await db.Set<ProvidentFundAccount>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false) ?? probe;
        }

        return await scope.AllowsActionAsync(probe, ProvidentFundAccountAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(transaction);
        if (await ReadAsync(change, ct).ConfigureAwait(false) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var source = new DbContextScopeSource(db);
        var now = clock.UtcNow;
        var by = actor.UserId;
        try
        {
            return plan.Mode == "profit"
                ? await ProfitAsync(db, source, plan, change, apply, now, by, ct).ConfigureAwait(false)
                : await EntryAsync(db, source, plan, change, apply, now, by, ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg)
        {
            return new HeldChangeProblem(Erp.Hrm.Infrastructure.People.PersonService.Refusal(pg).Error ?? "errors.data.invalid_request");
        }
    }

    private async Task<HeldChangeProblem?> SeesAmountsAsync(HrmDbContext db, DbContextScopeSource source, Guid company, CancellationToken ct)
    {
        var access = (await (await fields.PlanAsync(ProvidentFundLedgerAccess.Fields, ProvidentFundLedgerAccess.Scope, "read", source, ct).ConfigureAwait(false))
            .ResolveAsync([new ProvidentFundLedger { CompanyId = company }], source, ct).ConfigureAwait(false))[0];
        return access.Of("amount") < FieldAccessLevel.ReadOnly ? new HeldChangeProblem(ApproverCannotSee, Forbidden: true) : null;
    }

    private async Task<HeldChangeProblem?> EntryAsync(HrmDbContext db, DbContextScopeSource source, FundEntryPlan plan, HeldChange change, bool apply, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        if (plan.AccountId is not { } accountId)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        if (apply)
        {
            await FundLedger.LockAsync(db, accountId, ct).ConfigureAwait(false);
        }

        var account = await db.Set<ProvidentFundAccount>().FirstOrDefaultAsync(a => a.Id == accountId && a.CompanyId == plan.CompanyId, ct).ConfigureAwait(false);
        if (account is null || !await scope.AllowsAsync(account, ProvidentFundAccountAccess.Scope, "read", source, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem("errors.data.not_found");
        }

        if (await SeesAmountsAsync(db, source, account.CompanyId, ct).ConfigureAwait(false) is { } hidden)
        {
            return hidden;
        }

        if (await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == account.EmploymentId && e.UserRef == by, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(FundService.OwnAccount, Forbidden: true);
        }

        var balance = await FundLedger.BalanceOnAsync(db, account.Id, plan.Date, ct).ConfigureAwait(false);
        if (plan.Kind == FundRules.KindAdjustment)
        {
            if (balance + plan.Amount < 0m)
            {
                return new HeldChangeProblem(FundRules.ExceedsBalance);
            }
        }
        else if (FundRules.CheckWithdrawal(-plan.Amount, balance, account.Status == "active" || plan.Kind == "payout") is { } refusal)
        {
            return new HeldChangeProblem(refusal);
        }

        if (!apply)
        {
            return null;
        }

        db.Add(FundLedger.Entry(account, plan.Kind, plan.Amount, plan.Date < account.OpenedOn ? account.OpenedOn : plan.Date, FundEvents.WithdrawalSource, change.RequestId, plan.Reason, now, by));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    private async Task<HeldChangeProblem?> ProfitAsync(HrmDbContext db, DbContextScopeSource source, FundEntryPlan plan, HeldChange change, bool apply, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var probe = new ProvidentFundAccount { CompanyId = plan.CompanyId, EmploymentId = Guid.Empty, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(probe, ProvidentFundAccountAccess.Scope, "read", source, ct).ConfigureAwait(false) || plan.Scheme is null || plan.Rate is null)
        {
            return new HeldChangeProblem("errors.data.not_found");
        }

        if (await SeesAmountsAsync(db, source, plan.CompanyId, ct).ConfigureAwait(false) is { } hidden)
        {
            return hidden;
        }

        var ((shares, problem), _, _) = await FundProfit.SharesAsync(db, plan.CompanyId, plan.Scheme, plan.Rate.Value, plan.Date, null, ct).ConfigureAwait(false);
        if (problem is not null)
        {
            return new HeldChangeProblem(problem);
        }

        if (shares.Count == 0 || shares.Sum(s => s.Amount) != plan.Amount)
        {
            return new HeldChangeProblem(AllocationChanged); // the balances moved since the allocation was asked for: ask again
        }

        if (await db.Set<Employment>().AsNoTracking().AnyAsync(e => shares.Select(s => s.EmploymentId).Contains(e.Id) && e.UserRef == by, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(FundService.OwnAccount, Forbidden: true); // the approver would be paid by their own approval
        }

        if (!apply)
        {
            return null;
        }

        var reference = plan.Rate.Value.ToString("0.####", CultureInfo.InvariantCulture) + "% " + plan.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var share in shares)
        {
            await FundLedger.LockAsync(db, share.AccountId, ct).ConfigureAwait(false);
            var account = await db.Set<ProvidentFundAccount>().FirstAsync(a => a.Id == share.AccountId, ct).ConfigureAwait(false);
            db.Add(FundLedger.Entry(account, FundRules.KindProfit, share.Amount, plan.Date < account.OpenedOn ? account.OpenedOn : plan.Date, FundEvents.ProfitSource, change.RequestId, reference, now, by));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        Dictionary<string, string>? subject = null;
        string currency = string.Empty;
        if (plan.AccountId is { } id)
        {
            var who = await (from a in db.Set<ProvidentFundAccount>().AsNoTracking()
                             join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                             join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                             where a.Id == id
                             select new { a.SchemeCode, a.CurrencyCode, e.EmployeeNo, Person = p }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (who is not null)
            {
                currency = who.CurrencyCode;
                subject = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["en"] = $"{who.EmployeeNo} {Erp.Hrm.Infrastructure.People.PersonService.DisplayName(who.Person)} ({who.SchemeCode})",
                    ["ur"] = $"{who.EmployeeNo} {who.Person.NameLocal ?? Erp.Hrm.Infrastructure.People.PersonService.DisplayName(who.Person)} ({who.SchemeCode})",
                };
            }
        }

        var details = new List<HeldChangeDetail>
        {
            new("hrm.fund.entry.detail.kind", "key", Text: "hrm.fund.kind." + plan.Kind),
            new("hrm.fund.entry.detail.amount", "text", Text: plan.Amount.ToString("0.####", CultureInfo.InvariantCulture) + " " + currency),
            new("hrm.fund.entry.detail.date", "date", Date: plan.Date),
        };
        if (plan.Scheme is not null) { details.Add(new("hrm.fund.entry.detail.scheme", "text", Text: plan.Scheme)); }
        if (plan.Rate is { } rate) { details.Add(new("hrm.fund.entry.detail.rate", "text", Text: rate.ToString("0.####", CultureInfo.InvariantCulture) + "%")); }
        if (plan is { Mode: "profit", Scheme: { } scheme, Rate: { } percent })
        {
            var (_, _, leftOut) = await FundProfit.SharesAsync(db, plan.CompanyId, scheme, percent, plan.Date, null, cancellationToken).ConfigureAwait(false);
            if (leftOut.Count > 0)
            {
                details.Add(new("hrm.fund.entry.detail.left_out", "items", Items: [.. leftOut.Select(x => $"{x.EmployeeNo} {x.Name}: {x.Balance.ToString("0.####", CultureInfo.InvariantCulture)} {x.CurrencyCode}")]));
            }
        }

        if (!string.IsNullOrWhiteSpace(plan.Reason)) { details.Add(new("hrm.fund.entry.detail.reason", "text", Text: plan.Reason)); }
        return new HeldChangeDescription(subject, details);
    }

    private async Task<FundEntryPlan?> ReadAsync(HeldChange change, CancellationToken ct) =>
        PayHeldChanges.Open<FundEntryPlan>(await keys.GetAsync(ct).ConfigureAwait(false), change.Payload);
}
