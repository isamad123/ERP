using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// Case types (slice S1.72a Build item 1; FR-HRM-ERL-01, -02; R-1191). Managed with <c>hrm.case_types.manage</c> within the company's scope. A version never changes
/// (database rule <c>hrm.tg_case_types_rules</c>): a change is a new version, the earlier one is superseded, and a case keeps the version it was opened with. Stage
/// deadlines are parameters with no default (AS-4); the type holds no statutory timeline. An employee reads only the raisable types of their own company, without
/// the routing (who takes cases in is not shown).
/// <para>S1.72b (CR-166): the type also names its document templates by stage, its committee, the disciplinary action an outcome proposes, an appeal stage and whether
/// anonymous reports may open it (complaints, harassment, incidents, other matters only); a harassment type is always sensitive (R-1291). While
/// <c>hrm.erl.case_types_need_approval</c> is on, creating, changing or retiring a type waits for a second holder of the permission (held change
/// <c>hrm.case_type.change</c>; review S1.72 L6): the intake and committee lists decide who receives grievances, so one person never sets them alone.</para>
/// </summary>
internal sealed class CaseTypeService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    IHeldChanges held,
    ISensitiveAccessLog accessLog) : ICaseTypeService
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
        if (row is null || !await MayManageAsync(row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var body = JsonSerializer.SerializeToNode(Body(row), JsonSerializerOptions.Web)!.AsObject();
        body["people"] = JsonSerializer.SerializeToNode(await RoutingPeopleAsync(row, cancellationToken).ConfigureAwait(false), JsonSerializerOptions.Web);
        return new PeopleResult(PeopleOutcome.Done, Body: body);
    }

    /// <summary>
    /// Who the type's intake and committee are (S1.72e, R-1683), so an editor shows people and not ids: the employee number, whether the person still has a current
    /// employment and a sign-in, and the name. Whoever sets up the kinds of case chose these people by name (<c>GET /api/hrm/case-people</c>) and sees them again by name (G1, R-3268, in place of
    /// the last sentence of R-1683); access-logged.
    /// </summary>
    private async Task<List<object>> RoutingPeopleAsync(CaseType type, CancellationToken ct)
    {
        var routing = CaseTypeRows.Config(type).Routing;
        var users = routing.Intake.Concat(routing.CommitteeUsers).Distinct().ToList();
        if (users.Count == 0)
        {
            return [];
        }

        var rows = await (from e in db.Set<Employment>().AsNoTracking()
                          join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                          where e.UserRef != null && users.Contains(e.UserRef.Value)
                          select new { User = e.UserRef!.Value, e.EmployeeNo, e.CompanyId, e.Status, p.FirstName, p.LastName, p.AnonymisedAt }).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count > 0)
        {
            await accessLog.RecordAsync(PersonAccess.Fields.Resource, null, ["first_name", "last_name"], "view", rows.Count, ct).ConfigureAwait(false);
        }

        return
        [
            .. users.Select(object (u) =>
            {
                var who = rows.Where(r => r.User == u).OrderBy(r => Current.Contains(r.Status) ? 0 : 1).ThenBy(r => r.CompanyId == type.CompanyId ? 0 : 1).FirstOrDefault();
                return new
                {
                    userId = u,
                    employeeNo = who?.EmployeeNo,
                    name = who is null || who.AnonymisedAt is not null ? null : string.IsNullOrWhiteSpace(who.LastName) ? who.FirstName : who.FirstName + " " + who.LastName,
                    available = who is not null && Current.Contains(who.Status),
                };
            }),
        ];
    }

    public async Task<PeopleResult> OpenableAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (companyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await permissions.HasPermissionAsync(CasePermissions.Create, cancellationToken).ConfigureAwait(false)
            || !await scope.AllowsAsync(new Case { CompanyId = company }, CaseAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await db.Set<CaseType>().AsNoTracking().Where(t => t.CompanyId == company && t.Status == "active").OrderBy(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(t => new { id = t.Id, companyId = t.CompanyId, code = t.Code, name = t.NameI18n.RootElement, kind = t.Kind, confidentiality = t.Confidentiality }).ToList(),
        });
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
            // S1.72e (R-1682): whether the raiser's own line manager can read this kind, so nobody raises a matter about their manager into the manager's view unawares.
            items = rows.Select(t => new { id = t.Id, companyId = t.CompanyId, code = t.Code, name = t.NameI18n.RootElement, kind = t.Kind, lineManagerSees = CaseTypeRows.Config(t).Routing.LineManagerSees }).ToList(),
        });
    }

    public async Task<PeopleResult> CreateAsync(CaseTypeWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (write.CompanyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await MayManageAsync(company, cancellationToken).ConfigureAwait(false) || !await CompanyExistsAsync(db, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (row, refusal) = CaseTypeWrites.Build(write, company, 1, null, clock.UtcNow, actor.UserId);
        if (refusal is not null)
        {
            return refusal;
        }

        if (await db.Set<CaseType>().AnyAsync(t => t.CompanyId == company && t.Code == row!.Code, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["code"] = [Duplicate] });
        }

        return await HeldOrAsync(CaseTypeChange.Create, company, null, write, () => CaseTypeWrites.CreateAsync(db, row!, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> NewVersionAsync(Guid id, CaseTypeWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var current = await db.Set<CaseType>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (current is null || !await MayManageAsync(current.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (current.Status != "active")
        {
            return PeopleResult.Invalid(NotActive);
        }

        if (write.RowVersion is { } v && v != current.RowVersion)
        {
            return PeopleResult.Conflict(Stale, new Dictionary<string, object?> { ["rowVersion"] = current.RowVersion });
        }

        var (_, refusal) = CaseTypeWrites.Build(write with { Code = current.Code }, current.CompanyId, current.VersionNo + 1, current.Id, clock.UtcNow, actor.UserId);
        if (refusal is not null)
        {
            return refusal;
        }

        return await HeldOrAsync(CaseTypeChange.Version, current.CompanyId, id, write,
            () => CaseTypeWrites.NewVersionAsync(db, id, write, clock.UtcNow, actor.UserId, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RetireAsync(Guid id, CaseTypeRetire retire, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(retire);
        var row = await db.Set<CaseType>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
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

        var write = new CaseTypeWrite(row.CompanyId, row.Code, null, null, null, null, null, null, null, retire.RowVersion);
        return await HeldOrAsync(CaseTypeChange.Retire, row.CompanyId, id, write,
            () => CaseTypeWrites.RetireAsync(db, id, clock.UtcNow, actor.UserId, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies the change now, or (while <c>hrm.erl.case_types_need_approval</c> is on for the company) holds it for a second holder of
    /// <c>hrm.case_types.manage</c> (review S1.72 L6): the answer is then 202 with the request.
    /// </summary>
    private async Task<PeopleResult> HeldOrAsync(string op, Guid company, Guid? typeId, CaseTypeWrite write, Func<Task<PeopleResult>> apply, CancellationToken ct)
    {
        var hold = (await settings.GetAsync(HrmSettingKeys.HrmErlCaseTypesNeedApproval, new SettingContext(company, null), ct).ConfigureAwait(false)).Value;
        if (hold.ValueKind != JsonValueKind.True)
        {
            return await apply().ConfigureAwait(false);
        }

        var payload = JsonSerializer.Serialize(new CaseTypeChange(op, company, typeId, write), JsonSerializerOptions.Web);
        Guid requestId = Guid.Empty;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await HrmTransactions.BeginAsync(db, ct).ConfigureAwait(false);
            requestId = await held.SubmitAsync(new HeldChangeRequest(CaseNames.TypeChangeKind, "hrm.case_types", typeId ?? company, payload, write.Reason?.Trim()), tx.GetDbTransaction(), ct)
                .ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { held = true, requestId, op });
    }

    private async Task<bool> MayManageAsync(Guid companyId, CancellationToken ct) =>
        await permissions.HasPermissionAsync(CasePermissions.TypesManage, ct).ConfigureAwait(false)
        && await scope.AllowsAsync(new CaseType { CompanyId = companyId }, CaseTypeAccess.Scope, "manage", Source, ct).ConfigureAwait(false);

    internal static async Task<bool> CompanyExistsAsync(HrmDbContext db, Guid companyId, CancellationToken ct) =>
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
        templates = t.Templates.RootElement,
        employeeMayRaise = t.EmployeeMayRaise,
        anonymousAllowed = t.AnonymousAllowed,
        previousTypeId = t.PreviousTypeId,
        status = t.Status,
        rowVersion = t.RowVersion,
    };
}

/// <summary>A held change of a case type (S1.72b, review S1.72 L6): what to do, for which company and type, with the write as it was sent.</summary>
internal sealed record CaseTypeChange(string Op, Guid CompanyId, Guid? TypeId, CaseTypeWrite Write)
{
    public const string Create = "create";
    public const string Version = "version";
    public const string Retire = "retire";
}

/// <summary>The writes of a case type, shared by the direct path and the approval of a held change.</summary>
internal static class CaseTypeWrites
{
    public static (CaseType? Row, PeopleResult? Refusal) Build(CaseTypeWrite write, Guid company, int version, Guid? previous, DateTimeOffset now, Guid by)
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
        else if (CaseTypeChecks.Level(write.Kind, write.Confidentiality) is { } level)
        {
            errors["confidentiality"] = [level]; // S1.72b (R-1291): harassment is always sensitive
        }

        var (config, configErrors) = CaseTypeConfig.Read(write.Stages ?? default, write.Outcomes ?? default, write.Routing ?? default, write.Confidentiality ?? string.Empty);
        foreach (var (k, v) in configErrors)
        {
            errors[k] = v;
        }

        var templates = config is null ? null : CaseTemplates.Read(write.Templates ?? default, config.Stages);
        if (config is not null && templates is null)
        {
            errors["templates"] = [CaseTemplates.Invalid];
        }

        var mayRaise = write.EmployeeMayRaise == true;
        if (mayRaise && write.Kind is { } kind && !CaseKinds.RaisedByEmployees.Contains(kind))
        {
            errors["employeeMayRaise"] = ["errors.hrm.case_type.raise_kind"];
        }

        var anonymous = write.AnonymousAllowed == true;
        if (CaseTypeChecks.Anonymous(write.Kind, anonymous) is { } anonymousKind)
        {
            errors["anonymousAllowed"] = [anonymousKind];
        }

        if (errors.Count > 0)
        {
            return (null, PeopleResult.Fields(errors));
        }

        return (new CaseType
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = company,
            Code = code!,
            VersionNo = version,
            NameI18n = JsonDocument.Parse(write.Name!.Value.GetRawText()),
            Kind = write.Kind!,
            Confidentiality = write.Confidentiality!,
            Stages = JsonSerializer.SerializeToDocument(config!.Stages.Select(s => new { code = s.Code, name = s.Name, deadlineDays = s.DeadlineDays, deadlineBasis = s.DeadlineBasis, decision = s.Decision, appeal = s.Appeal }), JsonSerializerOptions.Web),
            Outcomes = JsonSerializer.SerializeToDocument(config.Outcomes.Select(o => new { code = o.Code, name = o.Name, action = o.Action }), JsonSerializerOptions.Web),
            Templates = JsonSerializer.SerializeToDocument(templates!, JsonSerializerOptions.Web),
            Routing = JsonSerializer.SerializeToDocument(new { intake = config.Routing.Intake, lineManagerSees = config.Routing.LineManagerSees, secondStep = config.Routing.SecondStep, committee = config.Routing.CommitteeUsers }, JsonSerializerOptions.Web),
            Forms = JsonDocument.Parse("{}"),
            EmployeeMayRaise = mayRaise,
            AnonymousAllowed = anonymous, // off unless set, and only for the kinds an anonymous report may open (finding 5)
            PreviousTypeId = previous,
            Status = "active",
            CreatedAt = now,
            CreatedBy = by,
            UpdatedAt = now,
            UpdatedBy = by,
        }, null);
    }

    public static async Task<PeopleResult> CreateAsync(HrmDbContext db, CaseType row, CancellationToken ct)
    {
        db.Add(row);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(row).State = EntityState.Detached;
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["code"] = [CaseTypeService.Duplicate] });
        }

        return new PeopleResult(PeopleOutcome.Created, Body: CaseTypeService.Body(row));
    }

    /// <summary>Supersedes the active version and adds the next one, in the caller's transaction or one of its own.</summary>
    public static async Task<PeopleResult> NewVersionAsync(HrmDbContext db, Guid id, CaseTypeWrite write, DateTimeOffset now, Guid by, CancellationToken ct, bool ownTransaction = true)
    {
        PeopleResult? answer = null;
        async Task Work()
        {
            var current = await db.Set<CaseType>().FromSqlInterpolated($"select * from hrm.case_types where id = {id} for update").FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (current is null)
            {
                answer = PeopleResult.NotFound;
                return;
            }

            if (current.Status != "active")
            {
                answer = PeopleResult.Invalid(CaseTypeService.NotActive);
                return;
            }

            var (row, refusal) = Build(write with { Code = current.Code }, current.CompanyId, current.VersionNo + 1, current.Id, now, by);
            if (refusal is not null)
            {
                answer = refusal;
                return;
            }

            current.Status = "superseded";
            EmploymentApplier.Bump(current, now, by);
            await db.SaveChangesAsync(ct).ConfigureAwait(false); // the partial unique key allows one active version
            db.Add(row!);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            answer = new PeopleResult(PeopleOutcome.Created, Body: CaseTypeService.Body(row!));
        }

        if (!ownTransaction)
        {
            await Work().ConfigureAwait(false);
            return answer!;
        }

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await HrmTransactions.BeginAsync(db, ct).ConfigureAwait(false);
            await Work().ConfigureAwait(false);
            if (answer!.Outcome == PeopleOutcome.Created)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        return answer!;
    }

    public static async Task<PeopleResult> RetireAsync(HrmDbContext db, Guid id, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var row = await db.Set<CaseType>().FirstOrDefaultAsync(t => t.Id == id, ct).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        if (row.Status != "active")
        {
            return PeopleResult.Invalid(CaseTypeService.NotActive);
        }

        row.Status = "retired";
        EmploymentApplier.Bump(row, now, by);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: CaseTypeService.Body(row));
    }

    private static bool HasNames(JsonElement name) =>
        name.TryGetProperty("en", out var en) && en.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(en.GetString())
        && name.TryGetProperty("ur", out var ur) && ur.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ur.GetString())
        && name.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.Length <= 200);
}

/// <summary>
/// The approval of a held case-type change (kind <c>hrm.case_type.change</c>; S1.72b, review S1.72 L6): seen and decided only by holders of
/// <c>hrm.case_types.manage</c> whose scope covers the company; never by the person who asked (the kernel's rule, FR-XM-32). Approving applies the change as it was
/// sent, checked again; the new version's maker is the person who asked.
/// </summary>
internal sealed class CaseTypeChangeHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock) : IHeldChangeHandler
{
    public string Kind => CaseNames.TypeChangeKind;

