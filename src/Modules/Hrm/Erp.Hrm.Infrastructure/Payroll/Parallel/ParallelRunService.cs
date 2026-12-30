using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

/// <summary>
/// The parallel-run comparison (slice S1.62a; FR-HRM-PAY-35, FR-XM-32, GHR-06; R-650 to R-655). A comparison is made for one pay run that is locked or later, receives the customer's legacy
/// file (a new import is a new version), is worked out against the run's results read through <see cref="IPayRunService.ResultsAsync(Guid, Guid?, int?, int?, string?, CancellationToken)"/>
/// (so permission, data scope and salary class apply; it is worked out only when the caller sees every result), is reviewed, reported and signed off by a second person. It reads <c>hrm.pay_*</c>
/// and never writes there: the legacy lines live in their own tables and can never become a result. Amounts are salary-class data and every answer that shows them is access-logged.
/// </summary>
internal sealed partial class ParallelRunService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    ISettings settings,
    IPayRunService runs,
    IParallelFacts factReader,
    ParallelMatcher matcher,
    IAttachmentUploader uploader,
    Erp.Kernel.Contracts.Itg.ITabularFiles files,
    ParallelUploading uploading,
    IWorkflowService workflow,
    IOrgStructure org) : IParallelRunService
{
    public const string PayRunUnknown = "errors.hrm.parallel.pay_run_unknown";
    public const string PayRunNotFinal = "errors.hrm.parallel.pay_run_not_final";
    public const string AlreadyExists = "errors.hrm.parallel.already_exists";
    public const string LabelRequired = "errors.hrm.parallel.label_required";
    public const string NotEditable = "errors.hrm.parallel.not_editable";
    public const string NotComparable = "errors.hrm.parallel.not_comparable";
    public const string NotReviewable = "errors.hrm.parallel.not_reviewable";
    public const string SalaryClassRequired = "errors.hrm.parallel.salary_class_required";
    public const string ScopeIncomplete = "errors.hrm.parallel.scope_incomplete";
    public const string NotAcceptable = "errors.hrm.parallel.not_acceptable";
    public const string ReasonRequired = "errors.hrm.parallel.reason_required";
    public const string NotSignable = "errors.hrm.parallel.not_signable";
    public const string Unexplained = "errors.hrm.parallel.unexplained";
    public const string UnexplainedNow = "errors.hrm.parallel.unexplained_now"; // for the approver, whose page shows a text without its numbers (review G23 R-3800)
    public const string OwnComparison = "errors.hrm.parallel.own_comparison";
    public const string Concurrency = "errors.data.concurrency_conflict";

    /// <summary>The pay-run statuses that are final enough to compare (the run was locked).</summary>
    private static readonly string[] FinalRunStatuses = ["locked", "paid", "posted", "closed"];

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ reads

    public async Task<PeopleResult> ListAsync(Guid companyId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ParallelPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var probe = new ParallelRun { CompanyId = companyId, CurrencyCode = string.Empty, Status = ParallelStatuses.Draft };
        if (!await scope.AllowsAsync(probe, ParallelRunAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var rows = await db.Set<ParallelRun>().AsNoTracking().Where(r => r.CompanyId == companyId).OrderByDescending(r => r.PeriodEnd).ThenByDescending(r => r.VersionNo).ToListAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<Dictionary<string, object?>>();
        foreach (var r in rows)
        {
            items.Add(await ViewAsync(r, cancellationToken).ConfigureAwait(false));
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId, runs = items });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var (run, failure) = await FindAsync(id, ParallelPermissions.Read, "read", cancellationToken).ConfigureAwait(false);
        return failure ?? new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(run!, cancellationToken).ConfigureAwait(false));
    }

    // ------------------------------------------------------------------ create and tolerance

    public async Task<PeopleResult> CreateAsync(ParallelRunRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(ParallelPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.PayRunId is null) { errors["payRunId"] = [PersonService.Required]; }
        var label = request.LegacyLabel?.Trim();
        if (string.IsNullOrEmpty(label)) { errors["legacyLabel"] = [LabelRequired]; }
        else if (label.Length > 100) { errors["legacyLabel"] = [PersonService.TooLong]; }
        if ((request.ToleranceAmount is not null || request.TolerancePercent is not null) && ParallelRules.CheckTolerance(request.ToleranceAmount, request.TolerancePercent) is { } bad)
        {
            errors["tolerance"] = [bad];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var payRun = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == request.PayRunId, cancellationToken).ConfigureAwait(false);
        if (payRun is null || !await scope.AllowsActionAsync(payRun, PayRunAccess.Scope, ParallelPermissions.Manage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["payRunId"] = [PayRunUnknown] });
        }

        var probe = new ParallelRun { CompanyId = payRun.CompanyId, CurrencyCode = payRun.CurrencyCode, Status = ParallelStatuses.Draft };
        if (!await scope.AllowsAsync(probe, ParallelRunAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        if (payRun.Kind == Erp.Hrm.Contracts.Payroll.PayRunKinds.EarlySalary)
        {
            return PeopleResult.Conflict(EarlySalary.EarlySalaryRuns.Provisional); // S1.82a (R-2108): its figures are provisional
        }

        if (!FinalRunStatuses.Contains(payRun.Status, StringComparer.Ordinal))
        {
            return PeopleResult.Conflict(PayRunNotFinal, new Dictionary<string, object?> { ["status"] = payRun.Status });
        }

        if (request.ToleranceAmount is not null)
        {
            var map = await fields.ForAsync(ParallelRunAccess.Fields, "manage", payRun.CompanyId, cancellationToken).ConfigureAwait(false);
            if (!map.CanEdit("tolerance"))
            {
                return new PeopleResult(PeopleOutcome.Invalid, FieldShaping.NotEditable, FieldErrors: new Dictionary<string, string[]> { ["toleranceAmount"] = [FieldShaping.NotEditable] });
            }
        }

        if (await db.Set<ParallelRun>().AsNoTracking().AnyAsync(r => r.PayRunId == payRun.Id, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(AlreadyExists);
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == payRun.PayPeriodId, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var row = new ParallelRun
        {
            Id = Guid.CreateVersion7(now), CompanyId = payRun.CompanyId, PayRunId = payRun.Id, CurrencyCode = payRun.CurrencyCode, LegacyLabel = label, PeriodStart = period.StartDate, PeriodEnd = period.EndDate,
            Tolerance = request.ToleranceAmount is { } a ? ParallelRules.Round(a) : null, TolerancePercent = request.TolerancePercent, VersionNo = 1, CompareNo = 0, Status = ParallelStatuses.Draft,
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Set<ParallelRun>().Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName ?? "errors.data.conflict");
        }

        return new PeopleResult(PeopleOutcome.Created, Body: await ViewAsync(row, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PeopleResult> SetToleranceAsync(Guid id, ParallelToleranceRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (run, failure) = await FindAsync(id, ParallelPermissions.Manage, "update", cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (ParallelRules.CheckTolerance(request.Amount, request.Percent) is { } bad)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["tolerance"] = [bad] });
        }

        if (run!.Status is ParallelStatuses.SignedOff or ParallelStatuses.Superseded)
        {
            return PeopleResult.Conflict(NotEditable, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        var map = await fields.ForAsync(ParallelRunAccess.Fields, "manage", run.CompanyId, cancellationToken).ConfigureAwait(false);
        if (!map.CanEdit("tolerance"))
        {
            return new PeopleResult(PeopleOutcome.Invalid, FieldShaping.NotEditable, FieldErrors: new Dictionary<string, string[]> { ["amount"] = [FieldShaping.NotEditable] });
        }

        run.Tolerance = ParallelRules.Round(request.Amount!.Value);
        run.TolerancePercent = request.Percent;
        EmploymentApplier.Bump(run, clock.UtcNow, actor.UserId);
        return await SaveAsync(run, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ shared

    /// <summary>Loads the comparison (tracked) with the permission and the data scope; the failure to answer with when it cannot be used.</summary>
    private async Task<(ParallelRun? Run, PeopleResult? Failure)> FindAsync(Guid id, string permission, string action, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(permission, cancellationToken).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var run = await db.Set<ParallelRun>().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (run is null || !await scope.AllowsAsync(run, ParallelRunAccess.Scope, permission[(permission.LastIndexOf('.') + 1)..], Source, cancellationToken).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        return (run, null);
    }

    private async Task<PeopleResult> SaveAsync(ParallelRun run, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName ?? "errors.data.conflict");
        }

        return new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(run, cancellationToken).ConfigureAwait(false));
    }

    private async Task<Dictionary<string, object?>> ViewAsync(ParallelRun r, CancellationToken cancellationToken)
    {
        var runNo = await db.Set<PayRun>().AsNoTracking().Where(p => p.Id == r.PayRunId).Select(p => p.RunNo).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var map = await fields.ForAsync(ParallelRunAccess.Fields, "read", r.CompanyId, cancellationToken).ConfigureAwait(false);
        var view = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = r.Id, ["companyId"] = r.CompanyId, ["payRunId"] = r.PayRunId, ["runNo"] = runNo, ["legacyLabel"] = r.LegacyLabel, ["periodStart"] = r.PeriodStart, ["periodEnd"] = r.PeriodEnd,
            ["currencyCode"] = r.CurrencyCode, ["versionNo"] = r.VersionNo, ["compareNo"] = r.CompareNo, ["status"] = r.Status, ["current"] = r.SupersededAt is null, ["rowCount"] = r.RowCount,
            ["fileId"] = r.FileId, ["importedBy"] = r.ImportedBy, ["importedAt"] = r.ImportedAt, ["comparedBy"] = r.ComparedBy, ["comparedAt"] = r.ComparedAt, ["signedOffBy"] = r.SignedOffBy,
            ["signedOffAt"] = r.SignedOffAt, ["supersededAt"] = r.SupersededAt, ["tolerancePercent"] = r.TolerancePercent, ["toleranceSet"] = r.Tolerance is not null && r.TolerancePercent is not null,
            ["rowVersion"] = r.RowVersion,
        };
        if (map.Of("tolerance") >= FieldAccessLevel.ReadOnly)
        {
            view["tolerance"] = r.Tolerance;
        }

        if (map.Of("summary") >= FieldAccessLevel.ReadOnly && r.Summary is not null)
        {
            view["summary"] = r.Summary.RootElement.Clone();
        }

        return view;
    }

    private static decimal Money(decimal value) => ParallelRules.Round(value);
}

/// <summary>The statuses of a comparison (the database check lists the same).</summary>
internal static class ParallelStatuses
{
    public const string Draft = "draft";
    public const string Imported = "imported";
    public const string Compared = "compared";
    public const string SignedOff = "signed_off";
    public const string Superseded = "superseded";
}
