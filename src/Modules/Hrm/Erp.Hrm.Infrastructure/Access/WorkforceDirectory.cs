using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Contracts.Access;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Hrm.Infrastructure.Access;

/// <summary>
/// The HR module's answers to the kernel's data-scope questions (slice S1.06 Q3, CR-018), read from hrm.employments and
/// the effective-dated hrm.employment_assignments of the bound customer. Only ids leave the module.
/// </summary>
internal sealed class WorkforceDirectory(ITenantConnectionProvider tenant) : IWorkforceDirectory
{
    // An assignment is valid on a date when valid_from <= date < valid_to (open end allowed), the eff trait's '[)' range.
    private const string ValidOn = "a.valid_from <= $2 and (a.valid_to is null or a.valid_to > $2)";

    public async Task<WorkforcePosition> PositionOfUserAsync(Guid userId, DateOnly asOf, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var employments = new List<Guid>();
        var persons = new HashSet<Guid>();
        await using (var command = Command(connection, "select e.id, e.person_id from hrm.employments e where e.user_ref = $1 and e.status <> 'cancelled' order by e.id", userId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                employments.Add(reader.GetGuid(0));
                persons.Add(reader.GetGuid(1));
            }
        }

        var units = employments.Count == 0
            ? []
            : await IdsAsync(connection, $"select distinct a.org_unit_id from hrm.employment_assignments a where a.employment_id = any($1) and {ValidOn}", cancellationToken, employments.ToArray(), asOf).ConfigureAwait(false);
        return new WorkforcePosition(employments, [.. persons], units);
    }

    public Task<IReadOnlyList<Guid>> DirectReportsAsync(IReadOnlyCollection<Guid> managerEmploymentIds, DateOnly asOf, CancellationToken cancellationToken) =>
        QueryAsync($"select distinct a.employment_id from hrm.employment_assignments a where a.manager_employment_id = any($1) and {ValidOn}", managerEmploymentIds, asOf, cancellationToken);

    public Task<IReadOnlyList<Guid>> InOrgUnitsAsync(IReadOnlyCollection<Guid> orgUnitIds, DateOnly asOf, CancellationToken cancellationToken) =>
        QueryAsync($"select distinct a.employment_id from hrm.employment_assignments a where a.org_unit_id = any($1) and {ValidOn}", orgUnitIds, asOf, cancellationToken);

    public Task<IReadOnlyList<Guid>> InBranchesAsync(IReadOnlyCollection<Guid> branchIds, DateOnly asOf, CancellationToken cancellationToken) =>
        QueryAsync($"select distinct a.employment_id from hrm.employment_assignments a where a.branch_id = any($1) and {ValidOn}", branchIds, asOf, cancellationToken);

    public Task<IReadOnlyList<Guid>> InCompaniesAsync(IReadOnlyCollection<Guid> companyIds, CancellationToken cancellationToken) =>
        QueryAsync("select e.id from hrm.employments e where e.company_id = any($1)", companyIds, null, cancellationToken);

    public Task<IReadOnlyList<Guid>> PersonsOfAsync(IReadOnlyCollection<Guid> employmentIds, CancellationToken cancellationToken) =>
        QueryAsync("select distinct e.person_id from hrm.employments e where e.id = any($1)", employmentIds, null, cancellationToken);

    private async Task<IReadOnlyList<Guid>> QueryAsync(string sql, IReadOnlyCollection<Guid> ids, DateOnly? asOf, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return asOf is { } date
            ? await IdsAsync(connection, sql, cancellationToken, ids.ToArray(), date).ConfigureAwait(false)
            : await IdsAsync(connection, sql, cancellationToken, ids.ToArray()).ConfigureAwait(false);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken) =>
        (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

    private static async Task<IReadOnlyList<Guid>> IdsAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params object[] values)
    {
        await using var command = Command(connection, sql, values);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params object[] values)
    {
#pragma warning disable CA2100 // constant SQL text; every value is a parameter
        var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(value switch
            {
                Guid[] ids => new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = ids },
                DateOnly date => new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Date, Value = date },
                _ => new NpgsqlParameter { Value = value },
            });
        }

        return command;
    }
}

