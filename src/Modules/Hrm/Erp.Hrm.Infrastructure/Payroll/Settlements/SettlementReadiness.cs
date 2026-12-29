using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Settlements;

/// <summary>
/// Whether a settlement and its run's result agree, asked when it is sent for approval, when it is approved and when its run locks (slice S1.43 Build items 3 and 5; FR-XM-05,
/// FR-XM-29; review S1.43 findings 2 to 6):
/// <list type="bullet">
/// <item>the run worked out exactly the settlement's payable lines, both ways: the inputs of provider <c>settlement</c> in the leaver's stored snapshot (what the engine paid) are
/// the payable lines of this settlement, line for line with the same component and amount: nothing removed, cancelled or recalculated to zero is still paid, nothing new unpaid;</item>
/// <item>each loan or advance recovery line still equals the loan's balance in the ledger (a repayment or an earlier run's recovery since the calculation changes it);</item>
/// <item>each expense claim the settlement says it pays is in this run (its input consumed by the run);</item>
/// <item>the result's net is not below zero (a negative net never validates: the leaver must pay the rest first or it is written off with approval);</item>
/// <item>once sent, the result's net is the net the approver saw.</item>
/// </list>
/// </summary>
internal static class SettlementReadiness
{
    private const string P = "errors.hrm.settlement.";
    public const string RunStale = P + "run_stale";
    public const string LoanChanged = P + "loan_changed";
    public const string ClaimNotInRun = P + "claim_not_in_run";
    public const string ClaimStillPaid = "errors.hrm.settlement.claim_still_paid";
    public const string NetNegative = P + "net_negative";
    public const string NetChanged = P + "net_changed";
    public const string BondMissing = P + "bond_missing";
    public const string EarlySalaryChanged = P + "early_salary_changed";

    /// <summary>
    /// Review S1.43 finding 20 (LND-06, FR-XM-29): true when the leaver has an active training bond whose obligation runs past the last working day and the settlement has no
    /// <c>bond_recovery</c> line worked out (the database refuses the same at submission and approval, <c>ck_final_settlements_bond_recovery</c>; this gives the key first).
    /// </summary>
    public static async Task<bool> BondMissingAsync(HrmDbContext db, FinalSettlement settlement, CancellationToken ct)
    {
        var lastDay = settlement.LastWorkingDay;
        var active = await db.Set<TrainingBond>().AsNoTracking().AnyAsync(b => b.CompanyId == settlement.CompanyId && b.EmploymentId == settlement.EmploymentId && b.Status == "active"
            && (lastDay == null || b.ObligationUntil > lastDay), ct).ConfigureAwait(false);
        return active && !await db.Set<FinalSettlementLine>().AsNoTracking().AnyAsync(l => l.SettlementId == settlement.Id && l.Kind == "bond_recovery"
            && (l.LineStatus == "calculated" || l.LineStatus == "not_applicable"), ct).ConfigureAwait(false);
    }

    /// <summary>The first disagreement between the settlement and its run's result, with its facts, or null when they agree.</summary>
    public static async Task<(string Key, Dictionary<string, object?> Facts)?> CheckAsync(HrmDbContext db, FinalSettlement settlement, PayResult result, bool sent, CancellationToken ct)
    {
        var lines = await db.Set<FinalSettlementLine>().AsNoTracking().Where(l => l.SettlementId == settlement.Id).ToListAsync(ct).ConfigureAwait(false);
        if (!await RunMatchesAsync(db, result.PayRunId, settlement.EmploymentId, lines, ct).ConfigureAwait(false))
        {
            return (RunStale, new Dictionary<string, object?>());
        }

        var changed = new List<Guid>();
        foreach (var line in lines.Where(l => l.Kind is "loan_recovery" or "advance_recovery" && l.SourceId is not null && l.Amount > 0m))
        {
            if (await LoanLedger.BalanceAsync(db, line.SourceId!.Value, ct).ConfigureAwait(false) != line.Amount)
            {
                changed.Add(line.SourceId!.Value);
            }
        }

        if (changed.Count > 0)
        {
            return (LoanChanged, new Dictionary<string, object?> { ["loanIds"] = changed });
        }

        // S1.82a (FR-XM-29, R-2106): the lines recover exactly what the leaver was paid early and has not balanced; nothing left out, nothing taken twice.
        var recovered = lines.Where(l => l.Kind == EarlySalary.EarlySalaryCodes.SettlementLine && l.SourceId is not null && l.Amount > 0m).Select(l => (l.SourceId!.Value, l.Amount)).ToHashSet();
        var open = (await EarlySalary.EarlySalaryLedger.OpenAsync(db, settlement.EmploymentId, ct).ConfigureAwait(false)).Select(o => (o.Release.Id, o.Balance)).ToHashSet();
        if (!recovered.SetEquals(open))
        {
            return (EarlySalaryChanged, new Dictionary<string, object?> { ["releaseIds"] = recovered.Concat(open).Select(x => x.Item1).Distinct().ToList() });
        }

        var claims = await db.Set<FinalSettlementItem>().AsNoTracking()
            .Where(i => i.SettlementId == settlement.Id && (i.Source == "expenses" || i.Source == Compensation.BenefitClaimOpenItemSource.SourceCode) && i.Resolution == SettlementStatuses.Recovered).Select(i => i.ItemKey).ToListAsync(ct).ConfigureAwait(false);
        var notInRun = new List<string>();
        foreach (var claim in claims)
        {
            if (!Guid.TryParse(claim, out var claimId) || !await ClaimInRunAsync(db, claimId, settlement, result.PayRunId, consumed: true, ct).ConfigureAwait(false))
            {
                notInRun.Add(claim);
            }
        }

        if (notInRun.Count > 0)
        {
            return (ClaimNotInRun, new Dictionary<string, object?> { ["claimIds"] = notInRun });
        }

        if (result.Net < 0m)
        {
            return (NetNegative, new Dictionary<string, object?> { ["shortfall"] = -result.Net, ["currency"] = settlement.CurrencyCode });
        }

        if (sent && settlement.NetAmount != result.Net)
        {
            return (NetChanged, new Dictionary<string, object?>());
        }

        return null;
    }

