using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Positions;
using Erp.Hrm.Contracts.Positions;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Positions;

/// <summary>
/// The job catalogue (slice S1.73a instalment 2; FR-HRM-POS-07, R-960): a job is its code, what it says is a version that holds from a date. A version in force is never
/// edited (the database refuses it, FR-XM-05): a change is a new version from a later date, which ends the one before. Competencies are the customer's own free codes. Every
/// write checks the permission and the data scope; the generated writes of both tables are closed.
/// </summary>
internal sealed class JobService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    Employments.EmploymentApplier applier) : IJobService
{
    public const string CodeTaken = "errors.hrm.job.code_taken";
    public const string NotLatest = "errors.hrm.job.not_latest";
    public const string NotInCompany = "errors.hrm.job.not_in_company";
    public const string IsRetired = "errors.hrm.job.retired";
    public const string NothingChanges = "errors.hrm.job.nothing_changes";
    public const string BadStatus = "errors.hrm.job.bad_status";
    public const string DateAfterStart = "errors.hrm.job.date_after_start";
    public const string DateNotFuture = "errors.hrm.job.date_not_future";

    private DbContextScopeSource Source => new(db);

    // ================================================================== create

    public async Task<PeopleResult> CreateAsync(JobCreateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PositionPermissions.JobsCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var code = request.JobCode?.Trim();
        if (string.IsNullOrEmpty(code))
        {
            errors["jobCode"] = [JobRules.Required];
        }
        else if (code.Length > JobRules.CodeLength)
        {
            errors["jobCode"] = [JobRules.TooLong];
        }

        CheckTexts(errors, request.Title, request.Description, request.Responsibilities, request.Qualifications, titleRequired: true);
        if (request.CompanyId is null)
        {
            errors["companyId"] = [JobRules.Required];
        }

        var (competencies, competencyError) = JobRules.CheckCompetencies(request.Competencies);
        if (competencyError is not null)
        {
            errors["competencies"] = [competencyError];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var company = request.CompanyId!.Value;
        var job = new Job
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = company,
            JobCode = code!,
            Status = JobRules.Active,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        if (!await scope.AllowsAsync(job, JobAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var first = new JobVersion
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = company,
            JobId = job.Id,
            VersionNo = 1,
            Title = request.Title!.Trim(),
            Description = Clean(request.Description),
            Responsibilities = Clean(request.Responsibilities),
            Qualifications = Clean(request.Qualifications),
            Competencies = JobRules.ToJson(competencies!),
            ValidFrom = request.ValidFrom ?? await applier.TodayAsync(company, now, cancellationToken).ConfigureAwait(false),
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        return await InTransactionAsync(async () =>
        {
            db.Add(job);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            db.Add(first);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: Body(job, first));
        }, cancellationToken).ConfigureAwait(false);
    }

    // ================================================================== a new version

    public async Task<PeopleResult> NewVersionAsync(Guid jobId, JobVersionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PositionPermissions.JobsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.EffectiveDate is null)
        {
            errors["effectiveDate"] = [JobRules.Required];
        }

        if (request.ExpectedVersionNo is null)
        {
            errors["expectedVersionNo"] = [JobRules.Required];
        }

        CheckTexts(errors, request.Title, request.Description, request.Responsibilities, request.Qualifications, titleRequired: false);
        if (request.Reason is { Length: > JobRules.TextLength })
        {
            errors["reason"] = [JobRules.TooLong];
        }

        IReadOnlyList<JobCompetency>? competencies = null;
        if (request.Competencies is not null)
        {
            var (clean, error) = JobRules.CheckCompetencies(request.Competencies);
            if (error is not null)
            {
                errors["competencies"] = [error];
            }

            competencies = clean;
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await InTransactionAsync(async () =>
        {
            var job = await LockedAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (job is null || !await scope.AllowsActionAsync(job, JobAccess.Scope, PositionPermissions.JobsUpdate, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (!await scope.AllowsAsync(job, JobAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
            }

            if (job.Status == JobRules.Retired)
            {
                return PeopleResult.Conflict(IsRetired);
            }

            var latest = await db.Set<JobVersion>().Where(v => v.JobId == jobId).OrderByDescending(v => v.VersionNo).FirstAsync(cancellationToken).ConfigureAwait(false);
            if (latest.VersionNo != request.ExpectedVersionNo)
            {
                return PeopleResult.Conflict(PersonService.Concurrency);
            }

            var date = request.EffectiveDate!.Value;
            if (date <= latest.ValidFrom)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["effectiveDate"] = [DateAfterStart] });
            }

            // A version in force is never changed (R-1156, FR-XM-05): a new one starts tomorrow at the earliest, so it never ends the one in force for days already past (review S1.73a L3).
            if (date <= await applier.TodayAsync(job.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["effectiveDate"] = [DateNotFuture] });
            }

            var now = clock.UtcNow;
            var carried = JobRules.FromJson(latest.Competencies);
            var next = new JobVersion
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = job.CompanyId,
                JobId = job.Id,
                VersionNo = latest.VersionNo + 1,
                Title = request.Title?.Trim() ?? latest.Title,
                Description = request.Description is null ? latest.Description : Clean(request.Description),
                Responsibilities = request.Responsibilities is null ? latest.Responsibilities : Clean(request.Responsibilities),
                Qualifications = request.Qualifications is null ? latest.Qualifications : Clean(request.Qualifications),
                Competencies = JobRules.ToJson(competencies ?? carried),
                ChangeReason = Clean(request.Reason),
                ValidFrom = date,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            if ((next.Title, next.Description, next.Responsibilities, next.Qualifications) == (latest.Title, latest.Description, latest.Responsibilities, latest.Qualifications)
                && JobRules.SameCompetencies(carried, competencies ?? carried))
            {
                return PeopleResult.Invalid(NothingChanges);
            }

            await db.KeepUnseenAsync("hrm.job_versions", latest, next, cancellationToken).ConfigureAwait(false); // R-3198

            // The version in force ends first (its end date may be set once), so the exclusion constraint never sees two versions on one day. A later version may already
            // exist only when it was dated in the future: the latest one is the one that is changed, so that case is refused above by the date check.
            PersonMerger.Touch(db, latest, latest.RowVersion, now, actor.UserId);
            latest.ValidTo = date;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            db.Add(next);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: Body(job, next));
        }, cancellationToken).ConfigureAwait(false);
    }

