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
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>An account that had money on the day of an allocation and is closed now, so it gets no profit (R-2650): who, and on what balance.</summary>
internal sealed record FundLeftOut(ProvidentFundAccount Account, string EmployeeNo, string Name, string? NameLocal, decimal Balance)
{
    public string CurrencyCode => Account.CurrencyCode.Trim();
}

/// <summary>
/// The profit shares of a scheme's accounts on a date (pure rule over the balances); shared by the request (narrowed by the asker's data scope) and the approval (every account). An account closed since, because its
/// person moved to another company or was paid out, takes no entry any more: it is left out and named, and never stops the profit of the others (R-2650).
/// </summary>
internal static class FundProfit
{
    /// <summary>One earlier sharing of a scheme's profit on a day: when it was approved, at which rate and for how many accounts.</summary>
    internal sealed record Shared(DateTimeOffset At, string? Rate, int Accounts)
    {
        public DateOnly On(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(At, zone).DateTime);
    }

    /// <summary>The sharings of the scheme's profit dated this day that stand in the ledger, the first one first (part G29, R-3935).</summary>
    public static async Task<IReadOnlyList<Shared>> EarlierAsync(HrmDbContext db, Guid company, string scheme, DateOnly date, CancellationToken ct) =>
        [.. (await (from t in db.Set<ProvidentFundLedger>().AsNoTracking()
                    join a in db.Set<ProvidentFundAccount>().AsNoTracking() on t.AccountId equals a.Id
                    where a.CompanyId == company && a.SchemeCode == scheme && t.Kind == FundRules.KindProfit && t.SourceType == FundEvents.ProfitSource && t.EntryDate == date
                    group t by t.SourceId into g
                    select new { At = g.Min(t => t.CreatedAt), Reference = g.Min(t => t.Reference), Accounts = g.Count() }).ToListAsync(ct).ConfigureAwait(false))
            .OrderBy(x => x.At).Select(x => new Shared(x.At, x.Reference?.Split(' ')[0], x.Accounts))];

    /// <summary>Sharings of one company's profit follow each other, when they are asked for and when they are approved: each sees the one before.</summary>
    public static Task LockAsync(HrmDbContext db, Guid company, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.pf.profit:" + company}, 0))", ct);

    public static async Task<((IReadOnlyList<FundProfitShare> Shares, string? Problem) Result, IReadOnlyList<ProvidentFundAccount> Accounts, IReadOnlyList<FundLeftOut> LeftOut)> SharesAsync(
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
        return (FundRules.Allocate(rate, open.Select(a => new FundBalanceView(a.Id, a.EmploymentId, sums.GetValueOrDefault(a.Id)))), open,
            [.. people.Select(p => new FundLeftOut(closed[p.Id], p.EmployeeNo, People.PersonService.DisplayName(p.Person), p.Person.NameLocal, sums[closed[p.Id].Id]))]);
    }
}

/// <summary>Whose fund amounts the signed-in person may read (S1.92, R-2656): judged by each person's account, because the ledger itself has only a company (S1.84b, R-2297).</summary>
internal static class FundAmounts
{
    public static readonly string[] Fields = ["amount"];

    public const string Resource = "hrm.provident_fund_ledger";

    /// <summary>The ones of <paramref name="accounts"/> whose amounts may be shown.</summary>
    public static async Task<HashSet<Guid>> ShownAsync(IFieldAccess fields, IReadOnlyList<ProvidentFundAccount> accounts, DbContextScopeSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(accounts);
        var plan = await fields.PlanAsync(ProvidentFundLedgerAccess.Fields, ProvidentFundAccountAccess.Scope, "read", source, ct).ConfigureAwait(false);
        var maps = await plan.ResolveAsync(accounts, source, ct).ConfigureAwait(false);
        return accounts.Where((_, i) => maps[i].Of("amount") >= FieldAccessLevel.ReadOnly).Select(a => a.Id).ToHashSet();
    }

