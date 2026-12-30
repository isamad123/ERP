using System.Text.Json;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Expenses;

/// <summary>
/// What changes the amount a claim still pays (slice S1.75d, R-2051, R-2052, R-2058; FR-HRM-EXP-04, EXP-05, EXP-08): a line the company paid to the card issuer and a travel advance.
/// The amounts are worked out by <see cref="ClaimPayableRules"/> only. Everything runs on the caller's transaction with the claim row held, so a payment run and a change never pass each
/// other: a payroll input is never edited, it is cancelled and written again, which makes a calculation that already read it start over. A payment run holds its claims too and works the
/// amounts out again from the held rows (<c>OffCycleRunCreator</c>; review S1.75d H1). Whoever calls has written an audited row first: every path takes the audit log, then the claim. The
/// decision on a claim cannot (the kernel hands it over before anything is written), so it and whatever matches a card transaction take <see cref="LockAsync"/> before both (re-review N1).
/// </summary>
internal static class ExpenseSettlement
{
    /// <summary>What became of a line the company pays: left out of the claim, too late (the claim or a run has the money), or the claim is no longer open and the line may change.</summary>
    public enum Exclusion
    {
        Done,
        Late,
        Gone,
    }

    /// <summary>
    /// The decision on a claim and the matching of a company's card transactions follow each other: both take this lock as the first thing of their transaction, so neither holds a claim or the
    /// change log while it waits for the other (re-review of S1.75d, N1 and N4).
    /// </summary>
    public static Task LockAsync(HrmDbContext db, Guid companyId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.expense_settlement:" + companyId}, 0))", ct);

    /// <summary>The claim with its row held until the transaction ends.</summary>
    private static async Task<ExpenseClaim> HoldAsync(HrmDbContext db, Guid claimId, CancellationToken ct) =>
        (await db.Set<ExpenseClaim>().FromSqlInterpolated($"select * from hrm.expense_claims where id = {claimId} for update").ToListAsync(ct).ConfigureAwait(false)).Single();

    /// <summary>
    /// The company pays the card issuer for this claim line. A claim that waits for its decision only gets the mark (the approval leaves the line out); an approved claim nobody has begun to
    /// pay pays that much less. <see cref="Exclusion.Late"/> when the line was reimbursed, a run or a payment has it, or the advance already covered it: nothing changes then (R-2051: the
    /// transaction is listed for finance, the money is never recovered automatically).
    /// </summary>
    public static async Task<Exclusion> ExcludeAsync(HrmDbContext db, Guid claimLineId, string statementRef, DateOnly today, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var claimId = await db.Set<ExpenseClaimLine>().Where(l => l.Id == claimLineId).Select(l => l.ClaimId).FirstAsync(ct).ConfigureAwait(false);
        var claim = await HoldAsync(db, claimId, ct).ConfigureAwait(false);
        var line = await db.Set<ExpenseClaimLine>().FirstAsync(l => l.Id == claimLineId, ct).ConfigureAwait(false);
        if (claim.Status == "submitted")
        {
            Mark(line, true, now, user);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Exclusion.Done;
        }

        if (claim.Status is not ("approved" or "reimbursed"))
        {
            return Exclusion.Gone; // returned, rejected or cancelled while this waited (review S1.75d L3)
        }

        var approved = line.ApprovedAmount ?? 0m;
        var companyPaid = claim.CompanyPaidTotal + approved;
        if (companyPaid + claim.AdvanceAppliedTotal > (claim.ApprovedTotal ?? 0m) || !await RepayAsync(db, claim, companyPaid, now, user, ct).ConfigureAwait(false))
        {
            return Exclusion.Late;
        }

        Mark(line, true, now, user);
        db.Add(CompanyPaidEvent(claim, approved, statementRef, today, now, user));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Exclusion.Done;
    }

