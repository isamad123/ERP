using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Tax;

/// <summary>A previous-employer change as planned (and, while held, sealed): the row it changes and its row version then, and the values asked for.</summary>
internal sealed record PreviousEmployerPlan(string Action, Guid? Id, Guid EmploymentId, Guid CompanyId, int TaxYear, string EmployerName, decimal TaxableIncome, decimal TaxDeducted, Guid? FileId, long? RowVersion);

/// <summary>
/// HR's record of income an employee earned this tax year from previous employers (slice S1.36b Build item 9, FR-HRM-PAY-22, GHR-06): employer, taxable income, tax
/// deducted and the employer's certificate (a clean file attached to the employment under owner type <c>hrm.previous_employer_income</c>). Add, change and remove need
/// their permissions and the employment in scope, and edit access to the salary-class amounts; while <c>hrm.pay.change_approval</c> is on (the S1.34 setting) each waits
/// for a second person with <c>hrm.pay.change.approve</c> (held kind <c>hrm.previous_employer_income.change</c>, plan sealed with the customer's key). The tax calculator
/// adds the income and the tax to the year from the next run.
/// </summary>
internal sealed class PreviousEmployerService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISettings settings,
    IHeldChanges held,
    IFieldEncryptorProvider keys,
    IRecordFiles files) : IPreviousEmployerService
{
    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxPermissions.PreviousRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        if (employment is null || !await InScopeAsync(employment, "read", ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var probe = new PreviousEmployerIncome { CompanyId = employment.CompanyId, EmploymentId = employment.Id };
        var amounts = await fields.LevelAsync(PreviousEmployerIncomeAccess.Fields, PreviousEmployerIncomeAccess.Scope, probe, "taxable_income", Source, ct).ConfigureAwait(false) >= FieldAccessLevel.ReadOnly;
        var rows = await db.Set<PreviousEmployerIncome>().AsNoTracking().Where(p => p.EmploymentId == employmentId).OrderByDescending(p => p.TaxYear).ThenBy(p => p.EmployerName).ToListAsync(ct).ConfigureAwait(false);
        var pending = await held.PendingAsync(TaxNames.PreviousChangeKind, employmentId, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId,
            amountsShown = amounts,
            pending = pending.Select(p => new { requestId = p.RequestId, requestedAt = p.RequestedAt, mine = p.Mine }).ToList(),
            items = rows.Select(r => new
            {
                id = r.Id,
                taxYear = r.TaxYear,
                employerName = r.EmployerName,
                taxableIncome = amounts ? Text(r.TaxableIncome) : null,
                taxDeducted = amounts ? Text(r.TaxDeducted) : null,
                fileId = r.FileId,
                rowVersion = r.RowVersion,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> ChangeAsync(Guid employmentId, PreviousEmployerInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        var permission = input.Action switch
        {
            "add" => TaxPermissions.PreviousCreate,
            "change" => TaxPermissions.PreviousUpdate,
            "remove" => TaxPermissions.PreviousDelete,
            _ => null,
        };
        if (permission is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["action"] = [TaxDeclarationRules.ActionInvalid] });
        }

        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        // The scope of the action's own grant (review S1.36b finding 6): a role whose write grant is narrower than its read grant writes only within it.
        var action = input.Action switch { "add" => "create", "change" => "update", _ => "delete" };
        if (employment is null || !await InScopeAsync(employment, "read", ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await InScopeAsync(employment, action, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var map = await fields.ForAsync(PreviousEmployerIncomeAccess.Fields, "update", employment.CompanyId, ct).ConfigureAwait(false);
        if (map.Of("taxable_income") < FieldAccessLevel.Editable || map.Of("tax_deducted") < FieldAccessLevel.Editable)
        {
            return PeopleResult.Forbidden(TaxDeclarationRules.AmountsHidden);
        }

        PreviousEmployerPlan plan;
        if (input.Action == "remove")
        {
            if (input.Id is not { } removeId || await db.Set<PreviousEmployerIncome>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == removeId && p.EmploymentId == employmentId, ct).ConfigureAwait(false) is not { } row)
            {
                return PeopleResult.NotFound;
            }

            plan = new PreviousEmployerPlan("remove", row.Id, employmentId, employment.CompanyId, row.TaxYear, row.EmployerName, row.TaxableIncome, row.TaxDeducted, row.FileId, input.RowVersion ?? row.RowVersion);
        }
        else
        {
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (input.TaxYear is not { } year || year < 2000 || year > 2200)
            {
                errors["taxYear"] = [input.TaxYear is null ? TaxDeclarationRules.Required : TaxDeclarationRules.YearInvalid];
            }

            if (string.IsNullOrWhiteSpace(input.EmployerName) || input.EmployerName.Trim().Length > TaxDeclarationRules.EmployerNameLength)
            {
                errors["employerName"] = [string.IsNullOrWhiteSpace(input.EmployerName) ? TaxDeclarationRules.Required : TaxDeclarationRules.EmployerNameInvalid];
            }

            if (TaxDeclarationRules.CheckAmount(input.TaxableIncome, zeroAllowed: true) is { } income)
            {
                errors["taxableIncome"] = [income];
            }

            if (TaxDeclarationRules.CheckAmount(input.TaxDeducted, zeroAllowed: true) is { } tax)
            {
                errors["taxDeducted"] = [tax];
            }

            if (input.Action == "change" && input.Id is null)
            {
                errors["id"] = [TaxDeclarationRules.Required];
            }

            if (input.FileId is { } fileId)
            {
                var current = await files.CurrentDetailsAsync(TaxNames.PreviousOwnerType, employmentId, null, ct).ConfigureAwait(false);
                if (!current.Any(f => f.Id == fileId && f.Status == FileStatuses.Clean))
                {
                    errors["fileId"] = [TaxDeclarationRules.ProofUnknown];
                }
            }

            if (errors.Count > 0)
            {
                return PeopleResult.Fields(errors);
            }

            plan = new PreviousEmployerPlan(input.Action!, input.Id, employmentId, employment.CompanyId, input.TaxYear!.Value, input.EmployerName!.Trim(), input.TaxableIncome!.Value,
                input.TaxDeducted!.Value, input.FileId, input.RowVersion);
        }

        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult result = PeopleResult.NotFound;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                var problem = await PreviousEmployerApplier.CheckAsync(db, plan, ct).ConfigureAwait(false);
                if (problem is not null)
                {
                    result = problem == "errors.data.not_found" ? PeopleResult.NotFound : PeopleResult.Conflict(problem);
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    return;
                }

                var approval = await settings.GetAsync(HrmSettingKeys.HrmPayChangeApproval, (Guid?)employment.CompanyId, ct).ConfigureAwait(false);
                if (approval.Value.ValueKind != JsonValueKind.False)
                {
                    var payload = PayHeldChanges.Seal(await keys.GetAsync(ct).ConfigureAwait(false), plan);
                    var requestId = await held.SubmitAsync(new HeldChangeRequest(TaxNames.PreviousChangeKind, PreviousEmployerIncomeAccess.Fields.Resource, employmentId, payload, null), tx.GetDbTransaction(), ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    result = new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId, action = plan.Action });
                    return;
                }

                if (await OwnEmployment.IsAsync(db, employment, actor.UserId, ct).ConfigureAwait(false))
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    result = PeopleResult.Forbidden(TaxDeclarationRules.OwnDeclaration); // without a second person somebody else enters it (FR-XM-32)
                    return;
                }

                var id = await PreviousEmployerApplier.ApplyAsync(db, files, plan, clock.UtcNow, actor.UserId, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                result = plan.Action == "add" ? new PeopleResult(PeopleOutcome.Created, Body: new { id, status = "applied" }) : new PeopleResult(PeopleOutcome.Done, Body: new { id, status = "applied" });
            }).ConfigureAwait(false);
            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return pg.SqlState == "23505" ? PeopleResult.Conflict(TaxDeclarationRules.Duplicate) : PersonService.Refusal(pg);
        }
    }

    private async Task<bool> InScopeAsync(Employment employment, string action, CancellationToken ct) =>
        await scope.AllowsAsync(new PreviousEmployerIncome { CompanyId = employment.CompanyId, EmploymentId = employment.Id }, PreviousEmployerIncomeAccess.Scope, action, Source, ct).ConfigureAwait(false);

    internal static string Text(decimal value) => value.ToString("0.00##", CultureInfo.InvariantCulture);
}

/// <summary>Checks and applies a previous-employer change on a context's open transaction (shared by the direct path and the held-change handler).</summary>
internal static class PreviousEmployerApplier
{
    /// <summary>The refusal applying the plan would give now, or null.</summary>
    public static async Task<string?> CheckAsync(HrmDbContext db, PreviousEmployerPlan plan, CancellationToken ct)
    {
        if (plan.Id is { } id)
        {
            var row = await db.Set<PreviousEmployerIncome>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == id && p.EmploymentId == plan.EmploymentId, ct).ConfigureAwait(false);
            if (row is null)
            {
                return "errors.data.not_found";
            }

            if (plan.RowVersion is { } v && v != row.RowVersion)
            {
                return TaxDeclarationRules.Changed;
            }
        }

        if (plan.Action != "remove" && await db.Set<PreviousEmployerIncome>().AsNoTracking()
                .AnyAsync(p => p.EmploymentId == plan.EmploymentId && p.TaxYear == plan.TaxYear && p.EmployerName == plan.EmployerName && p.Id != (plan.Id ?? Guid.Empty), ct).ConfigureAwait(false))
        {
            return TaxDeclarationRules.Duplicate;
        }

        return null;
    }

    public static async Task<Guid> ApplyAsync(HrmDbContext db, IRecordFiles files, PreviousEmployerPlan plan, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        // The certificate an applied row names can no longer be deleted (review finding 3, CR-109 S1.36b detail n): it is the proof of figures the tax calculation uses.
        async Task HoldAsync(Guid rowId)
        {
            if (plan.FileId is { } file)
            {
                await files.HoldAsync([file], $"{TaxNames.PreviousOwnerType}/{rowId}", db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
            }
        }

        if (plan.Action == "add")
        {
            var row = new PreviousEmployerIncome
            {
                Id = Guid.CreateVersion7(now), CompanyId = plan.CompanyId, EmploymentId = plan.EmploymentId, TaxYear = plan.TaxYear, EmployerName = plan.EmployerName,
                TaxableIncome = plan.TaxableIncome, TaxDeducted = plan.TaxDeducted, FileId = plan.FileId, CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor,
            };
            db.Add(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await HoldAsync(row.Id).ConfigureAwait(false);
            return row.Id;
        }

        var existing = await db.Set<PreviousEmployerIncome>().FirstAsync(p => p.Id == plan.Id, ct).ConfigureAwait(false);
        if (plan.Action == "remove")
        {
            db.Remove(existing);
        }
        else
        {
            existing.TaxYear = plan.TaxYear;
            existing.EmployerName = plan.EmployerName;
            existing.TaxableIncome = plan.TaxableIncome;
            existing.TaxDeducted = plan.TaxDeducted;
            existing.FileId = plan.FileId;
            EmploymentApplier.Bump(existing, now, actor);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (plan.Action != "remove")
        {
            await HoldAsync(existing.Id).ConfigureAwait(false);
        }

        return existing.Id;
    }
}

/// <summary>
/// Applies a held previous-employer change when a second person approves it (FR-XM-32: the kernel refuses the requester). The approver needs <c>hrm.pay.change.approve</c>,
/// the employment in their data scope and edit access to the salary-class amounts; the change is refused when the row changed in between.
/// </summary>
internal sealed class PreviousEmployerChangeHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor, IFieldAccess fields, IFieldEncryptorProvider keys) : IHeldChangeHandler
{
    public string Kind => TaxNames.PreviousChangeKind;

    public string ApprovePermission => PayPermissions.ChangeApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan)
        {
            return false;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        return await scope.AllowsActionAsync(new PreviousEmployerIncome { CompanyId = plan.CompanyId, EmploymentId = plan.EmploymentId }, PreviousEmployerIncomeAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, ct).ConfigureAwait(false) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        // Judged for this very person, never over all the roles together: a right over one's own amounts opens nobody else's (S1.92, R-2656).
        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var source = new DbContextScopeSource(db);
        var map = (await (await fields.PlanAsync(PreviousEmployerIncomeAccess.Fields, PreviousEmployerIncomeAccess.Scope, "update", source, ct).ConfigureAwait(false))
            .ResolveAsync([Probe(plan)], source, ct).ConfigureAwait(false))[0];
        if (map.Of("taxable_income") < FieldAccessLevel.Editable || map.Of("tax_deducted") < FieldAccessLevel.Editable || !(await SeesAsync(db, plan, ct).ConfigureAwait(false)).All(x => x.Shown))
        {
            return new HeldChangeProblem(PayHeldChanges.ApproverCannotSee, Forbidden: true);
        }

        if (await OwnEmployment.IsAsync(db, plan.EmploymentId, actor.UserId, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(TaxDeclarationRules.OwnDeclaration, Forbidden: true); // nobody decides about their own tax figures (FR-XM-32)
        }

        if (await PreviousEmployerApplier.CheckAsync(db, plan, ct).ConfigureAwait(false) is { } problem)
        {
            return new HeldChangeProblem(problem);
        }

        if (apply)
        {
            await PreviousEmployerApplier.ApplyAsync(db, services.GetRequiredService<IRecordFiles>(), plan, clock.UtcNow, actor.UserId, ct).ConfigureAwait(false);
        }

        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var no = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == plan.EmploymentId).Select(e => e.EmployeeNo).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var subject = new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = $"{no}: {plan.EmployerName} ({plan.TaxYear})", ["ur"] = $"{no}: {plan.EmployerName} ({plan.TaxYear})" };
        var details = new List<HeldChangeDetail> { new("hrm.tax.change.detail.action", "text", Text: plan.Action) };
        var sees = await SeesAsync(db, plan, cancellationToken).ConfigureAwait(false);
        foreach (var (field, value, shown) in sees)
        {
            details.Add(shown ? new HeldChangeDetail("hrm.tax.change.detail." + field, "text", Text: PreviousEmployerService.Text(value))
                : new HeldChangeDetail("hrm.tax.change.detail." + field, "key", Text: PayHeldChanges.AmountHidden));
        }

        var named = sees.Where(x => x.Shown).Select(x => x.Field).ToList();
        return new HeldChangeDescription(subject, details, Shown: named.Count == 0 ? null : [new HeldChangeShown(PreviousEmployerIncomeAccess.Scope.Resource, plan.EmploymentId, named)]);
    }

    private static PreviousEmployerIncome Probe(PreviousEmployerPlan plan) => new() { CompanyId = plan.CompanyId, EmploymentId = plan.EmploymentId };

    /// <summary>The two amounts and whether the signed-in person may read each of this very person.</summary>
    private async Task<IReadOnlyList<(string Field, decimal Value, bool Shown)>> SeesAsync(HrmDbContext db, PreviousEmployerPlan plan, CancellationToken ct)
    {
        var source = new DbContextScopeSource(db);
        var map = (await (await fields.PlanAsync(PreviousEmployerIncomeAccess.Fields, PreviousEmployerIncomeAccess.Scope, "read", source, ct).ConfigureAwait(false))
            .ResolveAsync([Probe(plan)], source, ct).ConfigureAwait(false))[0];
        return [("taxable_income", plan.TaxableIncome, map.Of("taxable_income") >= FieldAccessLevel.ReadOnly), ("tax_deducted", plan.TaxDeducted, map.Of("tax_deducted") >= FieldAccessLevel.ReadOnly)];
    }

    private async Task<PreviousEmployerPlan?> ReadAsync(HeldChange change, CancellationToken ct) =>
        change.Kind == Kind ? PayHeldChanges.Open<PreviousEmployerPlan>(await keys.GetAsync(ct).ConfigureAwait(false), change.Payload) : null;
}

