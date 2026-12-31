using System.Globalization;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Leave;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Settlements;
using Erp.Hrm.Infrastructure.Policies;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Leave.Reports;

/// <summary>
/// The leave liability value (R-199, R-502). The people and balances are the rows of the balance summary report (same permission, filters and data scope, so a count equals its list);
/// each person's units that the leave policy lets be paid out are valued by <see cref="LeaveValuation"/>, i.e. the S1.43 leave encashment formula over the <c>final_settlement</c>
/// policy and the wage in force today. No rule of its own. Salary class (GHR-06): the money of a person shows only when the caller may read <c>gross_amount</c> of that person's
/// compensation; the totals show only when it holds for everyone valued (no partial figure), and a shown amount is access-logged (FR-KRN-AUD-02). Reads only.
/// </summary>
internal sealed class LeaveLiabilityService(
    HrmDbContext db,
    IServiceProvider services,
    ILeaveReportService report,
    IClock clock,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    EmploymentApplier applier) : ILeaveLiabilityService
{
    /// <summary>An engineering limit, not a business rule: a filter with more people than this is not valued at once (the answer says so; narrow the filter).</summary>
    public const int MostPeople = 5000;
    public const int MostRows = 500;
    public const int DefaultRows = 100;
    private const int Page = 500;

    private DbContextScopeSource Source => new(db);

    private sealed record Person(Guid EmploymentId, Guid CompanyId, string EmployeeNo, string Name, List<Balance> Balances);

    private sealed record Balance(Guid LeaveTypeId, string Code, string Unit, int Year, decimal Quantity);

    private sealed record Valued(Person Person, LeaveEmployeeValue Value, bool CanSee);

    public async Task<PeopleResult> RunAsync(LeaveReportQuery query, int? limit, int? offset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(LeavePermissions.ReportsRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (report is LeaveReportService balances && await balances.QuantitiesClosedAsync(ct).ConfigureAwait(false))
        {
            // R-3205: the value is worked out from quantities the person may not read.
            return new PeopleResult(PeopleOutcome.Done, Body: new { code = Code, items = Array.Empty<object>(), more = false, next = (int?)null, total = (int?)null, summary = new { tooLarge = false, notAvailable = true } });
        }

        var people = new Dictionary<Guid, Person>();
        IReadOnlyList<string> names = [];
        var at = 0;
        while (true)
        {
            var page = await report.ReadRowsAsync(LeaveReportCodes.BalanceSummary, query, at, Page, ct).ConfigureAwait(false);
            if (page is null)
            {
                return PeopleResult.Forbidden();
            }

            names = page.Value.Shown;
            foreach (var row in page.Value.Rows)
            {
                var id = row["employmentId"]!.GetValue<Guid>();
                if (!people.TryGetValue(id, out var person))
                {
                    person = new Person(id, row["companyId"]!.GetValue<Guid>(), row["employeeNo"]!.GetValue<string>(), Name(row), []);
                    people[id] = person;
                }

                person.Balances.Add(new Balance(row["leaveTypeId"]!.GetValue<Guid>(), row["leaveTypeCode"]!.GetValue<string>(), row["unit"]!.GetValue<string>(), row["leaveYear"]!.GetValue<int>(), row["balance"]!.GetValue<decimal>()));
            }

            if (people.Count > MostPeople)
            {
                return new PeopleResult(PeopleOutcome.Done, Body: new { code = Code, items = Array.Empty<object>(), more = false, next = (int?)null, total = (int?)null, summary = new { tooLarge = true, mostPeople = MostPeople } });
            }

            if (page.Value.Next is not { } next)
            {
                break;
            }

            at = next;
        }

        var resolver = PolicyResolver.For(db, services);
        var facts = new SettlementFacts(db, resolver);
        var leavePolicies = new LeavePolicyReader(resolver);
        var today = new Dictionary<Guid, DateOnly>();
        var valued = new List<Valued>();
        foreach (var person in people.Values.OrderBy(p => p.EmployeeNo, StringComparer.Ordinal).ThenBy(p => p.EmploymentId))
        {
            if (!today.TryGetValue(person.CompanyId, out var day))
            {
                day = await applier.TodayAsync(person.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
                today[person.CompanyId] = day;
            }

            valued.Add(new Valued(person, await ValueAsync(person, day, facts, leavePolicies, ct).ConfigureAwait(false), false));
        }

        var shown = await CanSeeAsync(valued, today, ct).ConfigureAwait(false);
        var withMoney = valued.Where(v => v.Value.Status == LeaveEmployeeValue.Valued).ToList();
        var amountsShown = withMoney.All(v => shown.Contains(v.Person.EmploymentId));
        if (withMoney.Count > 0 && withMoney.Any(v => shown.Contains(v.Person.EmploymentId)))
        {
            await accessLog.RecordAsync("hrm.compensation_assignments", null, ["leave_liability.amount"], "view", withMoney.Count(v => shown.Contains(v.Person.EmploymentId)), ct).ConfigureAwait(false);
        }

        var take = Math.Clamp(limit ?? DefaultRows, 1, MostRows);
        var skip = Math.Max(0, offset ?? 0);
        if (names.Count > 0 && valued.Count > skip)
        {
            await accessLog.RecordAsync(PersonAccess.Fields.Resource, null, [.. names], "view", Math.Min(take, valued.Count - skip), ct).ConfigureAwait(false); // the names of the page, as the report behind it (R-3350)
        }

        var items = valued.Skip(skip).Take(take).Select(v => Item(v, shown.Contains(v.Person.EmploymentId))).ToList();
        var allValues = valued.Select(v => v.Value).ToList();
        var payable = valued.SelectMany(v => v.Value.Payouts).GroupBy(p => (p.LeaveTypeCode, p.Unit)).OrderBy(g => g.Key.LeaveTypeCode, StringComparer.Ordinal)
            .Select(g => new { code = g.Key.LeaveTypeCode, unit = g.Key.Unit, balance = Num(g.Sum(p => p.Balance)), payable = Num(g.Sum(p => p.Units)) }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            code = Code,
            items,
            more = skip + take < valued.Count,
            next = skip + take < valued.Count ? skip + take : (int?)null,
            total = valued.Count,
            summary = new
            {
                tooLarge = false,
                people = valued.Count,
                valued = allValues.Count(v => v.Status == LeaveEmployeeValue.Valued),
                notPayable = allValues.Count(v => v.Status == LeaveEmployeeValue.NotPayable),
                cannotValue = allValues.Count(v => v.Status == LeaveEmployeeValue.CannotValue),
                amountsShown,
                totals = amountsShown ? LeaveValuation.TotalsByCurrency(allValues).Select(t => new { currencyCode = t.Currency, amount = Num(t.Amount) }).ToList() : null,
                byType = payable,
            },
        });
    }

    public const string Code = LeaveLiabilityReport.Code;

    private async Task<LeaveEmployeeValue> ValueAsync(Person person, DateOnly day, SettlementFacts facts, LeavePolicyReader leavePolicies, CancellationToken ct)
    {
        var leave = await leavePolicies.AtAsync(person.EmploymentId, day, ct).ConfigureAwait(false);
        var payouts = new List<LeavePayout>();
        var noPolicy = new List<string>();
        foreach (var b in person.Balances.Where(b => b.Quantity > 0m).OrderBy(b => b.Code, StringComparer.Ordinal))
        {
            var decision = LeaveEncashmentRules.Decide(leave?.For(b.Code), b.Quantity);
            if (decision.Case == EncashmentCase.NoRule)
            {
                noPolicy.Add(b.Code);
            }

            payouts.Add(new LeavePayout(b.LeaveTypeId, b.Code, b.Unit, b.Year, b.Quantity, decision.Units, decision.Why));
        }

        var policy = await facts.PolicyAsync(person.EmploymentId, day, ct).ConfigureAwait(false);
        var (currency, parts) = payouts.Any(p => p.Units > 0m) ? await facts.WageAsync(person.EmploymentId, day, ct).ConfigureAwait(false) : (null, []);
        var other = await Payroll.Engine.PeriodRates.OtherCurrencyAsync(db, person.EmploymentId, day, currency, ct).ConfigureAwait(false) is not null;
        return LeaveValuation.Value(new LeaveEncashmentFrozen(policy.Code, policy.VersionId, policy.Rule, policy.Problem, payouts, null, currency, parts), noPolicy, other);
    }

    /// <summary>The employments whose compensation row in force the caller may read with <c>gross_amount</c> readable (the salary class; GHR-06).</summary>
    private async Task<HashSet<Guid>> CanSeeAsync(List<Valued> valued, Dictionary<Guid, DateOnly> today, CancellationToken ct)
    {
        var result = new HashSet<Guid>();
        var ids = valued.Where(v => v.Value.Status == LeaveEmployeeValue.Valued).Select(v => v.Person).ToList();
        if (ids.Count == 0)
        {
            return result;
        }

        var plan = await fields.PlanAsync(CompensationAssignmentAccess.Fields, CompensationAssignmentAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        foreach (var chunk in ids.Chunk(Page))
        {
            var keys = chunk.Select(p => p.EmploymentId).ToList();
            var rows = await db.Set<CompensationAssignment>().AsNoTracking().Where(a => keys.Contains(a.EmploymentId)).ToListAsync(ct).ConfigureAwait(false);
            var allowed = new List<CompensationAssignment>();
            foreach (var person in chunk)
            {
                var day = today[person.CompanyId];
                var row = rows.Where(a => a.EmploymentId == person.EmploymentId && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day)).OrderByDescending(a => a.ValidFrom).FirstOrDefault();
                if (row is not null && await scope.AllowsAsync(row, CompensationAssignmentAccess.Scope, "read", Source, ct).ConfigureAwait(false))
                {
                    allowed.Add(row);
                }
            }

            if (allowed.Count == 0)
            {
                continue;
            }

            var resolved = await plan.ResolveAsync(allowed, Source, ct).ConfigureAwait(false);
            for (var i = 0; i < allowed.Count; i++)
            {
                if (resolved[i].Of("gross_amount") >= FieldAccessLevel.ReadOnly)
                {
                    result.Add(allowed[i].EmploymentId);
                }
            }
        }

        return result;
    }

    private static object Item(Valued v, bool canSee) => new
    {
        employmentId = v.Person.EmploymentId,
        employeeNo = v.Person.EmployeeNo,
        name = v.Person.Name,
        status = v.Value.Status,
        reasonKey = v.Value.ReasonKey,
        currencyCode = v.Value.CurrencyCode,
        amount = v.Value.Status == LeaveEmployeeValue.Valued && canSee ? Num(v.Value.Amount!.Value) : null,
        units = v.Value.Payouts.Select(p => new { code = p.LeaveTypeCode, unit = p.Unit, balance = Num(p.Balance), payable = Num(p.Units) }).ToList(),
    };

    private static string Name(JsonObject row) => string.Join(' ', new[] { row["firstName"]?.GetValue<string>(), row["lastName"]?.GetValue<string>() }.Where(s => !string.IsNullOrEmpty(s)));

    private static string Num(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}