    /// <summary>True when the leaver's stored snapshot gave the run exactly the payable lines (same line, component and amount; nothing more, nothing less).</summary>
    public static async Task<bool> RunMatchesAsync(HrmDbContext db, Guid runId, Guid employmentId, IReadOnlyList<FinalSettlementLine> lines, CancellationToken ct)
    {
        var stored = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == runId && e.EmploymentId == employmentId && e.Status == "calculated")
            .Select(e => e.Snapshot).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (stored is null)
        {
            return false;
        }

        // Only the inputs are read from the canonical JSON (the engine's own record of what it was given), not the whole snapshot.
        using var snapshot = JsonDocument.Parse(PaySnapshotCodec.Unpack(stored));
        var given = new List<(Guid? Line, Guid? Component, decimal Amount)>();
        if (snapshot.RootElement.TryGetProperty("inputs", out var inputs) && inputs.ValueKind == JsonValueKind.Array)
        {
            foreach (var i in inputs.EnumerateArray().Where(i => i.TryGetProperty("provider", out var p) && p.GetString() == SettlementInputProvider.ProviderCode))
            {
                given.Add((Id(i, "sourceId"), Id(i, "componentId"), i.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDecimal() : 0m));
            }
        }

        given = [.. given.OrderBy(i => i.Line)];
        var payable = lines.Where(l => l.ComponentId is not null && l.Amount != 0m)
            .Select(l => (Line: (Guid?)l.Id, Component: l.ComponentId, Amount: l.Amount)).OrderBy(i => i.Line).ToList();
        return given.Count == payable.Count && given.Zip(payable).All(p => p.First.Line == p.Second.Line && p.First.Component == p.Second.Component && p.First.Amount == p.Second.Amount);
    }

    private static Guid? Id(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var g) ? g : null;

    /// <summary>
    /// Whether an expense claim waits for its decision, or is approved and something still pays it: a payment run, or its payroll input (R-3540). Such a claim is finished at its source and never written off.
    /// </summary>
    public static Task<bool> ClaimStillOpenAsync(HrmDbContext db, Guid claimId, CancellationToken ct) =>
        db.Set<ExpenseClaim>().AsNoTracking().AnyAsync(c => c.Id == claimId && (c.Status == "submitted"
            || (c.Status == "approved" && c.PaymentStatus != "paid"
                && (c.ReimburseVia != Contracts.Expenses.ExpenseReimbursement.Payroll || db.Set<PayInput>().Any(i => i.Id == c.PayInputId && i.Status != "cancelled")))), ct);

    /// <summary>
    /// Whether an approved expense claim is paid by the settlement's run: its payroll input is in the run's period and still waiting for it (<paramref name="consumed"/> false) or
    /// consumed by this run (<paramref name="consumed"/> true: what the run worked out).
    /// </summary>
    public static Task<bool> ClaimInRunAsync(HrmDbContext db, Guid claimId, FinalSettlement settlement, Guid runId, bool consumed, CancellationToken ct) =>
        db.Set<PayInput>().AsNoTracking().AnyAsync(i => Expenses.ClaimInputProvider.Sources.Contains(i.SourceType) && i.SourceId == claimId && i.EmploymentId == settlement.EmploymentId
            && i.PayPeriodId == settlement.PayPeriodId
            && ((i.Status == "consumed" && i.ConsumedByRunId == runId) || (!consumed && i.Status == "pending" && (i.ForRunId == null || i.ForRunId == runId))), ct);
}