/// <summary>
/// Certificates of previous employers (owner type <c>hrm.previous_employer_income</c>, owner id the employment): read by whoever may read the employment's previous-employer
/// income in scope and records it, approves a change of it, or has a role that shows its personal fields (S1.84a, R-2280), added by whoever may add or change it (sensitive: downloads are in the access log).
/// </summary>
internal sealed class PreviousEmployerFileOwner(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ICallerAccess caller) : IAttachmentOwner, IDeviceGatedAttachmentOwner
{
    public string OwnerType => TaxNames.PreviousOwnerType;

    /// <summary>A certificate of earlier pay (S1.76b, FR-HRM-MSEC-09, R-2318).</summary>
    public string DeviceFunction => "hrm.payslip.view";

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var e = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (e is null)
        {
            return null;
        }

        var probe = new PreviousEmployerIncome { CompanyId = e.CompanyId, EmploymentId = e.Id };
        var source = new DbContextScopeSource(db);
        var inScope = await scope.AllowsAsync(probe, PreviousEmployerIncomeAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false);
        var write = inScope && (await scope.AllowsAsync(probe, PreviousEmployerIncomeAccess.Scope, "create", source, cancellationToken).ConfigureAwait(false) // as the actions ask it (review S1.84 M1)
            || await scope.AllowsAsync(probe, PreviousEmployerIncomeAccess.Scope, "update", source, cancellationToken).ConfigureAwait(false));
        var read = inScope && await permissions.HasPermissionAsync(TaxPermissions.PreviousRead, cancellationToken).ConfigureAwait(false)
            && (write || await caller.CoversCompanyAsync(PayPermissions.ChangeApprove, e.CompanyId, cancellationToken).ConfigureAwait(false)
                || await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.PreviousEmployerIncome, PreviousEmployerIncomeAccess.Scope, "read", probe, cancellationToken).ConfigureAwait(false));
        return new AttachmentOwnerAccess(e.CompanyId, read, write, read);
    }
}