    /// <summary>Whether a figure made of all the accounts may be shown: only when each of them may be, or the difference would give the hidden ones away. <paramref name="probe"/> answers when there is none.</summary>
    public static async Task<bool> AllShownAsync(IFieldAccess fields, IReadOnlyList<ProvidentFundAccount> accounts, ProvidentFundAccount probe, DbContextScopeSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        IReadOnlyList<ProvidentFundAccount> asked = accounts.Count == 0 ? [probe] : accounts;
        return (await ShownAsync(fields, asked, source, ct).ConfigureAwait(false)).Count == asked.Select(a => a.Id).Distinct().Count();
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
    public const string SharedSince = "errors.hrm.fund.shared_since";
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

        if (!await FundAmounts.AllShownAsync(fields, [account], account, source, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(ApproverCannotSee, Forbidden: true);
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

        var ((shares, problem), accounts, _) = await FundProfit.SharesAsync(db, plan.CompanyId, plan.Scheme, plan.Rate.Value, plan.Date, null, ct).ConfigureAwait(false);
        if (!await FundAmounts.AllShownAsync(fields, accounts, probe, source, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(ApproverCannotSee, Forbidden: true); // the total is everybody's: whoever decides on it may see each of them (S1.92, R-2656)
        }

        if (problem is not null)
        {
            return new HeldChangeProblem(problem);
        }

        if (apply)
        {
            await FundProfit.LockAsync(db, plan.CompanyId, ct).ConfigureAwait(false);
        }

        if ((await FundProfit.EarlierAsync(db, plan.CompanyId, plan.Scheme, plan.Date, ct).ConfigureAwait(false)).Count != plan.Earlier)
        {
            return new HeldChangeProblem(SharedSince); // R-3935: the day's profit was shared after this was asked for, so nobody said why it is shared again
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
        var source = new DbContextScopeSource(db);
        Dictionary<string, string>? subject = null;
        string currency = string.Empty;
        ProvidentFundAccount? of = null;
        IReadOnlyList<ProvidentFundAccount> accounts = [];
        IReadOnlyList<FundLeftOut> leftOut = [];
        IReadOnlyList<FundProfit.Shared> earlier = [];
        if (plan.AccountId is { } id)
        {
            var who = await (from a in db.Set<ProvidentFundAccount>().AsNoTracking()
                             join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                             join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                             where a.Id == id
                             select new { Account = a, e.EmployeeNo, Person = p }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (who is not null)
            {
                (of, accounts, currency) = (who.Account, [who.Account], who.Account.CurrencyCode);
                subject = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["en"] = $"{who.EmployeeNo} {Erp.Hrm.Infrastructure.People.PersonService.DisplayName(who.Person)} ({who.Account.SchemeCode})",
                    ["ur"] = $"{who.EmployeeNo} {who.Person.NameLocal ?? Erp.Hrm.Infrastructure.People.PersonService.DisplayName(who.Person)} ({who.Account.SchemeCode})",
                };
            }
        }
        else if (plan is { Mode: "profit", Scheme: { } scheme, Rate: { } percent })
        {
            (_, accounts, leftOut) = await FundProfit.SharesAsync(db, plan.CompanyId, scheme, percent, plan.Date, null, cancellationToken).ConfigureAwait(false);
            // While it waits: what stands beside it now. Once it is decided, its own entries stand there too, so what was known when it was asked for is not worked out again.
            earlier = change.Status is null or "pending" ? await FundProfit.EarlierAsync(db, plan.CompanyId, scheme, plan.Date, cancellationToken).ConfigureAwait(false) : [];
        }

        // An amount only for whoever may see it, person by person; the total of a profit only for whoever may see everybody in it (S1.92, R-2656).
        var probe = of ?? new ProvidentFundAccount { CompanyId = plan.CompanyId, EmploymentId = Guid.Empty, CurrencyCode = string.Empty };
        var amount = await FundAmounts.AllShownAsync(fields, accounts, probe, source, cancellationToken).ConfigureAwait(false);
        var balances = leftOut.Count == 0 ? [] : await FundAmounts.ShownAsync(fields, [.. leftOut.Select(x => x.Account)], source, cancellationToken).ConfigureAwait(false);
        var details = new List<HeldChangeDetail>
        {
            new("hrm.fund.entry.detail.kind", "key", Text: "hrm.fund.kind." + plan.Kind),
            amount ? new("hrm.fund.entry.detail.amount", "text", Text: plan.Amount.ToString("0.####", CultureInfo.InvariantCulture) + " " + currency)
                : new("hrm.fund.entry.detail.amount", "key", Text: PayHeldChanges.AmountHidden),
            new("hrm.fund.entry.detail.date", "date", Date: plan.Date),
        };
        if (plan.Scheme is not null) { details.Add(new("hrm.fund.entry.detail.scheme", "text", Text: plan.Scheme)); }
        if (plan.Rate is { } rate) { details.Add(new("hrm.fund.entry.detail.rate", "text", Text: rate.ToString("0.####", CultureInfo.InvariantCulture) + "%")); }
        if (earlier.Count > 0)
        {
            var zone = await ActivatorUtilities.CreateInstance<Employments.EmploymentApplier>(services, db).ZoneAsync(plan.CompanyId, cancellationToken).ConfigureAwait(false);
            details.Add(new("hrm.fund.entry.detail.earlier", "items", Items: [.. earlier.Select(x => $"{x.On(zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}: {x.Rate} ({x.Accounts})")]));
        }

        if (leftOut.Count > 0)
        {
            details.Add(new("hrm.fund.entry.detail.left_out", "items", Items:
                [.. leftOut.Select(x => $"{x.EmployeeNo} {x.Name}" + (balances.Contains(x.Account.Id) ? $": {x.Balance.ToString("0.####", CultureInfo.InvariantCulture)} {x.CurrencyCode}" : string.Empty))]));
        }

        if (!string.IsNullOrWhiteSpace(plan.Reason)) { details.Add(new("hrm.fund.entry.detail.reason", "text", Text: plan.Reason)); }
        var rows = (amount ? Math.Max(accounts.Count, 1) : 0) + balances.Count;
        return new HeldChangeDescription(subject, details, Shown: rows == 0 ? null : [new HeldChangeShown(FundAmounts.Resource, plan.AccountId ?? plan.CompanyId, FundAmounts.Fields, rows)]);
    }

    private async Task<FundEntryPlan?> ReadAsync(HeldChange change, CancellationToken ct) =>
        PayHeldChanges.Open<FundEntryPlan>(await keys.GetAsync(ct).ConfigureAwait(false), change.Payload);
}
