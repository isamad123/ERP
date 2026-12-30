using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Notifications;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Interviews, their panels, availability and invitations (slice S1.66b Build item 11; FR-HRM-REC-06). A recruiter schedules a round with a panel of current employees of
/// the company; the server warns (never blocks) about a panel member's approved leave, duty, weekly off, holiday or another interview at the time, read through the
/// attendance readers, and no calendar is integrated: the candidate's e-mail carries an iCalendar file and the panel finds the same file in the app. A reschedule keeps
/// its count and reason and puts every panel reply back to pending. A panel member sees their own interviews and, for each, the candidate's name and the profile the
/// candidate typed (nothing else of the application: R-937), access-logged; scorecards of the interview are made for the panel at scheduling when a template is named.
/// </summary>
internal sealed class InterviewService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISensitiveAccessLog accessLog,
    ISettings settings,
    IDirectEmails emails,
    IApprovedLeaveDays leave,
    IApprovedDutyDays duty,
    IEffectiveShiftReader shifts,
    EmploymentApplier applier,
    ApplicationFlow flow) : IInterviewService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];
    private const int MaxPanel = 10;
    private const int LinkLength = 500;
    private const int PlaceLength = 200;
    private const int ReasonLength = 500;

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ reads

    public async Task<PeopleResult> ListAsync(InterviewQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (page, size) = RecruitmentSupport.Paging(query.Page, query.PageSize);
        var rows = db.Set<Interview>().AsNoTracking();
        List<Guid> own = [];
        if (query.Mine)
        {
            if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardsSubmit, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            own = await OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
            rows = rows.Where(i => db.Set<InterviewPanel>().Any(p => p.InterviewId == i.Id && own.Contains(p.InterviewerEmploymentId)));
        }
        else
        {
            if (!await permissions.HasPermissionAsync(RecruitmentPermissions.InterviewsRead, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            var apps = await scope.ApplyActionAsync(db.Set<JobApplication>().AsNoTracking(), ApplicationAccess.Scope, RecruitmentPermissions.InterviewsRead, Source, cancellationToken).ConfigureAwait(false);
            rows = rows.Where(i => apps.Any(a => a.Id == i.ApplicationId));
            if (query.ApplicationId is { } application)
            {
                rows = rows.Where(i => i.ApplicationId == application);
            }
        }

        // Interviews of a posting the caller applied for are not theirs to read as staff or panel (R-3959); their own stand on their own application's page.
        var applied = await OwnApplications.PostingsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        if (applied.Count > 0)
        {
            if (!query.Mine && query.ApplicationId is { } chosen && await PostingOfAsync(chosen, cancellationToken).ConfigureAwait(false) is { } its && applied.Contains(its.Id))
            {
                return PeopleResult.Forbidden(RecruitmentErrors.OwnPosting);
            }

            rows = rows.Where(i => !db.Set<JobApplication>().Any(a => a.Id == i.ApplicationId && applied.Contains(a.PostingId)));
        }

        if (query.From is { } from)
        {
            rows = rows.Where(i => i.EndsAt >= from);
        }

        if (query.To is { } to)
        {
            rows = rows.Where(i => i.StartsAt <= to);
        }

        if (!string.IsNullOrEmpty(query.Status))
        {
            rows = rows.Where(i => i.Status == query.Status);
        }

        var total = await rows.CountAsync(cancellationToken).ConfigureAwait(false);
        var list = await rows.OrderBy(i => i.StartsAt).ThenBy(i => i.Id).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<JsonObject>();
        foreach (var interview in list)
        {
            items.Add(await ViewAsync(interview, query.Mine, own, cancellationToken).ConfigureAwait(false));
        }

        if (query.Mine && items.Count > 0)
        {
            await accessLog.RecordAsync("hrm.candidates", null, ["first_name", "last_name"], "view", items.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { total, page, pageSize = size, items });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var interview = await db.Set<Interview>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, cancellationToken).ConfigureAwait(false);
        if (interview is null)
        {
            return PeopleResult.NotFound;
        }

        var access = await AccessAsync(interview, cancellationToken).ConfigureAwait(false);
        if (access == Reach.None)
        {
            return PeopleResult.NotFound;
        }

        if (await OwnPostingAsync(interview, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var own = await OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var view = await ViewAsync(interview, access == Reach.Panel, own, cancellationToken).ConfigureAwait(false);
        if (access == Reach.Panel)
        {
            await accessLog.RecordAsync("hrm.candidates", null, ["first_name", "last_name"], "view", 1, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: view);
    }

    public async Task<(PeopleResult Result, string? Ics)> IcsAsync(Guid id, CancellationToken cancellationToken)
    {
        var interview = await db.Set<Interview>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, cancellationToken).ConfigureAwait(false);
        if (interview is null || await AccessAsync(interview, cancellationToken).ConfigureAwait(false) == Reach.None)
        {
            return (PeopleResult.NotFound, null);
        }

        if (await OwnPostingAsync(interview, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return (applied, null);
        }

        var posting = await PostingOfAsync(interview.ApplicationId, cancellationToken).ConfigureAwait(false);
        return (new PeopleResult(PeopleOutcome.Done), Calendar(interview, posting?.Title ?? string.Empty, cancelled: interview.Status == "cancelled"));
    }

    public async Task<PeopleResult> AvailabilityAsync(AvailabilityQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.InterviewsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (query.Employments.Count is 0 or > MaxPanel || query.To <= query.From || query.To - query.From > TimeSpan.FromDays(14))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["range"] = [PipelineErrors.InterviewTimes] });
        }

        var application = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == query.ApplicationId, cancellationToken).ConfigureAwait(false);
        if (application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.InterviewsManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var employments = await db.Set<Employment>().AsNoTracking().Where(e => query.Employments.Contains(e.Id) && CurrentStatuses.Contains(e.Status) && e.CompanyId == application.CompanyId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var visible = employments.Select(e => e.Id).ToHashSet(); // the company's current employees only; the answer holds employee numbers, never a person's record
        var result = new List<JsonObject>();
        foreach (var e in employments.Where(e => visible.Contains(e.Id)))
        {
            var conflicts = await ConflictsAsync(e, query.From, query.To, null, cancellationToken).ConfigureAwait(false);
            result.Add(new JsonObject { ["employmentId"] = e.Id, ["employeeNo"] = e.EmployeeNo, ["conflicts"] = new JsonArray([.. conflicts]) });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items = result });
    }

    // ------------------------------------------------------------------ writes

    public async Task<PeopleResult> ScheduleAsync(Guid applicationId, InterviewWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.InterviewsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var (mode, link, place) = Where(write.Mode, write.Link, write.Location, errors);
        if (write.StartsAt is null || write.EndsAt is null || write.EndsAt <= write.StartsAt || write.EndsAt - write.StartsAt > TimeSpan.FromHours(12))
        {
            errors["startsAt"] = [PipelineErrors.InterviewTimes];
        }

        var panelIds = write.Panel?.Distinct().ToList() ?? [];
        if (panelIds.Count is 0 or > MaxPanel)
        {
            errors["panel"] = [PipelineErrors.PanelInvalid];
        }

        if (write.Round is < 1 or > 20)
        {
            errors["round"] = [RecruitmentErrors.Invalid];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {applicationId} for update", cancellationToken).ConfigureAwait(false);
            var application = await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false);
            if (application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.InterviewsManage, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
            {
                return applied;
            }

            if (application.Status != RecruitmentCodes.Active)
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotActive);
            }

            if (application.ReviewNeeded && application.ReviewedAt is null)
            {
                return PeopleResult.Conflict(PipelineErrors.ReviewPending);
            }

            var panel = await db.Set<Employment>().AsNoTracking().Where(e => panelIds.Contains(e.Id) && CurrentStatuses.Contains(e.Status) && e.CompanyId == application.CompanyId).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (panel.Count != panelIds.Count)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["panel"] = [PipelineErrors.PanelInvalid] });
            }

            ScorecardTemplate? template = null;
            if (write.TemplateId is { } templateId)
            {
                template = await db.Set<ScorecardTemplate>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == templateId && t.CompanyId == application.CompanyId && t.IsActive && !t.IsDeleted, cancellationToken).ConfigureAwait(false);
                if (template is null)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["templateId"] = [PipelineErrors.TemplateNone] });
                }
            }

            var now = clock.UtcNow;
            var posting = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == application.PostingId, cancellationToken).ConfigureAwait(false);
            var (pipeline, stages) = await flow.PipelineOfAsync(posting, cancellationToken).ConfigureAwait(false);
            var round = write.Round ?? (await db.Set<Interview>().Where(i => i.ApplicationId == applicationId).MaxAsync(i => (int?)i.Round, cancellationToken).ConfigureAwait(false) ?? 0) + 1;
            var interview = new Interview
            {
                Id = Guid.CreateVersion7(now),
                ApplicationId = applicationId,
                Round = round,
                StartsAt = write.StartsAt!.Value,
                EndsAt = write.EndsAt!.Value,
                Mode = mode!,
                Link = link,
                Location = place,
                RescheduleCount = 0,
                Status = "scheduled",
                StageId = PipelineRules.Effective(ApplicationFlow.Rules(stages), application.StageId)?.Id,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(interview);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // a row another row's foreign key needs is saved before it
            var blind = template is not null && await BlindAsync(application.CompanyId, pipeline, cancellationToken).ConfigureAwait(false);
            foreach (var e in panel)
            {
                db.Add(new InterviewPanel
                {
                    Id = Guid.CreateVersion7(now),
                    InterviewId = interview.Id,
                    InterviewerEmploymentId = e.Id,
                    Response = "pending",
                    CreatedAt = now,
                    CreatedBy = actor.UserId,
                    UpdatedAt = now,
                    UpdatedBy = actor.UserId,
                    RowVersion = 1,
                });
                if (template is not null)
                {
                    db.Add(new Scorecard
                    {
                        Id = Guid.CreateVersion7(now),
                        ApplicationId = applicationId,
                        InterviewId = interview.Id,
                        TemplateId = template.Id,
                        InterviewerEmploymentId = e.Id,
                        Status = "draft",
                        Blind = blind,
                        CreatedAt = now,
                        CreatedBy = actor.UserId,
                        UpdatedAt = now,
                        UpdatedBy = actor.UserId,
                        RowVersion = 1,
                    });
                }
            }

            var zone = await applier.ZoneAsync(application.CompanyId, cancellationToken).ConfigureAwait(false);
            var warnings = new List<JsonNode>();
            foreach (var e in panel)
            {
                foreach (var conflict in await ConflictsAsync(e, interview.StartsAt, interview.EndsAt, null, cancellationToken).ConfigureAwait(false))
                {
                    warnings.Add(conflict);
                }
            }

            foreach (var e in panel)
            {
                RaisePanel(RecruitmentNames.PanelInvitedEvent, interview, posting, e, zone, now, null);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await InviteCandidateAsync(application, posting, interview, zone, update: false, cancellationToken).ConfigureAwait(false);
            var view = await ViewAsync(interview, false, [], cancellationToken).ConfigureAwait(false);
            view["warnings"] = new JsonArray([.. warnings]);
            return new PeopleResult(PeopleOutcome.Created, Body: view);
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RescheduleAsync(Guid id, InterviewChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.InterviewsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = change.Reason?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(reason) || reason.Length > ReasonLength)
        {
            errors["reason"] = [string.IsNullOrEmpty(reason) ? RecruitmentErrors.Required : RecruitmentErrors.TooLong];
        }

        if (change.StartsAt is null || change.EndsAt is null || change.EndsAt <= change.StartsAt || change.EndsAt - change.StartsAt > TimeSpan.FromHours(12))
        {
            errors["startsAt"] = [PipelineErrors.InterviewTimes];
        }

        var (mode, link, place) = Where(change.Mode, change.Link, change.Location, errors);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (interview, application, refused) = await LockedAsync(id, change.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (interview!.Status != "scheduled")
            {
                return PeopleResult.Conflict(PipelineErrors.NotScheduled);
            }

            var now = clock.UtcNow;
            interview.StartsAt = change.StartsAt!.Value;
            interview.EndsAt = change.EndsAt!.Value;
            interview.Mode = mode!;
            interview.Link = link;
            interview.Location = place;
            interview.RescheduleCount++;
            interview.ChangeReason = reason;
            interview.RemindedFor = null;
            EmploymentApplier.Bump(interview, now, actor.UserId);
            var panelRows = await db.Set<InterviewPanel>().Where(p => p.InterviewId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var p in panelRows)
            {
                p.Response = "pending";
                p.RespondedAt = null;
                EmploymentApplier.Bump(p, now, actor.UserId);
            }

            var posting = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == application!.PostingId, cancellationToken).ConfigureAwait(false);
            var zone = await applier.ZoneAsync(application!.CompanyId, cancellationToken).ConfigureAwait(false);
            var members = await db.Set<Employment>().AsNoTracking().Where(e => panelRows.Select(p => p.InterviewerEmploymentId).Contains(e.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
            var warnings = new List<JsonNode>();
            foreach (var e in members)
            {
                foreach (var conflict in await ConflictsAsync(e, interview.StartsAt, interview.EndsAt, interview.Id, cancellationToken).ConfigureAwait(false))
                {
                    warnings.Add(conflict);
                }

                RaisePanel(RecruitmentNames.PanelChangedEvent, interview, posting, e, zone, now, "rescheduled");
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await InviteCandidateAsync(application, posting, interview, zone, update: true, cancellationToken).ConfigureAwait(false);
            var view = await ViewAsync(interview, false, [], cancellationToken).ConfigureAwait(false);
            view["warnings"] = new JsonArray([.. warnings]);
            return new PeopleResult(PeopleOutcome.Done, Body: view);
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CancelAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.InterviewsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = action.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > ReasonLength)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [string.IsNullOrEmpty(reason) ? RecruitmentErrors.Required : RecruitmentErrors.TooLong] });
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (interview, application, refused) = await LockedAsync(id, action.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (interview!.Status != "scheduled")
            {
                return PeopleResult.Conflict(PipelineErrors.NotScheduled);
            }

            var now = clock.UtcNow;
            interview.Status = "cancelled";
            interview.ChangeReason = reason;
            EmploymentApplier.Bump(interview, now, actor.UserId);
            var posting = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == application!.PostingId, cancellationToken).ConfigureAwait(false);
            var zone = await applier.ZoneAsync(application!.CompanyId, cancellationToken).ConfigureAwait(false);
            var panelIds = await db.Set<InterviewPanel>().AsNoTracking().Where(p => p.InterviewId == id).Select(p => p.InterviewerEmploymentId).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var e in await db.Set<Employment>().AsNoTracking().Where(e => panelIds.Contains(e.Id)).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                RaisePanel(RecruitmentNames.PanelChangedEvent, interview, posting, e, zone, now, "cancelled");
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await InviteCandidateAsync(application, posting, interview, zone, update: true, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id, status = interview.Status, rowVersion = interview.RowVersion });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CompleteAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.InterviewsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (interview, _, refused) = await LockedAsync(id, action.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (interview!.Status != "scheduled" || interview.StartsAt > clock.UtcNow)
            {
                return PeopleResult.Conflict(PipelineErrors.NotScheduled);
            }

            interview.Status = "completed";
            EmploymentApplier.Bump(interview, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id, status = interview.Status, rowVersion = interview.RowVersion });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RespondAsync(Guid id, PanelResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardsSubmit, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (response.Response is not ("accepted" or "declined"))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["response"] = [RecruitmentErrors.Invalid] });
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var own = await OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.interviews where id = {id} for update", cancellationToken).ConfigureAwait(false);
            var interview = await db.Set<Interview>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, cancellationToken).ConfigureAwait(false);
            var member = interview is null ? null : await db.Set<InterviewPanel>().FirstOrDefaultAsync(p => p.InterviewId == id && own.Contains(p.InterviewerEmploymentId), cancellationToken).ConfigureAwait(false);
            if (interview is null || member is null)
            {
                return PeopleResult.NotFound;
            }

            if (interview.Status != "scheduled")
            {
                return PeopleResult.Conflict(PipelineErrors.NotScheduled);
            }

            // Who applied for the posting may still say that they do not come, never that they do (R-3959).
            if (response.Response == "accepted" && await OwnPostingAsync(interview, cancellationToken).ConfigureAwait(false) is { } applied)
            {
                return applied;
            }

            member.Response = response.Response;
            member.RespondedAt = clock.UtcNow;
            EmploymentApplier.Bump(member, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id, response = member.Response });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    private enum Reach
    {
        None,
        Staff,
        Panel,
    }

    private async Task<Reach> AccessAsync(Interview interview, CancellationToken ct)
    {
        if (await permissions.HasPermissionAsync(RecruitmentPermissions.InterviewsRead, ct).ConfigureAwait(false))
        {
            var application = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == interview.ApplicationId, ct).ConfigureAwait(false);
            if (application is not null && await scope.AllowsActionAsync(application, ApplicationAccess.Scope, RecruitmentPermissions.InterviewsRead, Source, ct).ConfigureAwait(false))
            {
                return Reach.Staff;
            }
        }

        if (await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardsSubmit, ct).ConfigureAwait(false))
        {
            var own = await OwnEmploymentsAsync(ct).ConfigureAwait(false);
            if (await db.Set<InterviewPanel>().AsNoTracking().AnyAsync(p => p.InterviewId == interview.Id && own.Contains(p.InterviewerEmploymentId), ct).ConfigureAwait(false))
            {
                return Reach.Panel;
            }
        }

        return Reach.None;
    }

    /// <summary>The refusal when the caller applied for the posting of this interview themselves (R-3959).</summary>
    private async Task<PeopleResult?> OwnPostingAsync(Interview interview, CancellationToken ct) =>
        await PostingOfAsync(interview.ApplicationId, ct).ConfigureAwait(false) is { } posting ? await OwnApplications.RefusalAsync(db, posting.Id, actor.UserId, ct).ConfigureAwait(false) : null;

    internal async Task<List<Guid>> OwnEmploymentsAsync(CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);

    private async Task<(Interview? Interview, JobApplication? Application, PeopleResult? Refusal)> LockedAsync(Guid id, long? rowVersion, CancellationToken ct)
    {
        if (rowVersion is null)
        {
            return (null, null, PeopleResult.Invalid(PersonServiceKeys.RowVersionRequired));
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.interviews where id = {id} for update", ct).ConfigureAwait(false);
        var interview = await db.Set<Interview>().FirstOrDefaultAsync(i => i.Id == id, ct).ConfigureAwait(false);
        var application = interview is null ? null : await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == interview.ApplicationId, ct).ConfigureAwait(false);
        if (interview is null || application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.InterviewsManage, Source, ct).ConfigureAwait(false))
        {
            return (null, null, PeopleResult.NotFound);
        }

        if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, ct).ConfigureAwait(false) is { } applied)
        {
            return (null, null, applied);
        }

        return interview.RowVersion != rowVersion ? (null, null, PeopleResult.Conflict(PersonServiceKeys.Concurrency)) : (interview, application, null);
    }

    private async Task<JobPosting?> PostingOfAsync(Guid applicationId, CancellationToken ct) =>
        await (from a in db.Set<JobApplication>().AsNoTracking() join p in db.Set<JobPosting>().AsNoTracking() on a.PostingId equals p.Id where a.Id == applicationId select p).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    private static (string? Mode, string? Link, string? Place) Where(string? mode, string? link, string? place, Dictionary<string, string[]> errors)
    {
        if (mode is not ("in_person" or "virtual"))
        {
            errors["mode"] = [RecruitmentErrors.Invalid];
        }

        var l = link?.Trim();
        if (!string.IsNullOrEmpty(l) && (l.Length > LinkLength || !(l.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || l.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) || l.Any(char.IsControl) || l.Contains(' ', StringComparison.Ordinal)))
        {
            errors["link"] = [RecruitmentErrors.Invalid];
        }

        var p = place?.Trim();
        if (p is { Length: > PlaceLength } || (p is not null && p.Any(char.IsControl)))
        {
            errors["location"] = [RecruitmentErrors.Invalid];
        }

        return (mode, string.IsNullOrEmpty(l) ? null : l, string.IsNullOrEmpty(p) ? null : p);
    }

    private async Task<bool> BlindAsync(Guid companyId, Pipeline? pipeline, CancellationToken ct)
    {
        if (pipeline?.BlindScoring == true)
        {
            return true;
        }

        var value = (await settings.GetAsync(HrmSettingKeys.HrmRecBlindScoring, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.True;
    }

    /// <summary>The panel member's approved leave and duty, weekly off or holiday on the interview's days (company time) and another interview at the same time, as warnings.</summary>
    private async Task<List<JsonNode>> ConflictsAsync(Employment e, DateTimeOffset windowStart, DateTimeOffset windowEnd, Guid? ignore, CancellationToken ct)
    {
        var zone = await applier.ZoneAsync(e.CompanyId, ct).ConfigureAwait(false);
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(windowStart, zone).DateTime);
        var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(windowEnd, zone).DateTime);
        List<JsonNode> result = [];
        foreach (var day in await leave.ForAsync(e.Id, first, last, ct).ConfigureAwait(false))
        {
            result.Add(Warning(e, "leave", day.Date));
        }

        foreach (var day in await duty.ForAsync(e.Id, first, last, ct).ConfigureAwait(false))
        {
            result.Add(Warning(e, "duty", day.Date));
        }

        for (var d = first; d <= last; d = d.AddDays(1))
        {
            var shift = await shifts.ReadAsync(e.Id, d, ct).ConfigureAwait(false);
            if (shift is { DayType: "weekly_off" or "holiday" })
            {
                result.Add(Warning(e, shift.DayType, d));
            }
        }

        var overlapping = await (from p in db.Set<InterviewPanel>().AsNoTracking()
                                 join i in db.Set<Interview>().AsNoTracking() on p.InterviewId equals i.Id
                                 where p.InterviewerEmploymentId == e.Id && i.Status == "scheduled" && i.Id != ignore && i.StartsAt < windowEnd && i.EndsAt > windowStart
                                 select i.Id).ToListAsync(ct).ConfigureAwait(false);
        foreach (var other in overlapping)
        {
            result.Add(new JsonObject { ["employmentId"] = e.Id, ["employeeNo"] = e.EmployeeNo, ["kind"] = "interview", ["interviewId"] = other });
        }

        return result;
    }

    private static JsonObject Warning(Employment e, string kind, DateOnly day) => new()
    {
        ["employmentId"] = e.Id,
        ["employeeNo"] = e.EmployeeNo,
        ["kind"] = kind,
        ["date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
    };

    private void RaisePanel(string type, Interview interview, JobPosting posting, Employment member, TimeZoneInfo zone, DateTimeOffset now, string? change)
    {
        if (member.UserRef is not { } user)
        {
            return;
        }

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["interview_id"] = interview.Id,
            ["posting_title"] = posting.Title,
            ["when"] = When(interview.StartsAt, zone),
            ["round"] = interview.Round.ToString(CultureInfo.InvariantCulture),
            ["recipient_user_id"] = user,
            ["company_id"] = posting.CompanyId,
            ["link"] = "/me/interviews",
        };
        if (change is not null)
        {
            payload["change"] = change;
        }

        applier.RaiseFor(type, "hrm.interviews", interview.Id, now, actor.UserId, payload);
    }

    private static string When(DateTimeOffset at, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private async Task InviteCandidateAsync(JobApplication application, JobPosting posting, Interview interview, TimeZoneInfo zone, bool update, CancellationToken ct)
    {
        var email = await db.Set<Candidate>().AsNoTracking().Where(c => c.Id == application.CandidateId && c.AnonymisedAt == null).Select(c => c.Email).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(email))
        {
            return;
        }

        var transaction = db.Database.CurrentTransaction?.GetDbTransaction() ?? throw new InvalidOperationException("The candidate's invitation is queued in the interview's transaction.");
        var cancelled = interview.Status == "cancelled";
        await emails.QueueAsync(new DirectEmail(email, cancelled ? RecruitmentNames.InterviewCancelledEvent : RecruitmentNames.InterviewInvitedEvent, posting.CompanyId, posting.Language is "ur" ? "ur" : "en",
            new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["posting_title"] = JsonSerializer.SerializeToElement(posting.Title),
                ["when"] = JsonSerializer.SerializeToElement(When(interview.StartsAt, zone)),
                ["place"] = JsonSerializer.SerializeToElement(interview.Link ?? interview.Location ?? string.Empty),
            }, Calendar: Calendar(interview, posting.Title, cancelled)), transaction, ct).ConfigureAwait(false);
        _ = update;
    }

    private string Calendar(Interview interview, string postingTitle, bool cancelled) =>
        IcsWriter.Event("interview-" + interview.Id.ToString("N") + "@erp", clock.UtcNow, interview.StartsAt, interview.EndsAt, "Interview: " + postingTitle, interview.Location, "Round " + interview.Round.ToString(CultureInfo.InvariantCulture), interview.Link, cancelled);

    /// <summary>One interview as JSON: for a panel member (<paramref name="panelView"/>) with the candidate's name and typed profile, for staff with the panel.</summary>
    private async Task<JsonObject> ViewAsync(Interview i, bool panelView, List<Guid> own, CancellationToken ct)
    {
        var posting = await PostingOfAsync(i.ApplicationId, ct).ConfigureAwait(false);
        var panel = await db.Set<InterviewPanel>().AsNoTracking().Where(p => p.InterviewId == i.Id).OrderBy(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => panel.Select(p => p.InterviewerEmploymentId).Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, ct).ConfigureAwait(false);
        var node = new JsonObject
        {
            ["id"] = i.Id,
            ["applicationId"] = i.ApplicationId,
            ["postingTitle"] = posting?.Title,
            ["round"] = i.Round,
            ["startsAt"] = i.StartsAt,
            ["endsAt"] = i.EndsAt,
            ["mode"] = i.Mode,
            ["link"] = i.Link,
            ["location"] = i.Location,
            ["status"] = i.Status,
            ["rescheduleCount"] = i.RescheduleCount,
            ["changeReason"] = i.ChangeReason,
            ["rowVersion"] = i.RowVersion,
            ["panel"] = new JsonArray([.. panel.Select(p => (JsonNode)new JsonObject
            {
                ["employmentId"] = p.InterviewerEmploymentId,
                ["employeeNo"] = numbers.GetValueOrDefault(p.InterviewerEmploymentId),
                ["response"] = p.Response,
                ["respondedAt"] = p.RespondedAt,
                ["mine"] = own.Contains(p.InterviewerEmploymentId),
            })]),
        };
        if (panelView)
        {
            var application = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == i.ApplicationId, ct).ConfigureAwait(false);
            var candidate = application is null ? null : await db.Set<Candidate>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == application.CandidateId, ct).ConfigureAwait(false);
            if (candidate is { AnonymisedAt: null })
            {
                node["candidate"] = new JsonObject
                {
                    ["firstName"] = candidate.FirstName,
                    ["lastName"] = candidate.LastName,
                    ["profile"] = candidate.Profile is null ? null : JsonNode.Parse(candidate.Profile.RootElement.GetRawText()),
                };
            }
        }

        return node;
    }
}
