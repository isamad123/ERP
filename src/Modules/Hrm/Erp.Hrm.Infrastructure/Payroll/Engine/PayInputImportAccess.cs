using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Engine;

/// <summary>
/// Who reads the rows of somebody else's file of one-time pay inputs (review S1.86 M2; GHR-06): exactly the people whom the inputs page shows an input of that employee with its amount, that is the
/// permission <c>hrm.pay_inputs.read</c>, the data scope and the salary class, employee by employee. A row that names nobody who can be found is not shown.
/// </summary>
internal sealed class PayInputImportAccess(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields) : IModuleImportRowAccess
{
    public string Code => PayInputImportWriter.TypeCode;

    public string Resource => PayInputAccess.Scope.Resource;

    public IReadOnlyList<string> Fields { get; } = ["amount"];

    public async Task<IReadOnlyList<bool>> MayReadAsync(IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var answer = new bool[rows.Count];
        if (rows.Count == 0 || !await permissions.HasPermissionAsync(Resource + ".read", cancellationToken).ConfigureAwait(false))
        {
            return answer;
        }

        var source = new DbContextScopeSource(db);
        var companies = (await db.Database.SqlQuery<CompanyCode>($"select id as \"Id\", lower(code) as \"Code\" from org.companies where not is_deleted").ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(c => c.Code, c => c.Id, StringComparer.Ordinal);
        var numbers = rows.Select(r => r.GetValueOrDefault("employee_no")).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var people = (await db.Set<Employment>().AsNoTracking().Where(e => numbers.Contains(e.EmployeeNo)).Select(e => new { e.Id, e.CompanyId, e.EmployeeNo }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(e => (e.CompanyId, e.EmployeeNo), e => e.Id);
        var probes = new List<(int Row, PayInput Input)>();
        for (var i = 0; i < rows.Count; i++)
        {
#pragma warning disable CA1308 // the code is compared as the database compares it: lower case
            if (rows[i].GetValueOrDefault("company")?.ToLowerInvariant() is { } code && companies.TryGetValue(code, out var company)
#pragma warning restore CA1308
                && rows[i].GetValueOrDefault("employee_no") is { } number && people.TryGetValue((company, number), out var employment))
            {
                probes.Add((i, new PayInput { CompanyId = company, EmploymentId = employment, CurrencyCode = string.Empty, SourceType = string.Empty, Status = "pending" }));
            }
        }

        if (probes.Count == 0)
        {
            return answer;
        }

        var plan = await fields.PlanAsync(PayInputAccess.Fields, PayInputAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false);
        var levels = await plan.ResolveAsync([.. probes.Select(p => p.Input)], source, cancellationToken).ConfigureAwait(false);
        var covered = new Dictionary<Guid, bool>();
        for (var i = 0; i < probes.Count; i++)
        {
            var input = probes[i].Input;
            if (!covered.TryGetValue(input.EmploymentId, out var allowed))
            {
                covered[input.EmploymentId] = allowed = await scope.AllowsAsync(input, PayInputAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false);
            }

            answer[probes[i].Row] = allowed && levels[i].Of("amount") >= FieldAccessLevel.ReadOnly;
        }

        return answer;
    }

    private sealed record CompanyCode(Guid Id, string Code);
}
