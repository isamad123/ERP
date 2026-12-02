using System.Globalization;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// The writes of the provident fund's ledger (slice S1.44b Build item 5; FR-HRM-CMP-04, FR-XM-05, FR-XM-06). The ledger only grows (the database refuses to change or delete an entry); an account's balance
/// is the sum of its entries and never goes below zero (database rule). Money is <c>numeric(19,4)</c>. D-43: no ledger of Finance, only these rows.
/// </summary>
internal static class FundLedger
{
    public const string PostedType = "hrm.pay_run";
    public const string ReversalType = "hrm.pay_run_reversal";

    public static async Task<decimal> BalanceAsync(HrmDbContext db, Guid accountId, CancellationToken ct) =>
        await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => t.AccountId == accountId).SumAsync(t => (decimal?)t.Amount, ct).ConfigureAwait(false) ?? 0m;

    public static async Task<decimal> BalanceOnAsync(HrmDbContext db, Guid accountId, DateOnly date, CancellationToken ct) =>
        await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => t.AccountId == accountId && t.EntryDate <= date).SumAsync(t => (decimal?)t.Amount, ct).ConfigureAwait(false) ?? 0m;

    /// <summary>Takes the account row for update, so two entries or two decisions on one account follow each other.</summary>
    public static Task LockAsync(HrmDbContext db, Guid accountId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.provident_fund_accounts where id = {accountId} for update", ct);

    public static ProvidentFundLedger Entry(ProvidentFundAccount account, string kind, decimal amount, DateOnly date, string? sourceType, Guid? sourceId, string? reference, DateTimeOffset now, Guid actor) => new()
    {
        Id = Guid.CreateVersion7(now), CompanyId = account.CompanyId, AccountId = account.Id, Kind = kind, Amount = amount, EntryDate = date,
        SourceType = sourceType, SourceId = sourceId, Reference = reference, CreatedAt = now, CreatedBy = actor,
    };

    /// <summary>The number of the next posting of a run: 1, then one more after every reversal (a reopened and locked again run posts a new set).</summary>
    public static async Task<int> NextPostingAsync(HrmDbContext db, Guid runId, CancellationToken ct)
    {
        var prefix = ReversalType + ":";
        var reversals = await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => t.SourceId == runId && t.SourceType!.StartsWith(prefix)).Select(t => t.SourceType!).Distinct().CountAsync(ct).ConfigureAwait(false);
        return reversals + 1;
    }
}

