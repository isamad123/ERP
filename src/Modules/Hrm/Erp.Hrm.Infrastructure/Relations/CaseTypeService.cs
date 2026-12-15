using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// Case types (slice S1.72a Build item 1; FR-HRM-ERL-01, -02; R-1191). Managed with <c>hrm.case_types.manage</c> within the company's scope. A version never changes
/// (database rule <c>hrm.tg_case_types_rules</c>): a change is a new version, the earlier one is superseded, and a case keeps the version it was opened with. Stage
/// deadlines are parameters with no default (AS-4); the type holds no statutory timeline. An employee reads only the raisable types of their own company, without
/// the routing (who takes cases in is not shown).
/// </summary>
internal sealed class CaseTypeService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope) : ICaseTypeService
{
    public const string Duplicate = "errors.hrm.case_type.duplicate";
    public const string NotActive = "errors.hrm.case_type.not_active";
    public const string Stale = "errors.data.concurrency";

    private static readonly string[] Current = ["active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid? companyId, bool includeRetired, CancellationToken cancellationToken)
    {
        if (companyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await MayManageAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await db.Set<CaseType>().AsNoTracking().Where(t => t.CompanyId == company && (t.Status == "active" || (includeRetired && t.Status == "retired")))
            .OrderBy(t => t.Code).ThenBy(t => t.VersionNo).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(Body).ToList() });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await db.Set<CaseType>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        return row is null || !await MayManageAsync(row.CompanyId, cancellationToken).ConfigureAwait(false)
            ? PeopleResult.NotFound
            : new PeopleResult(PeopleOutcome.Done, Body: Body(row));
    }