    public string ApprovePermission => CasePermissions.TypesManage;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        return Read(change) is { } c && await scope.AllowsAsync(new CaseType { CompanyId = c.CompanyId }, CaseTypeAccess.Scope, "manage", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public async Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        return await ApplyOnAsync(db, change, cancellationToken).ConfigureAwait(false); // the check's transaction is rolled back
    }

    public async Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        return await ApplyOnAsync(db, change, cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var c = Read(change);
        var w = c?.Write;
        var routing = w?.Routing is { ValueKind: JsonValueKind.Object } r ? r : default;
        int Count(string p) => routing.ValueKind == JsonValueKind.Object && routing.TryGetProperty(p, out var a) && a.ValueKind == JsonValueKind.Array ? a.GetArrayLength() : 0;
        return Task.FromResult(new HeldChangeDescription(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = "Case type " + w?.Code, ["ur"] = "کیس کی قسم " + w?.Code },
            [
                new HeldChangeDetail("hrm.case_type.detail.change", "text", Text: c?.Op),
                new HeldChangeDetail("hrm.case_type.detail.kind", "text", Text: w?.Kind),
                new HeldChangeDetail("hrm.case_type.detail.confidentiality", "text", Text: w?.Confidentiality),
                new HeldChangeDetail("hrm.case_type.detail.intake", "text", Text: Count("intake").ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new HeldChangeDetail("hrm.case_type.detail.committee", "text", Text: Count("committee").ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new HeldChangeDetail("hrm.case_type.detail.anonymous", "text", Text: w?.AnonymousAllowed == true ? "yes" : "no"),
                new HeldChangeDetail("hrm.case_type.detail.reason", "text", Text: change.Reason),
            ]));
    }

    private async Task<HeldChangeProblem?> ApplyOnAsync(HrmDbContext db, HeldChange change, CancellationToken ct)
    {
        if (Read(change) is not { } c)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        var now = clock.UtcNow;
        PeopleResult result;
        switch (c.Op)
        {
            case CaseTypeChange.Create:
                if (!await CaseTypeService.CompanyExistsAsync(db, c.CompanyId, ct).ConfigureAwait(false))
                {
                    return new HeldChangeProblem("errors.data.not_found");
                }

                var (row, refusal) = CaseTypeWrites.Build(c.Write, c.CompanyId, 1, null, now, change.RequestedBy);
                if (refusal is not null)
                {
                    return Problem(refusal);
                }

                if (await db.Set<CaseType>().AnyAsync(t => t.CompanyId == c.CompanyId && t.Code == row!.Code, ct).ConfigureAwait(false))
                {
                    return new HeldChangeProblem(CaseTypeService.Duplicate);
                }

                result = await CaseTypeWrites.CreateAsync(db, row!, ct).ConfigureAwait(false);
                break;
            case CaseTypeChange.Version when c.TypeId is { } id:
                result = await CaseTypeWrites.NewVersionAsync(db, id, c.Write, now, change.RequestedBy, ct, ownTransaction: false).ConfigureAwait(false);
                break;
            case CaseTypeChange.Retire when c.TypeId is { } id:
                result = await CaseTypeWrites.RetireAsync(db, id, now, change.RequestedBy, ct).ConfigureAwait(false);
                break;
            default:
                return new HeldChangeProblem("errors.data.invalid_request");
        }

        return result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done ? null : Problem(result);
    }

    private static HeldChangeProblem Problem(PeopleResult r) =>
        new(r.FieldErrors is { Count: > 0 } f ? f.Values.First()[0] : r.Error ?? "errors.data.invalid_request", r.Outcome == PeopleOutcome.Forbidden);

    private static CaseTypeChange? Read(HeldChange change)
    {
        try
        {
            return JsonSerializer.Deserialize<CaseTypeChange>(change.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