/// <summary>Registers the HR module's access-control services (slice S1.06).</summary>
public static class HrmAccessServices
{
    public static IServiceCollection AddHrmAccess(this IServiceCollection services)
    {
        services.AddScoped<IWorkforceDirectory, WorkforceDirectory>();
        services.AddScoped<IExplainableRecord, ExplainableEmployment>(); // G26 (B117): an employee is known by the number, a case is not
        services.AddScoped<IExplainableRecord, ExplainablePerson>();
        services.AddScoped<Erp.Kernel.Contracts.Metadata.ICustomReferenceResolver, EmployeeReferenceResolver>(); // S1.15b: employee custom fields
        services.AddSingleton(HrmFieldResources.Copies); // R-3202
        services.AddSingleton(LeaverRights.List); // G24 (R-3861): what a person who left may still read, of their own
        services.AddSingleton(HrmSupportReadable.List); // S1.63b (R-762): what a support grant's hrm area may read
        // S1.74a2 (FR-ADM-SEC-04, R-1380): the HR columns a field-key rotation re-encrypts (purpose = schema.table.column). Case notes are left out: their
        // ciphertext is inside the case's hash chain (S1.72a), so re-encrypting them would break it; they stay readable under their version.
        // Helpdesk messages and rating comments are append-only and are left out too (accepted risk, R-1608).
        services.AddSingleton(new Erp.Kernel.Contracts.Access.FieldKeyColumns("hrm",
        [
            "hrm.person_identifiers.value", "hrm.person_relations.identifier", "hrm.candidates.national_id", "hrm.reference_checks.subject_contact",
            "hrm.employee_bank_accounts.account_number", "hrm.employee_bank_accounts.iban", "hrm.employment_statutory_registrations.registration_no",
            "hrm.payslip_passwords.secret", "hrm.payment_lines.account_number", "hrm.payment_lines.iban", "hrm.cases.summary", "hrm.location_evidence.position",
            "hrm.geo_fences.geometry", "hrm.tasks.assigned_point", "hrm.field_duty_assignments.area_point",
            "hrm.survey_holds.answers", "hrm.survey_holds.segment", "hrm.poll_holds.choices", "hrm.assets.serial", "hrm.trail_points.position",
        ])
        {
            NeverChanged =
            [
                "hrm.location_evidence.position", "hrm.trail_points.position", // their rows only ever lose the position (hrm.tg_location_evidence_purge, hrm.tg_trail_points_rules)
                "hrm.payment_lines.account_number", "hrm.payment_lines.iban", // the account of a payment line never changes (hrm.tg_payment_lines_immutable)
                "hrm.geo_fences.geometry", // a boundary never changes, a new version is added (hrm.tg_geo_fences_rules)
            ],
        });
        // X1 (CR-247, R-3332; FR-HRM-PRV-05): positions, map cells and routes of other people, the evidence of field tasks and the proof files of punches outside the rules.
        services.AddSingleton(new Erp.Kernel.Contracts.Access.EvidenceLooks("hrm", ["hrm.location_evidence", "hrm.trail_points"], ["position", "grid_cell", "route"],
            [Contracts.Tasks.TaskNames.OwnerType, Contracts.Attendance.LocationNames.ExceptionOwnerType]) { CountsOnly = [";precision=" + Attendance.Location.LocationSimulator.Precision] });
        return services;
    }
}

/// <summary>An employee named by the employee number (G26, B117, R-3926): that somebody works here is no secret among colleagues; nothing else of the record is told.</summary>
internal sealed class ExplainableEmployment(ITenantConnectionProvider tenant) : IExplainableRecord
{
    public string Resource => "hrm.employments";

    public Task<Guid?> FindAsync(Guid companyId, string number, CancellationToken cancellationToken) => EmployeeNumber.FindAsync(tenant, "id", companyId, number, cancellationToken);
}

/// <summary>The person behind an employee number.</summary>
internal sealed class ExplainablePerson(ITenantConnectionProvider tenant) : IExplainableRecord
{
    public string Resource => "hrm.persons";

    public Task<Guid?> FindAsync(Guid companyId, string number, CancellationToken cancellationToken) => EmployeeNumber.FindAsync(tenant, "person_id", companyId, number, cancellationToken);
}

file static class EmployeeNumber
{
    public static async Task<Guid?> FindAsync(ITenantConnectionProvider tenant, string column, Guid companyId, string number, CancellationToken cancellationToken)
    {
        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // the column is one of the two constants above
        await using var command = new NpgsqlCommand($"select {column} from hrm.employments where company_id = $1 and lower(employee_no) = lower($2) and status <> 'cancelled'", connection);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = companyId });
        command.Parameters.Add(new NpgsqlParameter { Value = number });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as Guid?;
    }
}
