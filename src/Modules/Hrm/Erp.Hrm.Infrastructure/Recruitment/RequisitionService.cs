using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Positions;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Leave;
using Erp.Hrm.Infrastructure.Positions;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Requisitions (slice S1.66 Build item 1; FR-HRM-REC-01, FR-XM-28 to -30, FR-XM-32). A hiring request names a position (position model) or a unit and grade with a
/// headcount budget (headcount model). It is written as a draft, checked against the vacancy or budget (<see cref="RecruitmentRules.Decide"/>, R-697) and sent to
/// document type <c>hrm.requisition</c>; when the check fails and the setting <c>hrm.rec.requisition_budget_check</c> is on, it goes only with an exception reason and
/// the route then adds the budget owner's step. The requester, the hiring manager and the recruiter are subjects of the approval and never decide it. The number
/// is given gap-free in the approval's transaction (<see cref="RequisitionHandler"/>). A position is stored open from its first day (S1.22a: "planned" is its status
/// before that day), so the approval writes nothing to the position (R-698); a frozen or closed position refuses the request.
/// </summary>
internal sealed class RequisitionService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    IWorkflowService workflow,
    IOrgStructure org,
    IUserDirectory users,
    EmploymentApplier applier,
    ISensitiveAccessLog accessLog,
    Erp.Kernel.Contracts.Metadata.IOptionListReader optionLists) : IRequisitionService
{
    private const int TitleLength = 200;
    private const int TextLength = 2000;
    private static readonly string[] Reserving = [RecruitmentCodes.Pending, RecruitmentCodes.Approved, RecruitmentCodes.Open];
    private static readonly string[] CurrentEmployment = ["pre_joining", "active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> PeopleAsync(Guid? companyId, string? search, CancellationToken cancellationToken)
    {
        if (companyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [PersonService.Required] });
        }

        // The names of a whole company are for whoever looks after its requisitions or interviews. A right that reaches only one's own requisitions (a line manager's) is not that: such a person
        // picks from the employees they may see (R-3609). So the right is asked for a requisition of the company that is nobody's own.
        var anybodys = new Requisition { CompanyId = company, RequisitionNo = string.Empty, Status = RecruitmentCodes.Draft };
        if (!await scope.AllowsActionAsync(anybodys, RequisitionAccess.Scope, RecruitmentPermissions.RequisitionsManage, Source, cancellationToken).ConfigureAwait(false)
            && !await scope.AllowsActionAsync(anybodys, RequisitionAccess.Scope, RecruitmentPermissions.InterviewsManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await PeopleFinder.FindAsync(db, [company], search, currentOnly: true, withSignInOnly: false, cancellationToken).ConfigureAwait(false);
        if (rows.Count > 0)
        {
            await accessLog.RecordAsync(PersonAccess.Fields.Resource, null, ["first_name", "last_name"], "view", rows.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(x => new { employmentId = x.EmploymentId, employeeNo = x.EmployeeNo, name = x.Name }).ToList() });
    }

    public async Task<PeopleResult> ListAsync(RequisitionQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RequisitionsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = db.Set<Requisition>().AsNoTracking();
        if (query.CompanyId is { } company)
        {
            rows = rows.Where(r => r.CompanyId == company);
        }

        if (!string.IsNullOrEmpty(query.Status))
        {
            rows = rows.Where(r => r.Status == query.Status);
        }

        rows = await scope.ApplyAsync(rows, RequisitionAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var (page, size) = RecruitmentSupport.Paging(query.Page, query.PageSize);
        var total = await rows.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await rows.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { total, page, pageSize = size, items = items.Select(Body) });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RequisitionsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Requisition>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        return row is null || !await scope.AllowsAsync(row, RequisitionAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false)
            ? PeopleResult.NotFound
            : new PeopleResult(PeopleOutcome.Done, Body: await NamedAsync(row, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>One request with the names of what it asks for, so whoever may read it needs no right to the lists behind them (G15).</summary>
    private async Task<object> NamedAsync(Requisition row, CancellationToken ct)
    {
        var unit = (await org.FindAsync(OrgRecordKind.OrgUnit, [row.OrgUnitId], ct).ConfigureAwait(false)) is [var u] ? u : null;
        var location = row.LocationId is { } l && (await org.FindAsync(OrgRecordKind.Location, [l], ct).ConfigureAwait(false)) is [var place] ? place : null;
        var grade = row.GradeId is { } g ? await db.Set<Grade>().AsNoTracking().Where(x => x.Id == g).Select(x => x.NameI18n).FirstOrDefaultAsync(ct).ConfigureAwait(false) : null;
        var position = row.PositionId is { } p ? await db.Set<Position>().AsNoTracking().Where(x => x.Id == p).Select(x => new { code = x.PositionCode, title = x.Title }).FirstOrDefaultAsync(ct).ConfigureAwait(false) : null;
        var body = JsonSerializer.SerializeToNode(Body(row), JsonSerializerOptions.Web)!.AsObject();
        body["names"] = JsonSerializer.SerializeToNode(new
        {
            unit = unit?.Name, location = location?.Name, grade = grade?.RootElement, position, employmentType = (await EmploymentKinds.TypesAsync(optionLists, true, ct).ConfigureAwait(false)).FirstOrDefault(t => t.Code == row.EmploymentType)?.Name,
        }, JsonSerializerOptions.Web);
        return body;
    }

    public async Task<PeopleResult> CreateAsync(RequisitionWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RequisitionsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var now = clock.UtcNow;
        var row = new Requisition
        {
            Id = Guid.CreateVersion7(now),
            RequisitionNo = string.Empty,
            Status = RecruitmentCodes.Draft,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        var refusal = await ApplyAsync(row, write, creating: true, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (!await scope.AllowsAsync(row, RequisitionAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: Body(row));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateAsync(Guid id, RequisitionWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RequisitionsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(id, write.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (row!.Status != RecruitmentCodes.Draft)
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotDraft);
            }

            var problem = await ApplyAsync(row, write, creating: false, cancellationToken).ConfigureAwait(false);
            if (problem is not null)
            {
                return problem;
            }

            if (!await scope.AllowsAsync(row, RequisitionAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
            }

            EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: Body(row));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CheckAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RequisitionsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Requisition>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, RequisitionAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var (decision, refusal) = await DecideAsync(row, cancellationToken).ConfigureAwait(false);
        return refusal ?? new PeopleResult(PeopleOutcome.Done, Body: CheckBody(decision!, await ExceptionNeededAsync(row.CompanyId, decision!, cancellationToken).ConfigureAwait(false)));
    }

    public async Task<PeopleResult> SubmitAsync(Guid id, RequisitionSubmit submit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(submit);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RequisitionsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = submit.ExceptionReason?.Trim();
        if (reason is { Length: > TextLength })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["exceptionReason"] = [RecruitmentErrors.TooLong] });
        }

        try
        {
            return await RecruitmentSupport.InTransactionAsync(db, async () =>
            {
                var (row, refused) = await LockedAsync(id, submit.RowVersion, cancellationToken).ConfigureAwait(false);
                if (refused is not null)
                {
                    return refused;
                }

                if (row!.Status != RecruitmentCodes.Draft)
                {
                    return PeopleResult.Conflict(RecruitmentErrors.NotDraft);
                }

                if (!await scope.AllowsAsync(row, RequisitionAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
                {
                    return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
                }

                // Two requests for the same target are checked one after the other, so they cannot both take the last place.
                var target = await TargetKeyAsync(row, cancellationToken).ConfigureAwait(false);
                await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"requisition:" + row.CompanyId + ":" + target}, 0))", cancellationToken).ConfigureAwait(false);
                var (decision, refusal) = await DecideAsync(row, cancellationToken).ConfigureAwait(false);
                if (refusal is not null)
                {
                    return refusal;
                }

                var exception = await ExceptionNeededAsync(row.CompanyId, decision!, cancellationToken).ConfigureAwait(false);
                if (exception && string.IsNullOrEmpty(reason))
                {
                    return PeopleResult.Conflict(decision!.Result == BudgetDecision.NoBudget ? RecruitmentErrors.NoBudget : RecruitmentErrors.NoVacancy,
                        new Dictionary<string, object?> { ["check"] = CheckBody(decision, exception) });
                }

                if (!exception && !string.IsNullOrEmpty(reason))
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["exceptionReason"] = [RecruitmentErrors.ExceptionNotNeeded] });
                }

                var now = clock.UtcNow;
                var resubmit = row.WorkflowInstanceId is not null; // returned to the requester: the same request starts again (S1.10 ruling Q7)
                row.BudgetCheck = RecruitmentSupport.Doc(CheckBody(decision!, exception));
                row.ExceptionReason = exception ? reason : null;
                row.Status = RecruitmentCodes.Pending;
                row.SubmittedAt = now;
                row.SubmittedBy = actor.UserId;
                EmploymentApplier.Bump(row, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["company"] = RecruitmentSupport.Json(row.CompanyId.ToString()),
                    ["unit"] = RecruitmentSupport.Json(row.OrgUnitId.ToString()),
                    ["job_title"] = RecruitmentSupport.Json(row.JobTitle),
                    ["headcount"] = RecruitmentSupport.Json(row.Headcount),
                    ["exception"] = RecruitmentSupport.Json(exception),
                };
                var subjects = new List<Guid>();
                if (row.HiringManagerEmploymentId is { } manager)
                {
                    var hiring = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == manager, cancellationToken).ConfigureAwait(false);
                    if (hiring?.UserRef is { } hiringUser)
                    {
                        values["hiring_manager"] = RecruitmentSupport.Json(hiringUser.ToString());
                        subjects.Add(hiringUser);
                    }

                    if (await LeaveWorkflowValues.LineManagerAsync(db, manager, today, cancellationToken).ConfigureAwait(false) is { } line)
                    {
                        values["line_manager"] = RecruitmentSupport.Json(line.ToString());
                    }
                }

                if (row.RecruiterUserId is { } recruiter)
                {
                    values["recruiter"] = RecruitmentSupport.Json(recruiter.ToString());
                    subjects.Add(recruiter);
                }

                subjects.Add(row.CreatedBy); // review S1.66 L3: the person who drafted it never decides it, whoever sends it

                var tx = db.Database.CurrentTransaction!.GetDbTransaction();
                var started = resubmit
                    ? await workflow.ResubmitAsync(RecruitmentNames.RequisitionDocumentType, row.Id, values, tx, cancellationToken).ConfigureAwait(false)
                    : await workflow.StartAsync(new WorkflowStartRequest(RecruitmentNames.RequisitionDocumentType, row.Id, row.CompanyId, [.. subjects.Distinct()], values), tx, cancellationToken).ConfigureAwait(false);
                row.WorkflowInstanceId = started.InstanceId;
                EmploymentApplier.Bump(row, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return new PeopleResult(PeopleOutcome.Pending, Body: Body(row));
            }, Refusal, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
    }

    public Task<PeopleResult> CancelAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken) =>
        EndAsync(id, action, RecruitmentCodes.Cancelled, [RecruitmentCodes.Draft, RecruitmentCodes.Approved], cancellationToken);

    public Task<PeopleResult> CloseAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken) =>
        EndAsync(id, action, RecruitmentCodes.Closed, [RecruitmentCodes.Approved, RecruitmentCodes.Open, RecruitmentCodes.Filled], cancellationToken);

    private async Task<PeopleResult> EndAsync(Guid id, RecruitmentAction action, string to, string[] from, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RequisitionsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = action.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > TextLength)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [string.IsNullOrEmpty(reason) ? RecruitmentErrors.Required : RecruitmentErrors.TooLong] });
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(id, action.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (!from.Contains(row!.Status, StringComparer.Ordinal))
            {
                return PeopleResult.Conflict(RecruitmentErrors.BadStatus);
            }

            if (!await scope.AllowsAsync(row, RequisitionAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
            }

            // Its published postings close with it: a closed request takes no more applications. Not by somebody who applied for one of them (R-3959).
            var own = await OwnApplications.PostingsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
            if (own.Count > 0 && await db.Set<JobPosting>().AnyAsync(p => p.RequisitionId == row.Id && own.Contains(p.Id), cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(RecruitmentErrors.OwnPosting);
            }

            var now = clock.UtcNow;
            var postings = await db.Set<JobPosting>().Where(p => p.RequisitionId == row.Id && p.Status != RecruitmentCodes.Closed).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var posting in postings)
            {
                posting.Status = RecruitmentCodes.Closed;
                posting.ClosedAt = now;
                posting.ClosedBy = actor.UserId;
                EmploymentApplier.Bump(posting, now, actor.UserId);
            }

            row.Status = to;
            row.EndReason = reason;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: Body(row));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<(Requisition? Row, PeopleResult? Refusal)> LockedAsync(Guid id, long? rowVersion, CancellationToken ct)
    {
        if (rowVersion is null)
        {
            return (null, PeopleResult.Invalid(PersonServiceKeys.RowVersionRequired));
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.requisitions where id = {id} for update", ct).ConfigureAwait(false);
        var row = await db.Set<Requisition>().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, RequisitionAccess.Scope, "read", Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        return row.RowVersion != rowVersion ? (null, PeopleResult.Conflict(PersonServiceKeys.Concurrency)) : (row, null);
    }

    /// <summary>Checks and copies the written values onto the row (company only when creating); null when they are fine.</summary>
    private async Task<PeopleResult?> ApplyAsync(Requisition row, RequisitionWrite write, bool creating, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var company = creating ? write.CompanyId : row.CompanyId;
        if (company is null)
        {
            errors["companyId"] = [RecruitmentErrors.Required];
        }

        var title = write.JobTitle?.Trim() ?? (creating ? null : row.JobTitle);
        if (string.IsNullOrEmpty(title) || title.Length > TitleLength)
        {
            errors["jobTitle"] = [string.IsNullOrEmpty(title) ? RecruitmentErrors.Required : RecruitmentErrors.TooLong];
        }

        var headcount = write.Headcount ?? (creating ? null : row.Headcount);
        if (headcount is null or < 1 or > 10_000)
        {
            errors["headcount"] = [headcount is null ? RecruitmentErrors.Required : RecruitmentErrors.Invalid];
        }

        var justification = write.Justification?.Trim();
        if (justification is { Length: > TextLength })
        {
            errors["justification"] = [RecruitmentErrors.TooLong];
        }

        var type = write.EmploymentType?.Trim();
        if (type is { Length: > 40 })
        {
            errors["employmentType"] = [RecruitmentErrors.TooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var cleared = (write.Clear ?? []).ToHashSet(StringComparer.Ordinal);
        var companyId = company!.Value;
        var companies = await org.FindAsync(OrgRecordKind.Company, [companyId], ct).ConfigureAwait(false);
        if (companies.Count == 0)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [RecruitmentErrors.NotInCompany] });
        }

        var positionId = write.PositionId ?? (creating || cleared.Contains("positionId") ? null : row.PositionId);
        var unitId = write.OrgUnitId ?? (creating ? null : row.OrgUnitId);
        var gradeId = write.GradeId ?? (creating || cleared.Contains("gradeId") ? null : row.GradeId);
        var locationId = write.LocationId ?? (creating || cleared.Contains("locationId") ? null : row.LocationId);
        if (positionId is { } p)
        {
            var position = await db.Set<Position>().AsNoTracking().Where(x => x.Id == p && x.CompanyId == companyId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (position is null)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["positionId"] = [RecruitmentErrors.NotInCompany] });
            }

            if (unitId is { } u && u != position.OrgUnitId)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["orgUnitId"] = [RecruitmentErrors.PositionUnitDiffers] });
            }

            unitId = position.OrgUnitId;
            gradeId ??= position.GradeId;
            locationId ??= position.LocationId;
        }

        if (unitId is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["orgUnitId"] = [RecruitmentErrors.Required] });
        }

        if ((await org.FindAsync(OrgRecordKind.OrgUnit, [unitId.Value], ct).ConfigureAwait(false)) is not [{ IsActive: true } unit] || unit.CompanyId != companyId)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["orgUnitId"] = [RecruitmentErrors.NotInCompany] });
        }

        if (locationId is { } l && ((await org.FindAsync(OrgRecordKind.Location, [l], ct).ConfigureAwait(false)) is not [{ IsActive: true } location] || location.CompanyId != companyId))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["locationId"] = [RecruitmentErrors.NotInCompany] });
        }

        if (gradeId is { } g && !await db.Set<Grade>().AsNoTracking().AnyAsync(x => x.Id == g && x.CompanyId == companyId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["gradeId"] = [RecruitmentErrors.NotInCompany] });
        }

        var managerId = write.HiringManagerEmploymentId ?? (creating || cleared.Contains("hiringManagerEmploymentId") ? null : row.HiringManagerEmploymentId);
        if (managerId is { } m && !await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == m && e.CompanyId == companyId && CurrentEmployment.Contains(e.Status), ct).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["hiringManagerEmploymentId"] = [RecruitmentErrors.NotEmployed] });
        }

        var recruiter = write.RecruiterUserId ?? (creating ? null : row.RecruiterUserId);
        if (recruiter is { } r && r != row.RecruiterUserId && !await users.IsLinkableAsync(r, null, ct).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["recruiterUserId"] = [RecruitmentErrors.UnknownUser] });
        }

        row.CompanyId = companyId;
        row.PositionId = positionId;
        row.OrgUnitId = unitId.Value;
        row.GradeId = gradeId;
        row.LocationId = locationId;
        row.JobTitle = title!;
        row.EmploymentType = string.IsNullOrEmpty(type) ? (creating || cleared.Contains("employmentType") ? null : row.EmploymentType) : type;
        row.Headcount = headcount!.Value;
        row.NeededBy = write.NeededBy ?? (creating || cleared.Contains("neededBy") ? null : row.NeededBy);
        row.Justification = justification ?? (creating || cleared.Contains("justification") ? null : row.Justification);
        row.HiringManagerEmploymentId = managerId;
        row.RecruiterUserId = recruiter;
        return null;
    }

    /// <summary>
    /// The lock of a vacancy decision: the position by its code, as the check counts every version of it (review S1.66 L2), else the unit and grade.
    /// </summary>
    private async Task<string> TargetKeyAsync(Requisition row, CancellationToken ct) => row.PositionId is { } p
        ? "p:" + await db.Set<Position>().AsNoTracking().Where(x => x.Id == p).Select(x => x.PositionCodeLower).FirstAsync(ct).ConfigureAwait(false)
        : "u:" + row.OrgUnitId + ":" + row.GradeId;

    /// <summary>The vacancy or budget decision of the row on the later of the company's today and the position's first day (R-697).</summary>
    private async Task<(BudgetDecision? Decision, PeopleResult? Refusal)> DecideAsync(Requisition row, CancellationToken ct)
    {
        var today = await applier.TodayAsync(row.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var model = await PositionRules.ModelAsync(settings, row.CompanyId, ct).ConfigureAwait(false);
        if (row.PositionId is { } positionId)
        {
            var named = await db.Set<Position>().AsNoTracking().FirstAsync(x => x.Id == positionId, ct).ConfigureAwait(false);
            var rows = await db.Set<Position>().AsNoTracking().Where(x => x.CompanyId == row.CompanyId && x.PositionCodeLower == named.PositionCodeLower).ToListAsync(ct).ConfigureAwait(false);
            var first = rows.Min(x => x.ValidFrom);
            var day = first > today ? first : today;
            var inForce = PositionRules.InForce(rows, day);
            if (inForce is null || inForce.Status is PositionRules.Frozen or PositionRules.Closed)
            {
                return (null, PeopleResult.Conflict(RecruitmentErrors.PositionNotOpen, new Dictionary<string, object?> { ["position"] = named.PositionCode }));
            }

            var ids = rows.Select(x => x.Id).ToList();
            var filled = await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                                join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                                where a.CompanyId == row.CompanyId && a.PositionId != null && ids.Contains(a.PositionId.Value)
                                      && (a.ValidTo == null || a.ValidTo > day)
                                      && CurrentEmployment.Contains(e.Status) && (e.SeparationDate == null || e.SeparationDate >= day)
                                group a by a.EmploymentId into person
                                select (decimal?)person.Max(a => a.Fte)).SumAsync(ct).ConfigureAwait(false) ?? 0m; // whoever holds the position or takes it later, each person once (G15, R-3535)
            var reserved = await db.Set<Requisition>().AsNoTracking()
                .Where(x => x.Id != row.Id && x.CompanyId == row.CompanyId && x.PositionId != null && ids.Contains(x.PositionId.Value) && Reserving.Contains(x.Status))
                .SumAsync(x => (int?)(x.Headcount - db.Set<RequisitionHire>().Count(h => h.RequisitionId == x.Id)), ct).ConfigureAwait(false) ?? 0; // the places still sought: who was hired on it counts as a person
            return (RecruitmentRules.Decide(inForce.BudgetedFte, filled, reserved, row.Headcount), null);
        }

        if (model == OrgModels.Position)
        {
            // The position model plans by positions: a request for a unit alone has no budget to draw on.
            return (RecruitmentRules.Decide(null, 0, 0, row.Headcount), null);
        }

        var budget = await db.Set<HeadcountBudget>().AsNoTracking()
            .Where(b => b.CompanyId == row.CompanyId && b.OrgUnitId == row.OrgUnitId && b.GradeId == row.GradeId && b.ValidFrom <= today && (b.ValidTo == null || b.ValidTo > today))
            .Select(b => (int?)b.SanctionedCount).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var count = await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                           join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                           where a.CompanyId == row.CompanyId && a.OrgUnitId == row.OrgUnitId && (row.GradeId == null || a.GradeId == row.GradeId)
                                 && (a.ValidTo == null || a.ValidTo > today)
                                 && CurrentEmployment.Contains(e.Status) && (e.SeparationDate == null || e.SeparationDate >= today)
                           select a.EmploymentId).Distinct().CountAsync(ct).ConfigureAwait(false);
        var held = await db.Set<Requisition>().AsNoTracking()
            .Where(x => x.Id != row.Id && x.CompanyId == row.CompanyId && x.PositionId == null && x.OrgUnitId == row.OrgUnitId && x.GradeId == row.GradeId && Reserving.Contains(x.Status))
            .SumAsync(x => (int?)(x.Headcount - db.Set<RequisitionHire>().Count(h => h.RequisitionId == x.Id)), ct).ConfigureAwait(false) ?? 0; // the places still sought: who was hired on it counts as a person
        return (RecruitmentRules.Decide(budget, count, held, row.Headcount), null);
    }

    private async Task<bool> ExceptionNeededAsync(Guid companyId, BudgetDecision decision, CancellationToken ct)
    {
        if (decision.Passed)
        {
            return false;
        }

        var value = (await settings.GetAsync(HrmSettingKeys.HrmRecRequisitionBudgetCheck, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind != JsonValueKind.False;
    }

    private static object CheckBody(BudgetDecision d, bool exceptionNeeded) => new
    {
        result = d.Result,
        budget = d.Budget,
        filled = d.Filled,
        reserved = d.Reserved,
        asked = d.Asked,
        exceptionNeeded,
    };

    private static PeopleResult? Refusal(Npgsql.PostgresException pg) => pg.ConstraintName switch
    {
        "ck_requisitions_rules" => PeopleResult.Conflict(RecruitmentErrors.BadStatus),
        "fk_requisitions_grade_id" => PeopleResult.Fields(new Dictionary<string, string[]> { ["gradeId"] = [RecruitmentErrors.NotInCompany] }),
        "fk_requisitions_position_id" => PeopleResult.Fields(new Dictionary<string, string[]> { ["positionId"] = [RecruitmentErrors.NotInCompany] }),
        _ => null,
    };

    internal static object Body(Requisition r) => new
    {
        id = r.Id,
        companyId = r.CompanyId,
        requisitionNo = r.RequisitionNo,
        positionId = r.PositionId,
        orgUnitId = r.OrgUnitId,
        gradeId = r.GradeId,
        locationId = r.LocationId,
        jobTitle = r.JobTitle,
        employmentType = r.EmploymentType,
        headcount = r.Headcount,
        neededBy = r.NeededBy,
        justification = r.Justification,
        budgetCheck = r.BudgetCheck?.RootElement,
        exceptionReason = r.ExceptionReason,
        hiringManagerEmploymentId = r.HiringManagerEmploymentId,
        recruiterUserId = r.RecruiterUserId,
        workflowInstanceId = r.WorkflowInstanceId,
        submittedAt = r.SubmittedAt,
        decidedAt = r.DecidedAt,
        endReason = r.EndReason,
        status = r.Status,
        rowVersion = r.RowVersion,
    };
}

/// <summary>Keys the person services answer with, reused here.</summary>
internal static class PersonServiceKeys
{
    public const string RowVersionRequired = People.PersonService.RowVersionRequired;
    public const string Concurrency = People.PersonService.Concurrency;
}