/// <summary>
/// Posts the provident fund when a pay run locks (slice S1.44b Build item 5; FR-HRM-CMP-04). For every employee the run's <c>provident_fund</c> contribution lines give, the account of the scheme (opened
/// on the first contribution, one per employment and scheme) gets an <c>employee_contribution</c> and an <c>employer_contribution</c> entry, dated the period's payment date, once per posting of the run
/// (the unique key of the ledger). A contribution of a closed account is not posted and counted as unplaced. Reopening a run takes its entries back with one adjustment per account; locking it again posts a
/// new set. S1.38's lock calls this in its own transaction; without one it opens its own.
/// </summary>
internal sealed class ProvidentFundPosting(HrmDbContext db, IContributionLines lines, IClock clock) : IProvidentFundPosting
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    public async Task<FundPostingResult> PostRunAsync(Guid payRunId, CancellationToken cancellationToken)
    {
        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == payRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The pay run does not exist.");
        if (!Final.Contains(run.Status))
        {
            throw new InvalidOperationException("errors.hrm.fund.run_not_locked");
        }

        return await InTransactionAsync(() => PostAsync(run, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> ReverseRunAsync(Guid payRunId, CancellationToken cancellationToken)
    {
        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == payRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The pay run does not exist.");
        return await InTransactionAsync(() => ReverseAsync(db, run.Id, clock.UtcNow, run.UpdatedBy, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            return await work().ConfigureAwait(false);
        }

        T result = default!;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            result = await work().ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return result;
    }

    private async Task<FundPostingResult> PostAsync(PayRun run, CancellationToken ct)
    {
        var shares = (await lines.ForRunAsync(run.Id, null, ct).ConfigureAwait(false)).Where(l => l.Purpose == "provident_fund" && l.Amount != 0m).ToList();
        if (shares.Count == 0)
        {
            return new FundPostingResult(0, 0, 0);
        }

        var now = clock.UtcNow;
        var actor = run.UpdatedBy;
        var date = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == run.PayPeriodId).Select(p => p.PaymentDate).FirstAsync(ct).ConfigureAwait(false);
        var posting = await FundLedger.NextPostingAsync(db, run.Id, ct).ConfigureAwait(false);
        var sourceType = FundLedger.PostedType + ":" + posting.ToString(CultureInfo.InvariantCulture);
        if (await db.Set<ProvidentFundLedger>().AsNoTracking().AnyAsync(t => t.SourceType == sourceType && t.SourceId == run.Id, ct).ConfigureAwait(false))
        {
            return new FundPostingResult(0, 0, 0); // posted already (the lock was retried)
        }

        int entries = 0, opened = 0, unplaced = 0;
        foreach (var group in shares.GroupBy(s => (s.EmploymentId, s.Scheme)).OrderBy(g => g.Key.EmploymentId).ThenBy(g => g.Key.Scheme, StringComparer.Ordinal))
        {
            var (employment, scheme) = group.Key;
            var account = await db.Set<ProvidentFundAccount>().FirstOrDefaultAsync(a => a.EmploymentId == employment && a.SchemeCode == scheme, ct).ConfigureAwait(false);
            if (account is null)
            {
                account = new ProvidentFundAccount
                {
                    Id = Guid.CreateVersion7(now), CompanyId = run.CompanyId, EmploymentId = employment, SchemeCode = scheme, OpenedOn = date, CurrencyCode = run.CurrencyCode, Status = "active",
                    CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor,
                };
                db.Add(account);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                opened++;
            }
            else if (account.Status != "active")
            {
                unplaced += group.Count();
                continue;
            }

            await FundLedger.LockAsync(db, account.Id, ct).ConfigureAwait(false);
            foreach (var (share, kind) in new[] { ("employee", FundRules.KindEmployee), ("employer", FundRules.KindEmployer) })
            {
                var amount = group.Where(s => s.Share == share).Sum(s => s.Amount);
                if (amount > 0m)
                {
                    db.Add(FundLedger.Entry(account, kind, amount, date < account.OpenedOn ? account.OpenedOn : date, sourceType, run.Id, run.RunNo, now, actor));
                    entries++;
                }
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new FundPostingResult(entries, opened, unplaced);
    }

    /// <summary>The reversing entries of the run's latest posting (one adjustment per account, dated as the posting); in the caller's context and transaction. Returns the number written.</summary>
    internal static async Task<int> ReverseAsync(HrmDbContext db, Guid runId, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var prefix = FundLedger.PostedType + ":";
        var types = await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => t.SourceId == runId && t.SourceType!.StartsWith(prefix)).Select(t => t.SourceType!).Distinct().ToListAsync(ct).ConfigureAwait(false);
        if (types.Count == 0)
        {
            return 0;
        }

        var latest = types.Select(t => int.Parse(t[prefix.Length..], CultureInfo.InvariantCulture)).Max().ToString(CultureInfo.InvariantCulture);
        var reversalType = FundLedger.ReversalType + ":" + latest;
        if (await db.Set<ProvidentFundLedger>().AsNoTracking().AnyAsync(t => t.SourceType == reversalType && t.SourceId == runId, ct).ConfigureAwait(false))
        {
            return 0;
        }

        var postedType = prefix + latest;
        var posted = await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => t.SourceType == postedType && t.SourceId == runId).ToListAsync(ct).ConfigureAwait(false);
        var count = 0;
        foreach (var account in posted.GroupBy(t => t.AccountId).OrderBy(g => g.Key))
        {
            await FundLedger.LockAsync(db, account.Key, ct).ConfigureAwait(false);
            var row = await db.Set<ProvidentFundAccount>().FirstAsync(a => a.Id == account.Key, ct).ConfigureAwait(false);
            foreach (var kind in account.GroupBy(t => t.Kind).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                // The same kind with the opposite sign, so a statement's totals by kind net to what the run really left (M3 of the review).
                db.Add(FundLedger.Entry(row, kind.Key, -kind.Sum(t => t.Amount), kind.Max(t => t.EntryDate), reversalType, runId, "reopen", now, actor));
                count++;
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return count;
    }

    /// <summary>
    /// Takes back the shares of one reversed result (S1.39b, review H1): the same kinds with the opposite sign, source type <c>hrm.pay_result_reversal</c> with the result as source, dated as the run's
    /// posting. Nothing is written when the run posted nothing for the person (no account, or an account closed since). The database refuses it when the balance no longer covers it.
    /// </summary>
    internal static async Task<int> ReverseResultAsync(HrmDbContext db, PayRun run, Guid resultId, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var shares = (await new Payroll.Contributions.ContributionLines(db).ForRunAsync(run.Id, null, ct).ConfigureAwait(false))
            .Where(l => l.ResultId == resultId && l.Purpose == "provident_fund" && l.Amount != 0m).ToList();
        if (shares.Count == 0)
        {
            return 0;
        }

        var prefix = FundLedger.PostedType + ":";
        var date = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == run.PayPeriodId).Select(p => p.PaymentDate).FirstAsync(ct).ConfigureAwait(false);
        var count = 0;
        foreach (var group in shares.GroupBy(s => (s.EmploymentId, s.Scheme)).OrderBy(g => g.Key.EmploymentId).ThenBy(g => g.Key.Scheme, StringComparer.Ordinal))
        {
            var (employment, scheme) = group.Key;
            var account = await db.Set<ProvidentFundAccount>().FirstOrDefaultAsync(a => a.EmploymentId == employment && a.SchemeCode == scheme && a.Status == "active", ct).ConfigureAwait(false);
            if (account is null || !await db.Set<ProvidentFundLedger>().AsNoTracking().AnyAsync(t => t.AccountId == account.Id && t.SourceId == run.Id && t.SourceType!.StartsWith(prefix), ct).ConfigureAwait(false))
            {
                continue; // the run posted nothing to an open account for this person
            }

            await FundLedger.LockAsync(db, account.Id, ct).ConfigureAwait(false);
            foreach (var (share, kind) in new[] { ("employee", FundRules.KindEmployee), ("employer", FundRules.KindEmployer) })
            {
                var amount = group.Where(s => s.Share == share).Sum(s => s.Amount);
                if (amount > 0m)
                {
                    db.Add(FundLedger.Entry(account, kind, -amount, date < account.OpenedOn ? account.OpenedOn : date, "hrm.pay_result_reversal", resultId, "result reversed", now, actor));
                    count++;
                }
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return count;
    }
}
