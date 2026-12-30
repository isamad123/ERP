using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Payslips;

/// <summary>
/// The person's own pay for the phone in one answer (slice S1.68d Build item 18, R-1210; FR-HRM-MOB-80, MOB-81, PAY-40, MUX-09). The employment is the caller's own (<c>user_ref</c> is the
/// token's user); another person's is "not found". It reads what the web's screens read, under the same permissions, data scope and field security: the payslips of S1.40b with the breakdown
/// the payslip PDF shows (earnings, deductions, the employer's part only where the company prints it) and the year to date of <see cref="PayslipYtd"/>; the salary history only with
/// <c>hrm.pay.compensation.read</c> (S1.34b) or, up to today, <c>hrm.pay.salary_history.read_own</c> (R-3265); loans and advances with <c>hrm.loans.read</c> (S1.41); expense claims with <c>hrm.expense_claims.read</c> (S1.42); the tax certificates of S1.46b.
/// A section the caller may not read is null; an amount the caller's field rules hide is absent. The route asks the phone gate <c>hrm.payslip.view</c> (a fresh step-up on a phone, S1.61a),
/// and every answer that shows an amount writes one row of the access log, as the bank reveal and the payslip file do.
/// </summary>
internal sealed class MyPayService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    ISettings settings,
    EmploymentApplier applier,
    PayslipYtd ytd,
    IServiceProvider services) : IMyPayService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];
    private static readonly string[] OpenInstallment = ["scheduled"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> SummaryAsync(Guid? employmentId, Guid? payslipId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.OwnRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var user = actor.UserId;
        var own = db.Set<Employment>().AsNoTracking().Where(x => x.UserRef == user && user != Guid.Empty);
        var ownIds = await own.Select(x => x.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

        // Review S1.68d M1: a payslip asked for by id may be of any own employment (a rehire keeps the earlier one's payslips, as on the web), and of any age; it decides the
        // employment when none is named. Another person's payslip is "not found".
        Payslip? asked = null;
        if (payslipId is { } pid)
        {
            asked = await db.Set<Payslip>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == pid && x.Status == "generated" && ownIds.Contains(x.EmploymentId), cancellationToken).ConfigureAwait(false);
            if (asked is null || (employmentId is { } named && named != Guid.Empty && named != asked.EmploymentId))
            {
                return PeopleResult.NotFound;
            }
        }

        // A former employee keeps their payslips (S1.40b): any status counts, the current employment first.
        var employment = employmentId is { } id && id != Guid.Empty
            ? await own.FirstOrDefaultAsync(x => x.Id == id, cancellationToken).ConfigureAwait(false)
            : asked is not null
                ? await own.FirstOrDefaultAsync(x => x.Id == asked.EmploymentId, cancellationToken).ConfigureAwait(false)
                : await own.OrderByDescending(x => CurrentStatuses.Contains(x.Status)).ThenByDescending(x => x.IsPrimary).ThenByDescending(x => x.JoiningDate).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return new PeopleResult(PeopleOutcome.NotFound, SelfServiceErrors.NoEmployment);
        }

        var company = new SettingContext(employment.CompanyId, null);
        var shown = new Shown();

        // The list: the payslips of every own employment, newest first (as the web's own list), or of the one named.
        var listed = employmentId is { } only && only != Guid.Empty ? [employment.Id] : ownIds;
        var employeeNos = await own.Where(x => listed.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.EmployeeNo, cancellationToken).ConfigureAwait(false);
        var slips = await SlipRows(db.Set<Payslip>().AsNoTracking().Where(s => s.Status == "generated" && listed.Contains(s.EmploymentId)))
            .Take(MyPayRules.PayslipLimit).ToListAsync(cancellationToken).ConfigureAwait(false);
        var resultAccess = await (await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
            .ResolveAsync([.. slips.Select(x => x.Result)], Source, cancellationToken).ConfigureAwait(false);
        bool Sees(int i, string field) => resultAccess[i].Of(field) >= FieldAccessLevel.ReadOnly;

        var early = await EarlySalary.EarlySalaryReads.ReleaseDatesAsync(db, [.. slips.Where(x => x.RunKind == PayRunKinds.EarlySalary).Select(x => x.Slip.PayRunId)], cancellationToken).ConfigureAwait(false);
        var payslips = slips.Select((x, i) =>
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = x.Slip.Id, ["employmentId"] = x.Slip.EmploymentId, ["employeeNo"] = employeeNos.GetValueOrDefault(x.Slip.EmploymentId), ["runNo"] = x.RunNo, ["runKind"] = x.RunKind,
                ["taxYear"] = x.Result.TaxYear, ["periodNo"] = x.Period.PeriodNo, ["startDate"] = x.Period.StartDate, ["endDate"] = x.Period.EndDate, ["paymentDate"] = early.TryGetValue(x.Slip.PayRunId, out var on) ? on : x.Period.PaymentDate, ["provisional"] = x.RunKind == PayRunKinds.EarlySalary,
                ["currencyCode"] = x.CurrencyCode, ["generatedAt"] = x.Slip.GeneratedAt, ["readAt"] = x.Slip.ReadAt, ["version"] = x.Slip.Version,
            };
            if (Sees(i, "net"))
            {
                row["net"] = x.Result.Net;
                shown.Add("hrm.pay_results", "net");
            }

            return row;
        }).ToList();

        // The breakdown of one payslip: the one asked for (any own one) or the newest listed.
        var pick = asked is not null
            ? await SlipRows(db.Set<Payslip>().AsNoTracking().Where(s => s.Id == asked.Id)).FirstAsync(cancellationToken).ConfigureAwait(false)
            : slips.Count > 0 ? slips[0] : null;
        object? breakdown = null;
        if (pick is not null)
        {
            var pickAccess = (await (await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
                .ResolveAsync([pick.Result], Source, cancellationToken).ConfigureAwait(false))[0];
            var showEmployer = (await settings.GetAsync(HrmSettingKeys.HrmPaySlipShowEmployerCost, new SettingContext(pick.Result.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value.ValueKind == JsonValueKind.True;
            breakdown = await BreakdownAsync(pick.Result, pick.Period, pick.Slip.Id, pick.CurrencyCode, pickAccess, showEmployer, shown, cancellationToken).ConfigureAwait(false);
        }

        var salary = await SalaryHistoryAsync(employment, shown, cancellationToken).ConfigureAwait(false);
        var loans = await LoansAsync(employment.Id, shown, cancellationToken).ConfigureAwait(false);
        var claims = await ClaimsAsync(employment.Id, shown, cancellationToken).ConfigureAwait(false);
        var certificates = services.GetService<ITaxCertificateService>() is { } certs ? (await certs.MineAsync(cancellationToken).ConfigureAwait(false)).Body : null;

        var downloadTypes = (await settings.GetAsync(HrmSettingKeys.HrmMobileDownloadAllowedTypes, company, cancellationToken).ConfigureAwait(false)).Value;
        var mobile = new
        {
            cachePayrollMinutes = MyPayRules.Whole((await settings.GetAsync(HrmSettingKeys.HrmMobileCachePayrollMinutes, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value, MyPayRules.CacheMinutesMax),
            idleMaskSeconds = MyPayRules.Whole((await settings.GetAsync(HrmSettingKeys.HrmMobilePayrollIdleMaskSeconds, company, cancellationToken).ConfigureAwait(false)).Value, MyPayRules.IdleSecondsMax),
            downloadAllowed = downloadTypes.ValueKind == JsonValueKind.Array && downloadTypes.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == "pdf"),
        };

        // One access-log row per table whose amounts the answer showed (review S1.68d L3), naming the fields, never the values.
        foreach (var (table, shownFields, rows) in shown.Rows(payslips.Count))
        {
            await accessLog.RecordAsync(table, null, shownFields, "view", rows, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            employeeNo = employment.EmployeeNo,
            asOf = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false),
            amountsHidden = slips.Count > 0 && !Sees(0, "net"),
            employments = employeeNos.Count > 1 ? employeeNos.Select(e => new { employmentId = e.Key, employeeNo = e.Value }).OrderBy(e => e.employeeNo, StringComparer.Ordinal).ToList() : null,
            payslips,
            breakdown,
            salaryHistory = salary,
            loans,
            claims,
            certificates,
            mobile,
        });
    }

    private sealed record SlipRow(Payslip Slip, PayResult Result, PayPeriod Period, string RunNo, string CurrencyCode, string RunKind);

    /// <summary>Payslips with their result, period and run, newest period first.</summary>
    private IQueryable<SlipRow> SlipRows(IQueryable<Payslip> slips) =>
        from s in slips
        join r in db.Set<PayResult>().AsNoTracking() on s.ResultId equals r.Id
        join p in db.Set<PayPeriod>().AsNoTracking() on s.PayPeriodId equals p.Id
        join run in db.Set<PayRun>().AsNoTracking() on s.PayRunId equals run.Id
        orderby p.StartDate descending, s.GeneratedAt descending
        select new SlipRow(s, r, p, run.RunNo, run.CurrencyCode, run.Kind);

    /// <summary>The salary-class fields an answer showed, per table, for the access log.</summary>
    private sealed class Shown
    {
        private readonly SortedDictionary<string, SortedSet<string>> _byTable = new(StringComparer.Ordinal);

        public void Add(string table, string field)
        {
            if (!_byTable.TryGetValue(table, out var set))
            {
                _byTable[table] = set = new SortedSet<string>(StringComparer.Ordinal);
            }

            set.Add(field);
        }

        public IEnumerable<(string Table, IReadOnlyList<string> Fields, int Rows)> Rows(int payslips) =>
            _byTable.Select(x => (x.Key, (IReadOnlyList<string>)[.. x.Value], x.Key == "hrm.pay_results" ? Math.Max(1, payslips) : 1));
    }

    private async Task<object> BreakdownAsync(PayResult result, PayPeriod period, Guid payslipId, string currency, FieldAccessMap access, bool showEmployer, Shown shown, CancellationToken ct)
    {
        var lines = await (from l in db.Set<PayResultLine>().AsNoTracking()
                           join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                           where l.ResultId == result.Id
                           orderby c.PayslipOrder, c.Code
                           select new { Line = l, c.Code, c.Kind, c.NameI18n }).ToListAsync(ct).ConfigureAwait(false);
        var lineAccess = await (await fields.PlanAsync(PayResultLineAccess.Fields, PayResultLineAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            .ResolveAsync([.. lines.Select(l => l.Line)], Source, ct).ConfigureAwait(false);
        var seesTotals = access.Of("net") >= FieldAccessLevel.ReadOnly;
        var byComponent = seesTotals ? await ytd.ByComponentAsync(result, period, ct).ConfigureAwait(false) : [];
        var sections = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.Ordinal) { ["earnings"] = [], ["deductions"] = [], ["employer"] = [], ["others"] = [] };
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (MyPayRules.Section(l.Kind, showEmployer) is not { } section)
            {
                continue;
            }

            var row = new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = l.Code, ["name"] = l.NameI18n.RootElement.Clone(), ["periodStart"] = l.Line.PeriodStart };
            if (lineAccess[i].Of("amount") >= FieldAccessLevel.ReadOnly)
            {
                row["amount"] = l.Line.Amount;
                row["ytd"] = byComponent.GetValueOrDefault(l.Line.ComponentId);
                shown.Add("hrm.pay_result_lines", "amount");
            }

            sections[section].Add(row);
        }

        var view = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["payslipId"] = payslipId, ["taxYear"] = result.TaxYear, ["periodNo"] = period.PeriodNo, ["currencyCode"] = currency, ["paidDays"] = result.PaidDays, ["workedDays"] = result.WorkedDays,
            ["earnings"] = sections["earnings"], ["deductions"] = sections["deductions"], ["employer"] = sections["employer"], ["others"] = sections["others"],
        };
        foreach (var (field, value) in new (string, decimal)[] { ("gross", result.Gross), ("deductions", result.Deductions), ("net", result.Net) })
        {
            if (access.Of(field) >= FieldAccessLevel.ReadOnly)
            {
                view[field == "deductions" ? "totalDeductions" : field] = value;
                shown.Add("hrm.pay_results", field);
            }
        }

        if (showEmployer && access.Of("employer_cost") >= FieldAccessLevel.ReadOnly)
        {
            view["employerCost"] = result.EmployerCost;
            shown.Add("hrm.pay_results", "employer_cost");
        }

        if (seesTotals)
        {
            var totals = await ytd.TotalsAsync(result, period, ct).ConfigureAwait(false);
            view["yearToDate"] = new { gross = totals.Gross, deductions = totals.Deductions, net = totals.Net, taxableIncome = totals.TaxableIncomeYtd, tax = totals.TaxYtd, periods = totals.Periods };
        }

        return view;
    }

    /// <summary>
    /// The revisions of the employment's pay (S1.34b) with their dates and reasons; the gross only under the salary class. Null without <c>hrm.pay.compensation.read</c> in scope or the narrower
    /// <c>hrm.pay.salary_history.read_own</c> (R-3265), which says nothing of a revision that has not begun, neither the revision nor the last day of the one before it (R-3610), and no reason of a revision
    /// (R-3616): the person learns of these from the company, not from this list.
    /// </summary>
    private async Task<object?> SalaryHistoryAsync(Employment employment, Shown shown, CancellationToken ct)
    {
        var whole = await permissions.HasPermissionAsync(PayPermissions.CompensationRead, ct).ConfigureAwait(false)
            && await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, PayPermissions.CompensationRead, Source, ct).ConfigureAwait(false);
        if (!whole && !(await permissions.HasPermissionAsync(PayPermissions.SalaryHistoryOwn, ct).ConfigureAwait(false)
            && await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, PayPermissions.SalaryHistoryOwn, Source, ct).ConfigureAwait(false)))
        {
            return null;
        }

        var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var rows = await CompensationPlanner.Live(db.Set<CompensationAssignment>().AsNoTracking()).Where(a => a.EmploymentId == employment.Id && (whole || a.ValidFrom <= today)).OrderByDescending(a => a.ValidFrom).ToListAsync(ct).ConfigureAwait(false);
        var plan = whole
            ? await fields.PlanAsync(CompensationAssignmentAccess.Fields, CompensationAssignmentAccess.Scope, "read", Source, ct).ConfigureAwait(false)
            : await fields.PlanAsync(HrmFieldResources.SalaryHistory, CompensationAssignmentAccess.Scope, "read_own", Source, ct).ConfigureAwait(false);
        var access = await plan.ResolveAsync(rows, Source, ct).ConfigureAwait(false);
        var eventIds = rows.Select(r => r.EventId).ToList();
        var reasons = await db.Set<EmploymentEvent>().AsNoTracking().Where(e => eventIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.ReasonCode, ct).ConfigureAwait(false);
        return rows.Select((a, i) =>
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["validFrom"] = a.ValidFrom, ["validTo"] = whole || a.ValidTo <= today ? a.ValidTo : null, ["current"] = a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today), ["currencyCode"] = a.CurrencyCode,
                ["reasonCode"] = whole ? reasons.GetValueOrDefault(a.EventId) : null,
            };
            if (access[i].Of("gross_amount") >= FieldAccessLevel.ReadOnly && a.GrossAmount is { } gross)
            {
                row["grossAmount"] = gross;
                shown.Add("hrm.compensation_assignments", "gross_amount");
            }

            return row;
        }).ToList();
    }

    /// <summary>The employment's loans and advances (S1.41), newest first, with the installments left and the next one due; principal and balance only under the salary class.</summary>
    private async Task<object?> LoansAsync(Guid employmentId, Shown shown, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(LoanPermissions.LoansRead, ct).ConfigureAwait(false))
        {
            return null;
        }

        var query = await scope.ApplyAsync(db.Set<Loan>().AsNoTracking().Where(l => l.EmploymentId == employmentId), LoanAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var loans = await query.OrderByDescending(l => l.CreatedAt).Take(MyPayRules.LoanLimit).ToListAsync(ct).ConfigureAwait(false);
        var ids = loans.Select(l => l.Id).ToList();
        var typeIds = loans.Select(l => l.LoanTypeId).Distinct().ToList();
        var types = await db.Set<LoanType>().AsNoTracking().Where(t => typeIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct).ConfigureAwait(false);
        var open = await (from i in db.Set<LoanInstallment>().AsNoTracking()
                          join p in db.Set<PayPeriod>().AsNoTracking() on i.PayPeriodId equals p.Id
                          where ids.Contains(i.LoanId) && OpenInstallment.Contains(i.Status)
                          select new { i.LoanId, p.EndDate }).ToListAsync(ct).ConfigureAwait(false);
        var ledger = await db.Set<LoanTransaction>().AsNoTracking().Where(t => ids.Contains(t.LoanId)).ToListAsync(ct).ConfigureAwait(false);
        var loanAccess = await (await fields.PlanAsync(LoanAccess.Fields, LoanAccess.Scope, "read", Source, ct).ConfigureAwait(false)).ResolveAsync(loans, Source, ct).ConfigureAwait(false);
        var txAccess = await (await fields.PlanAsync(LoanTransactionAccess.Fields, LoanTransactionAccess.Scope, "read", Source, ct).ConfigureAwait(false)).ResolveAsync(ledger, Source, ct).ConfigureAwait(false);
        var txHidden = ledger.Select((t, i) => (t, i)).Where(x => txAccess[x.i].Of("amount") < FieldAccessLevel.ReadOnly).Select(x => x.t.LoanId).ToHashSet();
        return loans.Select((l, i) =>
        {
            var type = types.GetValueOrDefault(l.LoanTypeId);
            var left = open.Where(o => o.LoanId == l.Id).Select(o => o.EndDate).OrderBy(d => d).ToList();
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = l.Id, ["loanNo"] = l.LoanNo, ["status"] = l.Status, ["kind"] = type?.Kind, ["typeCode"] = type?.Code, ["typeName"] = type?.NameI18n.RootElement.Clone(),
                ["currencyCode"] = l.CurrencyCode, ["installments"] = l.Installments, ["installmentsLeft"] = left.Count, ["nextDue"] = left.Count > 0 ? left[0] : null, ["disbursedOn"] = l.DisbursedOn,
            };
            if (loanAccess[i].Of("principal") >= FieldAccessLevel.ReadOnly)
            {
                row["principal"] = l.Principal;
                shown.Add("hrm.loans", "principal");
            }

            if (!txHidden.Contains(l.Id))
            {
                row["balance"] = ledger.Where(t => t.LoanId == l.Id).Sum(t => t.Amount);
                shown.Add("hrm.loan_transactions", "amount");
            }

            return row;
        }).ToList();
    }

    /// <summary>The employment's expense claims (S1.42), newest first, with their payment state; amounts only under the salary class.</summary>
    private async Task<object?> ClaimsAsync(Guid employmentId, Shown shown, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(ExpensePermissions.Read, ct).ConfigureAwait(false))
        {
            return null;
        }

        var query = await scope.ApplyAsync(db.Set<ExpenseClaim>().AsNoTracking().Where(c => c.EmploymentId == employmentId), ExpenseClaimAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var claims = await query.OrderByDescending(c => c.CreatedAt).Take(MyPayRules.ClaimLimit).ToListAsync(ct).ConfigureAwait(false);
        var access = await (await fields.PlanAsync(ExpenseClaimAccess.Fields, ExpenseClaimAccess.Scope, "read", Source, ct).ConfigureAwait(false)).ResolveAsync(claims, Source, ct).ConfigureAwait(false);
        return claims.Select((c, i) =>
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = c.Id, ["claimNo"] = c.ClaimNo, ["title"] = c.Title, ["status"] = c.Status, ["paymentStatus"] = c.PaymentStatus, ["reimburseVia"] = c.ReimburseVia,
                ["currencyCode"] = c.CurrencyCode, ["submittedAt"] = c.SubmittedAt, ["reimbursedAt"] = c.ReimbursedAt,
            };
            if (access[i].Of("total_amount") >= FieldAccessLevel.ReadOnly)
            {
                row["totalAmount"] = c.TotalAmount;
                shown.Add("hrm.expense_claims", "total_amount");
            }

            if (access[i].Of("approved_total") >= FieldAccessLevel.ReadOnly)
            {
                row["approvedTotal"] = c.ApprovedTotal;
                row["companyPaidTotal"] = c.CompanyPaidTotal; // S1.75d: what the company paid to the card issuer and the advance used are not paid again
                row["advanceAppliedTotal"] = c.AdvanceAppliedTotal;
                shown.Add("hrm.expense_claims", "approved_total");
            }

            return row;
        }).ToList();
    }
}
