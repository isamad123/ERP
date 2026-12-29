using System.Linq.Expressions;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Leave.Reports;
using Erp.Hrm.Infrastructure.Policies;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Leave;

/// <summary>
/// "This leave year" for a list of many people (R-3221): a balance row counts when its leave year is the one in force on the company's day for its company and leave type. The rule of one person is
/// <see cref="LeaveYearSetting.YearAsync"/> (the month the person's leave policy gives the type, else the company's); this asks the same for everybody at once. A leave year need not begin in January, so
/// nothing that shows balances ever takes the calendar year of today for it.
/// </summary>
internal sealed class LeaveYearsInForce(HrmDbContext db, PolicyTypeCatalog types, IServiceProvider services, LeaveYearSetting years, EmploymentApplier applier, IClock clock)
{
    /// <summary>One company: its leave year, and the people whose policy gives a leave type another one.</summary>
    private sealed record CompanyYear(Guid Company, int Year, IReadOnlyList<(Guid Type, int Year, List<Guid> People)> Others);

    /// <summary>The condition on the rows of the balance view, for one company or for every company of the customer (the caller's data scope is applied beside it).</summary>
    public async Task<Expression<Func<LeaveBalanceRow, bool>>> RowsAsync(Guid? companyId, CancellationToken ct)
    {
        var found = await FindAsync(companyId, ct).ConfigureAwait(false);
        Expression<Func<LeaveBalanceRow, bool>> rows = r => false;
        foreach (var same in found.Where(c => c.Others.Count == 0).GroupBy(c => c.Year))
        {
            var (year, ids) = (same.Key, same.Select(c => c.Company).ToList());
            rows = Or(rows, r => r.LeaveYear == year && ids.Contains(r.CompanyId));
        }

        foreach (var c in found.Where(c => c.Others.Count > 0))
        {
            var (company, year) = (c.Company, c.Year);
            var special = c.Others.Select(o => o.Type).Distinct().ToList();
            rows = Or(rows, r => r.CompanyId == company && r.LeaveYear == year && !special.Contains(r.LeaveTypeId));
            foreach (var type in special)
            {
                var elsewhere = c.Others.Where(o => o.Type == type).SelectMany(o => o.People).ToList();
                rows = Or(rows, r => r.CompanyId == company && r.LeaveYear == year && r.LeaveTypeId == type && !elsewhere.Contains(r.EmploymentId));
            }

            foreach (var (type, other, people) in c.Others)
            {
                rows = Or(rows, r => r.CompanyId == company && r.LeaveYear == other && r.LeaveTypeId == type && people.Contains(r.EmploymentId));
            }
        }

        return rows;
    }

    /// <summary>The leave years in force themselves: what a list without a row is about.</summary>
    public async Task<IReadOnlyList<int>> YearsAsync(Guid? companyId, CancellationToken ct) =>
        [.. (await FindAsync(companyId, ct).ConfigureAwait(false)).Select(c => c.Year).Distinct().Order()];

    private async Task<List<CompanyYear>> FindAsync(Guid? companyId, CancellationToken ct)
    {
        var companies = companyId is { } one ? [one] : await db.Set<LeaveType>().AsNoTracking().Select(t => t.CompanyId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var found = new List<CompanyYear>();
        foreach (var company in companies)
        {
            found.Add(await CompanyAsync(company, ct).ConfigureAwait(false));
        }

        return found;
    }

    private async Task<CompanyYear> CompanyAsync(Guid company, CancellationToken ct)
    {
        var today = await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
        var year = LeaveYears.Of(today, await years.StartMonthAsync(company, ct).ConfigureAwait(false)).Year;
        var type = types.Find(LeavePolicy.PolicyType)!;
        var set = await PolicyResolver.For(db, services).SetAsync(type, company, today, ct).ConfigureAwait(false);

        // The versions in force that put a leave type into another year than the company's today: usually none, and nobody's policy has to be worked out.
        var others = new Dictionary<Guid, List<(Guid Type, int Year)>>();
        List<KeyValuePair<Guid, string>>? leaveTypes = null;
        foreach (var version in set.Versions.Values)
        {
            var (rules, problems) = LeavePolicy.Parse(version.Parameters.RootElement);
            var moved = problems.Count > 0 ? [] : rules.Where(r => r.Value.YearStartMonth is { } month && LeaveYears.Of(today, month).Year != year).ToList();
            if (moved.Count > 0)
            {
                leaveTypes ??= await db.Set<LeaveType>().AsNoTracking().Where(t => t.CompanyId == company).Select(t => new KeyValuePair<Guid, string>(t.Id, t.Code)).ToListAsync(ct).ConfigureAwait(false);
                others[version.Id] = [.. moved.SelectMany(m => leaveTypes.Where(t => string.Equals(t.Value, m.Key, StringComparison.OrdinalIgnoreCase))
                    .Select(t => (t.Key, LeaveYears.Of(today, m.Value.YearStartMonth!.Value).Year)))];
            }
        }

        if (others.Count == 0)
        {
            return new CompanyYear(company, year, []);
        }

        var statuses = await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company).Select(e => e.Status).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var people = await PolicyAttributeReader.CompanyAttributesAsync(db, company, statuses, today, ct).ConfigureAwait(false);
        var by = new Dictionary<(Guid Type, int Year), List<Guid>>();
        foreach (var (employment, who) in people)
        {
            if (PolicyResolver.Decide(type, who, today, set).Policy is { } match && others.TryGetValue(match.VersionId, out var moved))
            {
                foreach (var key in moved)
                {
                    if (!by.TryGetValue(key, out var list))
                    {
                        by[key] = list = [];
                    }

                    list.Add(employment);
                }
            }
        }

        return new CompanyYear(company, year, [.. by.Select(b => (b.Key.Type, b.Key.Year, b.Value))]);
    }

    private static Expression<Func<LeaveBalanceRow, bool>> Or(Expression<Func<LeaveBalanceRow, bool>> a, Expression<Func<LeaveBalanceRow, bool>> b) =>
        Expression.Lambda<Func<LeaveBalanceRow, bool>>(Expression.OrElse(a.Body, new Swap(b.Parameters[0], a.Parameters[0]).Visit(b.Body)), a.Parameters[0]);

    private sealed class Swap(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