    /// <summary>
    /// Tries again to leave out the lines that were too late once: a run that had the claims let them go (cancelled, the employee taken out, a result reversed), so the claim must not pay in a
    /// later run what the company already paid (review S1.75d M1). What is still too late stays listed.
    /// </summary>
    public static async Task RetryLateAsync(HrmDbContext db, IReadOnlyCollection<Guid> employmentIds, DateOnly today, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var late = await (from c in db.Set<CardStatementLine>()
                          join s in db.Set<CardStatement>() on c.StatementId equals s.Id
                          join l in db.Set<ExpenseClaimLine>() on c.ClaimLineId equals l.Id
                          join k in db.Set<ExpenseClaim>() on l.ClaimId equals k.Id
                          where c.AlreadyReimbursed && c.MatchStatus == "matched" && s.PaidBy == CardMatchRules.PaidByCompany && k.Status == "approved" && employmentIds.Contains(k.EmploymentId)
                          orderby k.Id, l.Id
                          select new { Card = c, s.StatementRef }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var x in late)
        {
            if (await ExcludeAsync(db, x.Card.ClaimLineId!.Value, x.StatementRef, today, now, user, ct).ConfigureAwait(false) == Exclusion.Done)
            {
                x.Card.AlreadyReimbursed = false;
                EmploymentApplier.Bump(x.Card, now, user);
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes an exclusion back when a match is undone; the answer is the refusal, or null. A claim that ended only because the company paid everything left on it (nothing was ever paid to the
    /// employee) is open again and pays the line (review S1.75d H2). A claim that was paid, or that a run has without the line, stays: the employee then claims it again.
    /// </summary>
    public static async Task<string?> RestoreAsync(HrmDbContext db, Guid claimLineId, string statementRef, DateOnly today, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var claimId = await db.Set<ExpenseClaimLine>().Where(l => l.Id == claimLineId).Select(l => (Guid?)l.ClaimId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (claimId is null)
        {
            return null;
        }

        var claim = await HoldAsync(db, claimId.Value, ct).ConfigureAwait(false);
        var line = await db.Set<ExpenseClaimLine>().FirstAsync(l => l.Id == claimLineId, ct).ConfigureAwait(false);
        if (!line.CompanyPaid)
        {
            return null;
        }

        var approved = line.ApprovedAmount ?? 0m;
        if (claim.Status == "approved")
        {
            if (!await RepayAsync(db, claim, claim.CompanyPaidTotal - approved, now, user, ct).ConfigureAwait(false))
            {
                return CardMatchRules.ClaimFinished;
            }

            db.Add(CompanyPaidEvent(claim, -approved, statementRef, today, now, user));
        }
        else if (claim.Status == "reimbursed")
        {
            if (await ReopenAsync(db, claim, claim.CompanyPaidTotal - approved, today, now, user, ct).ConfigureAwait(false) is { } refusal)
            {
                return refusal;
            }

            db.Add(CompanyPaidEvent(claim, -approved, statementRef, today, now, user));
        }

        Mark(line, false, now, user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>Opens a claim that ended with no payment at all (<see cref="Finish"/>), so it pays what is left now; the refusal when money went to the employee or payroll cannot take it.</summary>
    private static async Task<string?> ReopenAsync(HrmDbContext db, ExpenseClaim claim, decimal companyPaid, DateOnly today, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var total = claim.ApprovedTotal ?? 0m;
        if (claim.PaymentStatus != "none" || claim.PaymentRunId is not null || claim.PaymentLineId is not null || ClaimPayableRules.Payable(total, claim.CompanyPaidTotal, claim.AdvanceAppliedTotal) != 0m)
        {
            return CardMatchRules.ClaimFinished;
        }

        claim.CompanyPaidTotal = companyPaid;
        var payable = ClaimPayableRules.Payable(total, companyPaid, claim.AdvanceAppliedTotal);
        if (payable > 0m)
        {
            claim.Status = "approved";
            claim.PaymentStatus = "pending";
            claim.ReimbursedAt = null;
            if (claim.ReimburseVia == ExpenseReimbursement.Payroll && await ExpensePayrollInputs.WriteNextAsync(db, claim, payable, today, now, user, ct).ConfigureAwait(false) is { } problem)
            {
                return problem;
            }
        }

        EmploymentApplier.Bump(claim, now, user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Gives an approved, unpaid claim another company-paid total: the waiting payroll input is cancelled and written again for what is left, a claim routed to a payment batch is read when
    /// its run is made. With nothing left the claim is finished. False when a run or a payment already has the claim.
    /// </summary>
    private static async Task<bool> RepayAsync(HrmDbContext db, ExpenseClaim claim, decimal companyPaid, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (claim.Status != "approved" || claim.PaymentStatus != "pending" || claim.PaymentRunId is not null || claim.PaymentLineId is not null)
        {
            return false;
        }

        var payable = ClaimPayableRules.Payable(claim.ApprovedTotal ?? 0m, companyPaid, claim.AdvanceAppliedTotal);
        if (claim.ReimburseVia == ExpenseReimbursement.Payroll)
        {
            var inputId = claim.PayInputId;
            var old = (await db.Set<PayInput>().FromSqlInterpolated($"select * from hrm.pay_inputs where id = {inputId} for update").ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
            if (old is null || old.Status != "pending")
            {
                return false; // a calculated run took it
            }

            old.Status = "cancelled";
            EmploymentApplier.Bump(old, now, user);
            await db.SaveChangesAsync(ct).ConfigureAwait(false); // the cancelled one first: one live input per claim and component
            if (payable > 0m)
            {
                var next = ExpensePayrollInputs.New(claim, old.ComponentId, old.PayPeriodId, payable, null, now, user);
                db.Add(next);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                claim.PayInputId = next.Id;
            }
        }

        claim.CompanyPaidTotal = companyPaid;
        if (payable == 0m)
        {
            Finish(claim, now);
        }

        EmploymentApplier.Bump(claim, now, user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>A claim that pays nothing more (R-2058): reimbursed, with no payment.</summary>
    public static void Finish(ExpenseClaim claim, DateTimeOffset now)
    {
        claim.Status = "reimbursed";
        claim.PaymentStatus = "none";
        claim.ReimbursedAt = now;
    }

    /// <summary>
    /// At the approval of a claim that settles a trip: sets the trip's open advance against what the claim would pay, writes the ledger entry and answers the amount. The request row is held
    /// first, so two claims of one trip never use the same money.
    /// </summary>
    public static async Task<decimal> ApplyAdvanceAsync(HrmDbContext db, ExpenseClaim claim, decimal approvedTotal, decimal companyPaid, DateOnly today, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (claim.TravelRequestId is not { } requestId)
        {
            return 0m;
        }

        var request = (await db.Set<TravelRequest>().FromSqlInterpolated($"select * from hrm.travel_requests where id = {requestId} for update").AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
        if (request is null || request.Status != "approved")
        {
            return 0m; // a closed or cancelled trip has nothing open (database rule)
        }

        var amount = ClaimPayableRules.AdvanceToApply(approvedTotal, companyPaid, await OpenAdvanceAsync(db, requestId, ct).ConfigureAwait(false));
        if (amount > 0m)
        {
            AddEntry(db, request, "applied", amount, today, null, claim.Id, now, user);
        }

        return amount;
    }

    /// <summary>The open advance of a trip: paid out, less what claims used, less what was returned.</summary>
    public static async Task<decimal> OpenAdvanceAsync(HrmDbContext db, Guid requestId, CancellationToken ct) =>
        await db.Set<TravelAdvanceEntry>().AsNoTracking().Where(e => e.RequestId == requestId).SumAsync(e => e.Kind == "paid" ? e.Amount : -e.Amount, ct).ConfigureAwait(false);

    /// <summary>One entry of the advance ledger with its event for the journal (R-2059). <paramref name="journalReference"/>: what the event says instead of words a person typed (R-3936).</summary>
    public static TravelAdvanceEntry AddEntry(HrmDbContext db, TravelRequest request, string kind, decimal amount, DateOnly date, string? reference, Guid? claimId, DateTimeOffset now, Guid user, string? journalReference = null)
    {
        var entry = new TravelAdvanceEntry
        {
            Id = Guid.CreateVersion7(now), CompanyId = request.CompanyId, RequestId = request.Id, Kind = kind, Amount = amount, EntryDate = date, Reference = reference, ClaimId = claimId,
            CreatedAt = now, CreatedBy = user,
        };
        db.Add(entry);
        db.Add(Event(ExpenseEvents.TravelAdvanceRecorded, TravelEvents.AggregateType, request.Id, new
        {
            entryId = entry.Id, requestId = request.Id, requestNo = request.RequestNo, companyId = request.CompanyId, currencyCode = request.CurrencyCode.Trim(), kind, amount,
            date = Iso(date), reference = journalReference ?? reference, claimId,
        }, now, user));
        return entry;
    }

    /// <summary>The journal event of what the company paid to the card issuer for a claim; negative when a match is undone.</summary>
    public static OutboxMessage CompanyPaidEvent(ExpenseClaim claim, decimal amount, string? statementRef, DateOnly today, DateTimeOffset now, Guid user) =>
        Event(ExpenseEvents.ClaimCompanyPaid, ExpenseEvents.AggregateType, claim.Id, new
        {
            claimId = claim.Id, claimNo = claim.ClaimNo, companyId = claim.CompanyId, currencyCode = claim.CurrencyCode.Trim(), amount, date = Iso(today), reference = statementRef,
        }, now, user);

    /// <summary>
    /// Lets the card transactions of a claim go when it ends without being approved or goes back to its draft: the lines may change, so the transactions wait again (they are matched by the
    /// next matching or by a person).
    /// </summary>
    public static async Task ReleaseMatchesAsync(HrmDbContext db, IReadOnlyCollection<ExpenseClaimLine> lines, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var ids = lines.Select(l => (Guid?)l.Id).ToList();
        foreach (var card in await db.Set<CardStatementLine>().Where(c => c.MatchStatus == "matched" && ids.Contains(c.ClaimLineId)).ToListAsync(ct).ConfigureAwait(false))
        {
            Unmatch(card, now, user);
        }

        foreach (var line in lines.Where(l => l.CompanyPaid))
        {
            line.CompanyPaid = false;
        }
    }

    public static void Unmatch(CardStatementLine card, DateTimeOffset now, Guid user)
    {
        card.MatchStatus = "unmatched";
        card.MatchMethod = null;
        card.ClaimLineId = null;
        card.MatchedAt = null;
        card.IgnoreReason = null;
        card.AlreadyReimbursed = false;
        EmploymentApplier.Bump(card, now, user);
    }

    private static void Mark(ExpenseClaimLine line, bool companyPaid, DateTimeOffset now, Guid user)
    {
        line.CompanyPaid = companyPaid;
        EmploymentApplier.Bump(line, now, user);
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static OutboxMessage Event(string type, string aggregate, Guid id, object payload, DateTimeOffset now, Guid user) => new()
    {
        Id = Guid.CreateVersion7(now),
        OccurredAt = now,
        EventType = type,
        AggregateType = aggregate,
        AggregateId = id,
        Payload = JsonSerializer.SerializeToDocument(payload, JsonSerializerOptions.Web),
        Headers = JsonSerializer.SerializeToDocument(new { actor = user }, JsonSerializerOptions.Web),
    };
}