    // ================================================================== retire / reopen

    public async Task<PeopleResult> SetStatusAsync(Guid jobId, JobStatusRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PositionPermissions.JobsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.RowVersion is null)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        if (request.Status is not (JobRules.Active or JobRules.Retired))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["status"] = [BadStatus] });
        }

        return await InTransactionAsync(async () =>
        {
            var job = await LockedAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (job is null || !await scope.AllowsActionAsync(job, JobAccess.Scope, PositionPermissions.JobsUpdate, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (!await scope.AllowsAsync(job, JobAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
            }

            if (job.RowVersion != request.RowVersion)
            {
                return PeopleResult.Conflict(PersonService.Concurrency);
            }

            if (job.Status == request.Status)
            {
                return PeopleResult.Invalid(NothingChanges);
            }

            PersonMerger.Touch(db, job, request.RowVersion.Value, clock.UtcNow, actor.UserId);
            job.Status = request.Status!;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var latest = await db.Set<JobVersion>().AsNoTracking().Where(v => v.JobId == jobId).OrderByDescending(v => v.VersionNo).FirstAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: Body(job, latest));
        }, cancellationToken).ConfigureAwait(false);
    }

    // ================================================================== reads

    public async Task<PeopleResult> DescriptionAsync(Guid jobId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PositionPermissions.JobsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var job = await db.Set<Job>().AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
        if (job is null || !await scope.AllowsAsync(job, JobAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var versions = await db.Set<JobVersion>().AsNoTracking().Where(v => v.JobId == jobId).OrderByDescending(v => v.VersionNo).ToListAsync(cancellationToken).ConfigureAwait(false);
        var day = asOf ?? await applier.TodayAsync(job.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var inForce = versions.FirstOrDefault(v => v.ValidFrom <= day && (v.ValidTo is null || v.ValidTo > day));
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            job = new { id = job.Id, companyId = job.CompanyId, jobCode = job.JobCode, status = job.Status, rowVersion = job.RowVersion },
            asOf = day,
            inForce = inForce is null ? null : VersionBody(inForce),
            versions = versions.Select(VersionBody).ToList(),
        });
    }

    public async Task<PeopleResult> PositionsAsync(Guid jobId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PositionPermissions.JobsRead, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(PositionPermissions.PositionsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var job = await db.Set<Job>().AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
        if (job is null || !await scope.AllowsAsync(job, JobAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var day = asOf ?? await applier.TodayAsync(job.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var rows = await db.Set<Position>().AsNoTracking()
            .Where(p => p.JobId == jobId && p.ValidFrom <= day && (p.ValidTo == null || p.ValidTo > day))
            .OrderBy(p => p.PositionCode).ToListAsync(cancellationToken).ConfigureAwait(false);
        var visible = new List<object>();
        foreach (var p in rows)
        {
            if (await scope.AllowsAsync(p, PositionAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
            {
                visible.Add(new { id = p.Id, positionCode = p.PositionCode, title = p.Title, orgUnitId = p.OrgUnitId, status = p.Status, budgetedFte = p.BudgetedFte });
            }
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { jobId, asOf = day, positions = visible });
    }

    // ================================================================== helpers

    private static void CheckTexts(Dictionary<string, string[]> errors, string? title, string? description, string? responsibilities, string? qualifications, bool titleRequired)
    {
        var t = title?.Trim();
        if (titleRequired && string.IsNullOrEmpty(t))
        {
            errors["title"] = [JobRules.Required];
        }
        else if (t is not null && (t.Length == 0 || t.Length > JobRules.TitleLength))
        {
            errors["title"] = [t.Length == 0 ? JobRules.Required : JobRules.TooLong];
        }

        if (description is { Length: > JobRules.TextLength })
        {
            errors["description"] = [JobRules.TooLong];
        }

        if (responsibilities is { Length: > JobRules.TextLength })
        {
            errors["responsibilities"] = [JobRules.TooLong];
        }

        if (qualifications is { Length: > JobRules.TextLength })
        {
            errors["qualifications"] = [JobRules.TooLong];
        }
    }

    private static string? Clean(string? text)
    {
        var t = text?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }

    private static object Body(Job job, JobVersion version) => new
    {
        id = job.Id,
        companyId = job.CompanyId,
        jobCode = job.JobCode,
        status = job.Status,
        rowVersion = job.RowVersion,
        version = VersionBody(version),
    };

    private static object VersionBody(JobVersion v) => new
    {
        id = v.Id,
        versionNo = v.VersionNo,
        title = v.Title,
        description = v.Description,
        responsibilities = v.Responsibilities,
        qualifications = v.Qualifications,
        competencies = JobRules.FromJson(v.Competencies).Select(c => new { code = c.Code, level = c.Level }).ToList(),
        changeReason = v.ChangeReason,
        validFrom = v.ValidFrom,
        validTo = v.ValidTo,
    };

    /// <summary>The job row, locked for the rest of the transaction (two new versions of one job never plan from the same version).</summary>
    private async Task<Job?> LockedAsync(Guid id, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.jobs where id = {id} for update", ct).ConfigureAwait(false);
        return await db.Set<Job>().FirstOrDefaultAsync(j => j.Id == id, ct).ConfigureAwait(false);
    }

    private async Task<PeopleResult> InTransactionAsync(Func<Task<PeopleResult>> work, CancellationToken ct)
    {
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var result = await work().ConfigureAwait(false);
            if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                db.ChangeTracker.Clear();
            }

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
            return Refusal(pg);
        }
    }

    internal static PeopleResult Refusal(PostgresException pg) => pg.ConstraintName switch
    {
        "uq_jobs_company_id_job_code_lower" => PeopleResult.Fields(new Dictionary<string, string[]> { ["jobCode"] = [CodeTaken] }),
        "ex_job_versions_job_id" => PeopleResult.Fields(new Dictionary<string, string[]> { ["effectiveDate"] = [DateAfterStart] }),
        "fk_jobs_company_id" or "fk_job_versions_company_id" => PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.not_found"] }),
        _ => PersonService.Refusal(pg),
    };
}