    public async Task<PeopleResult> RaisableAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CasePermissions.Raise, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var companies = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && Current.Contains(e.Status)).Select(e => e.CompanyId).Distinct()
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var kinds = CaseKinds.RaisedByEmployees.ToList();
        var rows = await db.Set<CaseType>().AsNoTracking()
            .Where(t => companies.Contains(t.CompanyId) && t.Status == "active" && t.EmployeeMayRaise && kinds.Contains(t.Kind))
            .OrderBy(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(t => new { id = t.Id, companyId = t.CompanyId, code = t.Code, name = t.NameI18n.RootElement, kind = t.Kind }).ToList(),
        });
    }

    public async Task<PeopleResult> CreateAsync(CaseTypeWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (write.CompanyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await MayManageAsync(company, cancellationToken).ConfigureAwait(false) || !await CompanyExistsAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (row, refusal) = Build(write, company, 1, null);
        if (refusal is not null)
        {
            return refusal;
        }

        if (await db.Set<CaseType>().AnyAsync(t => t.CompanyId == company && t.Code == row!.Code, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["code"] = [Duplicate] });
        }

        db.Add(row!);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["code"] = [Duplicate] });
        }

        return new PeopleResult(PeopleOutcome.Created, Body: Body(row!));
    }

    public async Task<PeopleResult> NewVersionAsync(Guid id, CaseTypeWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        PeopleResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
            var current = await db.Set<CaseType>().FromSqlInterpolated($"select * from hrm.case_types where id = {id} for update").FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (current is null || !await MayManageAsync(current.CompanyId, cancellationToken).ConfigureAwait(false))
            {
                answer = PeopleResult.NotFound;
                return;
            }

            if (current.Status != "active")
            {
                answer = PeopleResult.Invalid(NotActive);
                return;
            }

            if (write.RowVersion is { } v && v != current.RowVersion)
            {
                answer = PeopleResult.Conflict(Stale, new Dictionary<string, object?> { ["rowVersion"] = current.RowVersion });
                return;
            }

            var (row, refusal) = Build(write with { Code = current.Code }, current.CompanyId, current.VersionNo + 1, current.Id);
            if (refusal is not null)
            {
                answer = refusal;
                return;
            }

            current.Status = "superseded";
            EmploymentApplier.Bump(current, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // the partial unique key allows one active version
            db.Add(row!);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            answer = new PeopleResult(PeopleOutcome.Created, Body: Body(row!));
        }).ConfigureAwait(false);
        return answer!;
    }

    public async Task<PeopleResult> RetireAsync(Guid id, CaseTypeRetire retire, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(retire);
        var row = await db.Set<CaseType>().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await MayManageAsync(row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status != "active")
        {
            return PeopleResult.Invalid(NotActive);
        }

        if (retire.RowVersion is { } v && v != row.RowVersion)
        {
            return PeopleResult.Conflict(Stale, new Dictionary<string, object?> { ["rowVersion"] = row.RowVersion });
        }

        row.Status = "retired";
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: Body(row));
    }

    private (CaseType? Row, PeopleResult? Refusal) Build(CaseTypeWrite write, Guid company, int version, Guid? previous)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var code = write.Code?.Trim();
        if (string.IsNullOrEmpty(code) || code.Length > 40 || !code.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.'))
        {
            errors["code"] = ["errors.hrm.case_type.code_invalid"];
        }

        if (write.Name is not { ValueKind: JsonValueKind.Object } name || !HasNames(name))
        {
            errors["name"] = ["errors.hrm.case_type.name_invalid"];
        }

        if (write.Kind is null || !CaseKinds.All.Contains(write.Kind))
        {
            errors["kind"] = ["errors.hrm.case_type.kind_invalid"];
        }

        if (write.Confidentiality is null || !CaseLevels.All.Contains(write.Confidentiality))
        {
            errors["confidentiality"] = ["errors.hrm.case_type.confidentiality_invalid"];
        }

        var (config, configErrors) = CaseTypeConfig.Read(write.Stages ?? default, write.Outcomes ?? default, write.Routing ?? default, write.Confidentiality ?? string.Empty);
        foreach (var (k, v) in configErrors)
        {
            errors[k] = v;
        }

        var mayRaise = write.EmployeeMayRaise == true;
        if (mayRaise && write.Kind is { } kind && !CaseKinds.RaisedByEmployees.Contains(kind))
        {
            errors["employeeMayRaise"] = ["errors.hrm.case_type.raise_kind"];
        }

        if (errors.Count > 0)
        {
            return (null, PeopleResult.Fields(errors));
        }

        var now = clock.UtcNow;
        return (new CaseType
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = company,
            Code = code!,
            VersionNo = version,
            NameI18n = JsonDocument.Parse(write.Name!.Value.GetRawText()),
            Kind = write.Kind!,
            Confidentiality = write.Confidentiality!,
            Stages = JsonSerializer.SerializeToDocument(config!.Stages.Select(s => new { code = s.Code, name = s.Name, deadlineDays = s.DeadlineDays, deadlineBasis = s.DeadlineBasis, decision = s.Decision }), JsonSerializerOptions.Web),
            Outcomes = JsonSerializer.SerializeToDocument(config.Outcomes.Select(o => new { code = o.Code, name = o.Name }), JsonSerializerOptions.Web),
            Templates = JsonDocument.Parse("{}"),
            Routing = JsonSerializer.SerializeToDocument(new { intake = config.Routing.Intake, lineManagerSees = config.Routing.LineManagerSees, secondStep = config.Routing.SecondStep }, JsonSerializerOptions.Web),
            Forms = JsonDocument.Parse("{}"),
            EmployeeMayRaise = mayRaise,
            AnonymousAllowed = false, // anonymous reporting is part b, off by default (finding 5)
            PreviousTypeId = previous,
            Status = "active",
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
        }, null);
    }

    private static bool HasNames(JsonElement name) =>
        name.TryGetProperty("en", out var en) && en.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(en.GetString())
        && name.TryGetProperty("ur", out var ur) && ur.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ur.GetString())
        && name.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.Length <= 200);

    private async Task<bool> MayManageAsync(Guid companyId, CancellationToken ct) =>
        await permissions.HasPermissionAsync(CasePermissions.TypesManage, ct).ConfigureAwait(false)
        && await scope.AllowsAsync(new CaseType { CompanyId = companyId }, CaseTypeAccess.Scope, "manage", Source, ct).ConfigureAwait(false);

    private async Task<bool> CompanyExistsAsync(Guid companyId, CancellationToken ct) =>
        (await db.Database.SqlQuery<Guid>($"select id as \"Value\" from org.companies where id = {companyId} and not is_deleted").ToListAsync(ct).ConfigureAwait(false)).Count > 0;

    internal static object Body(CaseType t) => new
    {
        id = t.Id,
        companyId = t.CompanyId,
        code = t.Code,
        versionNo = t.VersionNo,
        name = t.NameI18n.RootElement,
        kind = t.Kind,
        confidentiality = t.Confidentiality,
        stages = t.Stages.RootElement,
        outcomes = t.Outcomes.RootElement,
        routing = t.Routing.RootElement,
        employeeMayRaise = t.EmployeeMayRaise,
        anonymousAllowed = t.AnonymousAllowed,
        previousTypeId = t.PreviousTypeId,
        status = t.Status,
        rowVersion = t.RowVersion,
    };
}
