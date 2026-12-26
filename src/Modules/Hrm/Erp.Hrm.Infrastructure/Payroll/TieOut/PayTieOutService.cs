using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Compensation;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Leave;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.TieOut;

/// <summary>A month's lines, the labels of their places (a run, batch or loan number, or an employee number), the names of components and leave types, and the runs still being worked on.</summary>
internal sealed record TieOutMonth(IReadOnlyList<TieOutLine> Lines, IReadOnlyDictionary<Guid, string> Labels, IReadOnlyDictionary<string, JsonElement> Names, IReadOnlyList<object> OpenRuns, int Payslips);

/// <summary>
/// The monthly tie-out page (slice S1.83g, FR-KRN-QAS-02, CR-202 part 2; R-2382 to R-2388): for a company and a month what the payslips, the payments, the journal and the ledgers say about the same money,
/// and whether they agree. It reads stored rows only, works no pay out again and writes nothing but the access log. The permission is that of the payroll reports; the figures are made only for somebody
/// whose roles show the net of every payslip of the company (<see cref="IFieldAccess.ForEveryRowAsync"/>), because the totals of a part would differ from the journal with nothing being wrong (R-2383).
/// The journal is read through the kernel's contract (<see cref="IJournalExports.FactSumsAsync"/>): it names no account and no person.
/// </summary>
internal sealed class PayTieOutService(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ISensitiveAccessLog accessLog, IJournalExports journals, IContributionLines contributions,
    IOrgStructure org)
    : IPayTieOutService
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    /// <summary>The sources the journal dates by a day of the month instead of naming a run.</summary>
    private static readonly string[] Dated = ["hrm.loan.disbursed", "hrm.loan.receipt", "hrm.loan.transfer", "hrm.provident_fund.transfer", "hrm.liability_accrual"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> MonthAsync(Guid companyId, string? month, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.ReportsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!await KnowsAsync(companyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (TieOutCodes.Month(month) is not { } first)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["month"] = [PersonService.Required] });
        }

        if (!await SeesEverythingAsync(companyId, cancellationToken).ConfigureAwait(false))
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { companyId, month, hidden = true, status = (string?)null, openRuns = Array.Empty<object>(), lines = Array.Empty<object>() });
        }

        var made = await MakeAsync(companyId, first, "view", cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId,
            month,
            hidden = false,
            status = TieOutStatus.Worst(made.Lines.Select(l => l.Status)),
            openRuns = made.OpenRuns,
            lines = made.Lines.Select(l => new
            {
                code = l.Code, key = l.Key, nameI18n = l.Key is { } k && made.Names.TryGetValue(l.Code + ":" + k, out var name) ? name : (JsonElement?)null, currencyCode = l.Currency, unit = l.Unit,
                figures = l.Figures.Select(f => new { source = f.Source, amount = Text(f.Amount) }), heldBack = l.HeldBack is { } h ? Text(h) : null, difference = Text(l.Difference), status = l.Status, placeKind = l.PlaceKind, placeCount = l.PlaceCount,
                places = l.Places.Where(_ => l.PlaceKind != "total").Select(p => new { label = made.Labels.GetValueOrDefault(p.Id), difference = Text(p.Difference), unfinished = p.Unfinished }),
            }),
        });
    }

    /// <summary>Whether the company is one of this customer's and its payroll is in the caller's data scope; any other is "not found".</summary>
    internal async Task<bool> KnowsAsync(Guid companyId, CancellationToken ct) =>
        await scope.AllowsAsync(new PayRun { CompanyId = companyId }, PayRunAccess.Scope, "read", Source, ct).ConfigureAwait(false)
        && (await org.FindAsync(OrgRecordKind.Company, [companyId], ct).ConfigureAwait(false)).Count > 0;

    /// <summary>Whether the caller's roles show the net of every payslip of the company (scope and salary class together).</summary>
    internal async Task<bool> SeesEverythingAsync(Guid companyId, CancellationToken ct) =>
        (await fields.ForEveryRowAsync(PayResultAccess.Fields, true, "read", companyId, ct).ConfigureAwait(false)).Of("net") >= FieldAccessLevel.ReadOnly;

    /// <summary>The lines of the month; the caller has checked the permission, the company and <see cref="SeesEverythingAsync"/>. HR's books are read in one snapshot (S1.52b, review finding 3).</summary>
    internal async Task<TieOutMonth> MakeAsync(Guid companyId, DateOnly first, string action, CancellationToken ct)
    {
        TieOutMonth made;
        await using (var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct).ConfigureAwait(false))
        {
            await db.Database.ExecuteSqlRawAsync("set transaction read only", ct).ConfigureAwait(false);
            made = await ReadAsync(companyId, first, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        if (made.Lines.Count > 0)
        {
            await accessLog.RecordAsync("hrm.pay_results", companyId, ["net", "gross", "amount"], action, made.Payslips, ct).ConfigureAwait(false); // before the answer
        }

        return made;
    }

    private async Task<TieOutMonth> ReadAsync(Guid companyId, DateOnly first, CancellationToken ct)
    {
        var last = first.AddMonths(1).AddDays(-1);
        var runs = await (from r in db.Set<PayRun>().AsNoTracking()
                          join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                          where r.CompanyId == companyId && p.EndDate >= first && p.EndDate <= last && r.Status != "cancelled"
                          orderby r.RunNo
                          select new { r.Id, r.RunNo, r.Kind, r.Status, Currency = r.CurrencyCode }).ToListAsync(ct).ConfigureAwait(false);
        var final = runs.Where(r => Final.Contains(r.Status)).ToList();
        var ids = final.Select(r => r.Id).ToList();
        var currencyOf = final.ToDictionary(r => r.Id, r => r.Currency.Trim());
        var labels = final.ToDictionary(r => r.Id, r => r.RunNo);
        var names = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var lines = new List<TieOutLine>();

        var results = db.Set<PayResult>().AsNoTracking().Where(r => ids.Contains(r.PayRunId));
        var standing = results.Where(r => !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id));
        var reversals = await (from v in db.Set<PayResultReversal>().AsNoTracking() join r in results on v.ResultId equals r.Id select new { v.Id, v.ResultId, r.PayRunId }).ToListAsync(ct).ConfigureAwait(false);
        var runOfSource = ids.Select(id => (Source: id, Run: id)).Concat(reversals.Select(v => (Source: v.Id, Run: v.PayRunId))).ToDictionary(x => x.Source, x => x.Run);
        var facts = await journals.FactSumsAsync(companyId, JournalCodesHrm.SourceModule, runOfSource.Keys, Dated, first, last, ct).ConfigureAwait(false);
        var payroll = facts.Where(f => runOfSource.ContainsKey(f.SourceId)).ToList();
        var heard = payroll.Select(f => f.SourceId).ToHashSet();
        // A run (or a reversal in it) the journal has no entry of yet: its entry is on its way (the events are handled within a minute).
        var silent = runOfSource.Where(x => !heard.Contains(x.Key)).Select(x => x.Value).ToHashSet();
        bool JournalOnItsWay(Guid run, IReadOnlyDictionary<string, decimal> says) => silent.Contains(run);

        // ---- pay components, and the net the journal's entries leave
        var sums = await (from l in db.Set<PayResultLine>().AsNoTracking()
                          join r in standing on l.ResultId equals r.Id
                          group l.Amount by new { r.PayRunId, l.ComponentId } into g
                          select new { g.Key.PayRunId, g.Key.ComponentId, Amount = g.Sum() }).ToListAsync(ct).ConfigureAwait(false);
        var used = sums.Select(s => s.ComponentId).Distinct().ToList();
        var booked = payroll.Select(f => f.Key).Distinct(StringComparer.Ordinal).ToList();
        var components = await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == companyId && (used.Contains(c.Id) || booked.Contains(c.Code)))
            .Select(c => new { c.Id, c.Code, c.Kind, c.NameI18n, c.PayslipOrder }).ToListAsync(ct).ConfigureAwait(false);
        var byId = components.ToDictionary(c => c.Id);
        var kindOf = components.GroupBy(c => c.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Kind, StringComparer.Ordinal);
        var nets = await standing.Select(r => new { r.Id, r.PayRunId, r.EmploymentId, r.Net }).ToListAsync(ct).ConfigureAwait(false);
        lines.AddRange(TieOutRules.Lines(new TieOutQuestion("net_journal", null, "run", TieOutRules.Money, [TieOutSources.Payslips, TieOutSources.Journal],
        [
            .. nets.GroupBy(r => r.PayRunId).Select(g => new TieOutEntry(TieOutSources.Payslips, g.Key, currencyOf[g.Key], g.Sum(r => r.Net))),
            .. payroll.Select(f => new TieOutEntry(TieOutSources.Journal, runOfSource[f.SourceId], f.CurrencyCode, kindOf.GetValueOrDefault(f.Key) switch { "earning" or "reimbursement" => f.Amount, "deduction" => -f.Amount, _ => 0m })),
        ], JournalOnItsWay)));

        // ---- the payments of each payslip; a salary held back is on its payslip and in no payment, or in the payment of the run that released it
        var paid = await (from l in db.Set<PaymentLine>().AsNoTracking()
                          join r in standing on l.ResultId equals r.Id
                          where l.Status != "failed" && l.Status != "reissued" && l.BatchStatus != "cancelled"
                          group l.Amount by l.ResultId into g
                          select new { g.Key, Amount = g.Sum() }).ToDictionaryAsync(x => x.Key, x => x.Amount, ct).ConfigureAwait(false);
        var holds = (await db.Set<SalaryHold>().AsNoTracking().Where(h => ids.Contains(h.HeldFromRunId) && (h.Status == "active" || h.ReleaseMode == OffCycle.HoldReleaseModes.SeparateRun))
            .Select(h => new { h.HeldFromRunId, h.EmploymentId }).ToListAsync(ct).ConfigureAwait(false)).Select(h => (h.HeldFromRunId, h.EmploymentId)).ToHashSet();
        lines.AddRange(TieOutRules.Lines(new TieOutQuestion("net_paid", null, "employee", TieOutRules.Money, [TieOutSources.Payslips, TieOutSources.Payments],
        [
            .. nets.Select(r => new TieOutEntry(TieOutSources.Payslips, r.EmploymentId, currencyOf[r.PayRunId], r.Net)),
            .. nets.Where(r => paid.ContainsKey(r.Id)).Select(r => new TieOutEntry(TieOutSources.Payments, r.EmploymentId, currencyOf[r.PayRunId], paid[r.Id])),
        ], (_, says) => says[TieOutSources.Payments] < says[TieOutSources.Payslips],
        [.. nets.Where(r => holds.Contains((r.PayRunId, r.EmploymentId)) && !paid.ContainsKey(r.Id)).Select(r => new TieOutEntry(TieOutSources.Payslips, r.EmploymentId, currencyOf[r.PayRunId], r.Net))])));

        var batches = await db.Set<PaymentBatch>().AsNoTracking().Where(b => b.PayRunId != null && ids.Contains(b.PayRunId.Value) && b.Status != "cancelled")
            .Select(b => new { b.Id, b.BatchNo, b.TotalAmount, b.CurrencyCode, Lines = db.Set<PaymentLine>().Where(l => l.BatchId == b.Id).Sum(l => (decimal?)l.Amount) ?? 0m }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var b in batches)
        {
            labels[b.Id] = b.BatchNo ?? string.Empty;
        }

        lines.AddRange(TieOutRules.Lines(new TieOutQuestion("payment_batches", null, "batch", TieOutRules.Money, [TieOutSources.Batches, TieOutSources.Payments],
            [.. batches.SelectMany(b => new[] { new TieOutEntry(TieOutSources.Batches, b.Id, b.CurrencyCode.Trim(), b.TotalAmount), new TieOutEntry(TieOutSources.Payments, b.Id, b.CurrencyCode.Trim(), b.Lines) })])));

        foreach (var code in components.OrderBy(c => KindOrder(c.Kind)).ThenBy(c => c.PayslipOrder).ThenBy(c => c.Code, StringComparer.Ordinal).Select(c => c.Code).Concat(booked.Order(StringComparer.Ordinal)).Distinct(StringComparer.Ordinal))
        {
            if (components.FirstOrDefault(c => c.Code == code) is { } component)
            {
                names["component:" + code] = component.NameI18n.RootElement.Clone();
            }

            lines.AddRange(TieOutRules.Lines(new TieOutQuestion("component", code, "run", TieOutRules.Money, [TieOutSources.Payslips, TieOutSources.Journal],
            [
                .. sums.Where(s => byId[s.ComponentId].Code == code).Select(s => new TieOutEntry(TieOutSources.Payslips, s.PayRunId, currencyOf[s.PayRunId], s.Amount)),
                .. payroll.Where(f => f.Key == code).Select(f => new TieOutEntry(TieOutSources.Journal, runOfSource[f.SourceId], f.CurrencyCode, f.Amount)),
            ], JournalOnItsWay)));
        }

        await LoansAsync(companyId, first, last, standing, currencyOf, facts, lines, labels, ct).ConfigureAwait(false);
        await FundAsync(companyId, ids, nets.Select(r => r.Id).ToHashSet(), [.. ids, .. reversals.Select(v => v.ResultId)], currencyOf, lines, ct).ConfigureAwait(false);
        await FundMovesAsync(companyId, first, last, facts, lines, ct).ConfigureAwait(false);
        await SetAsideAsync(companyId, first, last, facts, lines, ct).ConfigureAwait(false);
        await LeaveAsync(companyId, first, last, lines, names, ct).ConfigureAwait(false);

        var people = lines.Where(l => l.PlaceKind == "employee").SelectMany(l => l.Places).Select(p => p.Id).Distinct().ToList();
        foreach (var e in await db.Set<Employment>().AsNoTracking().Where(e => people.Contains(e.Id)).Select(e => new { e.Id, e.EmployeeNo }).ToListAsync(ct).ConfigureAwait(false))
        {
            labels[e.Id] = e.EmployeeNo;
        }

        return new TieOutMonth(lines, labels, names, [.. runs.Where(r => !Final.Contains(r.Status)).Select(r => new { id = r.Id, runNo = r.RunNo, kind = r.Kind, status = r.Status })], nets.Count);
    }

    /// <summary>What payroll took back against the loan books, and the loan money outside payroll against the journal.</summary>
    private async Task LoansAsync(Guid companyId, DateOnly first, DateOnly last, IQueryable<PayResult> standing, Dictionary<Guid, string> currencyOf, IReadOnlyList<JournalFactSum> facts, List<TieOutLine> lines,
        Dictionary<Guid, string> labels, CancellationToken ct)
    {
        // The payslip's side: the lines of the components loan types are taken back by, and the loan lines of final settlements.
        var deducted = await (from l in db.Set<PayResultLine>().AsNoTracking()
                              join r in standing on l.ResultId equals r.Id
                              where db.Set<LoanType>().Any(t => t.CompanyId == companyId && t.DeductionComponentId == l.ComponentId)
                                    || db.Set<FinalSettlementLine>().Any(f => f.ResultLineId == l.Id && (f.Kind == "loan_recovery" || f.Kind == "advance_recovery") && f.SourceId != null)
                              group l.Amount by new { r.PayRunId, r.EmploymentId } into g
                              select new { g.Key.PayRunId, g.Key.EmploymentId, Amount = g.Sum() }).ToListAsync(ct).ConfigureAwait(false);
        var installments = await (from i in db.Set<LoanInstallment>().AsNoTracking()
                                  join l in db.Set<PayResultLine>().AsNoTracking() on i.PayResultLineId equals (Guid?)l.Id
                                  join r in standing on l.ResultId equals r.Id
                                  where i.Status == "deducted"
                                  group i.PrincipalAmount + i.InterestAmount by new { r.PayRunId, r.EmploymentId } into g
                                  select new { g.Key.PayRunId, g.Key.EmploymentId, Amount = g.Sum() }).ToListAsync(ct).ConfigureAwait(false);
        var settled = await (from t in db.Set<LoanTransaction>().AsNoTracking()
                             join s in db.Set<FinalSettlement>().AsNoTracking() on t.SourceId equals (Guid?)s.Id
                             join r in standing on new { Run = s.PayRunId, s.EmploymentId } equals new { Run = (Guid?)r.PayRunId, r.EmploymentId }
                             where t.Kind == "settlement_recovery"
                             group -t.Amount by new { r.PayRunId, r.EmploymentId } into g
                             select new { g.Key.PayRunId, g.Key.EmploymentId, Amount = g.Sum() }).ToListAsync(ct).ConfigureAwait(false);
        lines.AddRange(TieOutRules.Lines(new TieOutQuestion("loans_taken_back", null, "employee", TieOutRules.Money, [TieOutSources.Payslips, TieOutSources.LoanBooks],
        [
            .. deducted.Select(d => new TieOutEntry(TieOutSources.Payslips, d.EmploymentId, currencyOf[d.PayRunId], d.Amount)),
            .. installments.Concat(settled).Select(d => new TieOutEntry(TieOutSources.LoanBooks, d.EmploymentId, currencyOf[d.PayRunId], d.Amount)),
        ])));

        // Outside payroll: a payout by an advance run is in that run's own entry (S1.39b), so only the others stand here.
        var moves = await (from t in db.Set<LoanTransaction>().AsNoTracking()
                           join l in db.Set<Loan>().AsNoTracking() on t.LoanId equals l.Id
                           where t.CompanyId == companyId && t.TxnDate >= first && t.TxnDate <= last && (t.Kind == "disbursement" || t.Kind == "early_settlement" || t.Kind == "transfer_out" || t.Kind == "transfer_in")
                           select new { t.LoanId, l.LoanNo, t.Kind, t.Amount, l.CurrencyCode, InRun = t.Kind == "disbursement" && db.Set<PayRun>().Any(r => r.CompanyId == companyId && r.Kind == PayRunKinds.Advance && r.RunNo == t.Reference) })
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var (code, kind, type, key) in new[]
        {
            ("loans_paid_out", "disbursement", "hrm.loan.disbursed", JournalFactRules.LoanDisbursement), ("loans_repaid_outside", "early_settlement", "hrm.loan.receipt", JournalFactRules.LoanReceipt),
            ("loans_moved_out", "transfer_out", "hrm.loan.transfer", JournalFactRules.LoanTransferOut), ("loans_moved_in", "transfer_in", "hrm.loan.transfer", JournalFactRules.LoanTransferIn),
        })
        {
            var here = moves.Where(m => m.Kind == kind && !m.InRun).ToList();
            var said = facts.Where(f => f.SourceType == type && f.Key == key).ToList();
            // Only a payout's entry names the loan; the others are compared for the month as a whole.
            var byLoan = kind == "disbursement";
            foreach (var m in here.Where(_ => byLoan))
            {
                labels[m.LoanId] = m.LoanNo;
            }

            lines.AddRange(TieOutRules.Lines(new TieOutQuestion(code, null, byLoan ? "loan" : "total", TieOutRules.Money, [TieOutSources.LoanBooks, TieOutSources.Journal],
            [
                .. here.Select(m => new TieOutEntry(TieOutSources.LoanBooks, byLoan ? m.LoanId : Guid.Empty, m.CurrencyCode.Trim(), Math.Abs(m.Amount))),
                .. said.Select(f => new TieOutEntry(TieOutSources.Journal, byLoan ? f.SourceId : Guid.Empty, f.CurrencyCode, f.Amount)),
            ], (_, says) => said.Count < here.Count && says[TieOutSources.Journal] < says[TieOutSources.LoanBooks])));
            foreach (var f in said.Where(f => byLoan))
            {
                labels.TryAdd(f.SourceId, f.Reference);
            }
        }
    }

    private async Task FundAsync(Guid companyId, List<Guid> runs, HashSet<Guid> standing, Guid[] sources, Dictionary<Guid, string> currencyOf, List<TieOutLine> lines, CancellationToken ct)
    {
        // The shares are read from every payslip's stored inputs, most of the page's time for thousands of people; a company that never had a fund scheme is spared it.
        var schemes = await (from v in db.Set<PolicyVersion>().AsNoTracking()
                             join p in db.Set<Policy>().AsNoTracking() on v.PolicyId equals p.Id
                             where p.CompanyId == companyId && p.PolicyType == "contribution_scheme"
                             select v.Parameters).ToListAsync(ct).ConfigureAwait(false);
        var hasFund = schemes.Any(v => v.RootElement.TryGetProperty("purpose", out var purpose) && purpose.GetString() == "provident_fund");
        var shares = new List<TieOutEntry>();
        foreach (var run in hasFund ? runs : [])
        {
            shares.AddRange((await contributions.ForRunAsync(run, null, ct).ConfigureAwait(false)).Where(c => c.Purpose == "provident_fund" && standing.Contains(c.ResultId))
                .Select(c => new TieOutEntry(TieOutSources.Payslips, c.EmploymentId, currencyOf[run], c.Amount)));
        }

        var entries = await (from t in db.Set<ProvidentFundLedger>().AsNoTracking()
                             join a in db.Set<ProvidentFundAccount>().AsNoTracking() on t.AccountId equals a.Id
                             where t.SourceId != null && sources.Contains(t.SourceId.Value) && (t.Kind == FundRules.KindEmployee || t.Kind == FundRules.KindEmployer)
                             group t.Amount by new { a.EmploymentId, a.CurrencyCode } into g
                             select new { g.Key.EmploymentId, g.Key.CurrencyCode, Amount = g.Sum() }).ToListAsync(ct).ConfigureAwait(false);
        lines.AddRange(TieOutRules.Lines(new TieOutQuestion("fund_contributions", null, "employee", TieOutRules.Money, [TieOutSources.Payslips, TieOutSources.FundLedger],
            [.. shares, .. entries.Select(e => new TieOutEntry(TieOutSources.FundLedger, e.EmploymentId, e.CurrencyCode.Trim(), e.Amount))])));
    }

    /// <summary>The fund balances that went along with people to or from another company (S1.83f) against the journal, which names no person: the month as a whole.</summary>
    private async Task FundMovesAsync(Guid companyId, DateOnly first, DateOnly last, IReadOnlyList<JournalFactSum> facts, List<TieOutLine> lines, CancellationToken ct)
    {
        var moves = await (from t in db.Set<ProvidentFundLedger>().AsNoTracking()
                           join a in db.Set<ProvidentFundAccount>().AsNoTracking() on t.AccountId equals a.Id
                           where t.CompanyId == companyId && t.EntryDate >= first && t.EntryDate <= last && (t.Kind == FundRules.KindTransferOut || t.Kind == FundRules.KindTransferIn)
                           select new { t.Kind, t.Amount, a.CurrencyCode }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var (code, kind, key) in new[] { ("fund_moved_out", FundRules.KindTransferOut, JournalFactRules.FundTransferOut), ("fund_moved_in", FundRules.KindTransferIn, JournalFactRules.FundTransferIn) })
        {
            var here = moves.Where(m => m.Kind == kind).ToList();
            var said = facts.Where(f => f.SourceType == "hrm.provident_fund.transfer" && f.Key == key).ToList();
            lines.AddRange(TieOutRules.Lines(new TieOutQuestion(code, null, "total", TieOutRules.Money, [TieOutSources.FundLedger, TieOutSources.Journal],
            [
                .. here.Select(m => new TieOutEntry(TieOutSources.FundLedger, Guid.Empty, m.CurrencyCode.Trim(), Math.Abs(m.Amount))),
                .. said.Select(f => new TieOutEntry(TieOutSources.Journal, Guid.Empty, f.CurrencyCode, f.Amount)),
            ], (_, says) => said.Count < here.Count && says[TieOutSources.Journal] < says[TieOutSources.FundLedger])));
        }
    }

    /// <summary>What was set aside in the month's periods against the journal; the journal knows the batch and not the person, so only the month is compared.</summary>
    private async Task SetAsideAsync(Guid companyId, DateOnly first, DateOnly last, IReadOnlyList<JournalFactSum> facts, List<TieOutLine> lines, CancellationToken ct)
    {
        var rows = await (from a in db.Set<LiabilityAccrual>().AsNoTracking()
                          join p in db.Set<PayPeriod>().AsNoTracking() on a.PayPeriodId equals p.Id
                          where a.CompanyId == companyId && p.EndDate >= first && p.EndDate <= last
                          group a.Movement by new { a.Kind, a.CurrencyCode } into g
                          select new { g.Key.Kind, g.Key.CurrencyCode, Amount = g.Sum() }).ToListAsync(ct).ConfigureAwait(false);
        var said = facts.Where(f => f.SourceType == "hrm.liability_accrual").ToList();
        foreach (var kind in LiabilityService.Kinds)
        {
            lines.AddRange(TieOutRules.Lines(new TieOutQuestion("set_aside", kind, "total", TieOutRules.Money, [TieOutSources.Accruals, TieOutSources.Journal],
            [
                .. rows.Where(r => r.Kind == kind).Select(r => new TieOutEntry(TieOutSources.Accruals, Guid.Empty, r.CurrencyCode.Trim(), r.Amount)),
                .. said.Where(f => f.Key == kind).Select(f => new TieOutEntry(TieOutSources.Journal, Guid.Empty, f.CurrencyCode, f.Amount)),
            ])));
        }
    }

    /// <summary>The leave taken: what the approved requests say against the ledger. A request counts in the month it starts in, as its ledger entry does.</summary>
    private async Task LeaveAsync(Guid companyId, DateOnly first, DateOnly last, List<TieOutLine> lines, Dictionary<string, JsonElement> names, CancellationToken ct)
    {
        var types = await db.Set<LeaveType>().AsNoTracking().Where(t => t.CompanyId == companyId).OrderBy(t => t.Code).Select(t => new { t.Id, t.Code, t.NameI18n, t.Counting }).ToListAsync(ct).ConfigureAwait(false);
        var asked = await db.Set<LeaveRequest>().AsNoTracking().Where(r => r.CompanyId == companyId && r.StartDate >= first && r.StartDate <= last && (r.Status == "approved" || r.Status == "cancel_requested"))
            .GroupBy(r => new { r.LeaveTypeId, r.EmploymentId }).Select(g => new { g.Key.LeaveTypeId, g.Key.EmploymentId, Days = g.Sum(r => r.Days), Hours = g.Sum(r => r.Hours ?? 0m) }).ToListAsync(ct).ConfigureAwait(false);
        var entered = await (from x in db.Set<LeaveLedger>().AsNoTracking()
                             join r in db.Set<LeaveRequest>().AsNoTracking() on x.SourceId equals (Guid?)r.Id
                             where x.SourceType == LeaveUsage.Source && r.CompanyId == companyId && r.StartDate >= first && r.StartDate <= last
                             group -x.Quantity by new { x.LeaveTypeId, x.EmploymentId } into g
                             select new { g.Key.LeaveTypeId, g.Key.EmploymentId, Quantity = g.Sum() }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var t in types)
        {
            var hours = t.Counting == "hours";
            names["leave_taken:" + t.Code] = t.NameI18n.RootElement.Clone();
            lines.AddRange(TieOutRules.Lines(new TieOutQuestion("leave_taken", t.Code, "employee", hours ? TieOutRules.Hours : TieOutRules.Days, [TieOutSources.LeaveRequests, TieOutSources.LeaveLedger],
            [
                .. asked.Where(a => a.LeaveTypeId == t.Id).Select(a => new TieOutEntry(TieOutSources.LeaveRequests, a.EmploymentId, null, hours ? a.Hours : a.Days)),
                .. entered.Where(e => e.LeaveTypeId == t.Id).Select(e => new TieOutEntry(TieOutSources.LeaveLedger, e.EmploymentId, null, e.Quantity)),
            ])));
        }
    }

    /// <summary>An exact figure as text (money and leave are never a floating number on their way to the screen).</summary>
    private static string Text(decimal value) => value.ToString("0.00##", System.Globalization.CultureInfo.InvariantCulture);

    private static int KindOrder(string kind) => kind switch { "earning" => 0, "reimbursement" => 1, "deduction" => 2, "employer_contribution" => 3, _ => 4 };
}
