using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Pipelines with their stages, the board of a posting and the movement of applications between stages (slice S1.66b Build item 9; FR-HRM-REC-05). A pipeline serves
/// a job type (or is the company's default); an application with no stage of its own stands in the first stage. A move checks the actions its stage requires before
/// an application leaves it (a knockout the recruiter has not looked at always blocks), writes the stage history, and, when the new stage has a message, queues the
/// candidate's e-mail in the same transaction (so nothing is sent for a move that rolled back). Automatic rejection exists only where a pipeline switched it on, and
/// every one is written to the history with the rule that fired.
/// </summary>
internal sealed class PipelineService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IOptionListReader options,
    IDirectEmails emails,
    ApplicationFlow flow) : IPipelineService
{
    private const int NameLength = 100;
    private const int MaxStages = 30;
    private const int ReasonLength = 500;
    private const int RoleLength = 60;

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ pipelines

    public async Task<PeopleResult> ListAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync("hrm.pipelines.read", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = db.Set<Pipeline>().AsNoTracking().Where(p => !p.IsDeleted);
        if (companyId is { } company)
        {
            rows = rows.Where(p => p.CompanyId == company);
        }

        rows = await scope.ApplyAsync(rows, PipelineAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var list = await rows.OrderBy(p => p.CompanyId).ThenBy(p => p.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = list.Select(p => p.Id).ToList();
        var stages = await db.Set<PipelineStage>().AsNoTracking().Where(s => ids.Contains(s.PipelineId)).OrderBy(s => s.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = list.Select(p => Json(p, stages.Where(s => s.PipelineId == p.Id))).ToList() });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync("hrm.pipelines.read", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Pipeline>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == id && !p.IsDeleted, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, PipelineAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var stages = await db.Set<PipelineStage>().AsNoTracking().Where(s => s.PipelineId == id).OrderBy(s => s.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: Json(row, stages));
    }

    public async Task<PeopleResult> CreateAsync(PipelineWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PipelinesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var now = clock.UtcNow;
        var row = new Pipeline
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = write.CompanyId ?? Guid.Empty,
            Code = write.Code?.Trim() ?? string.Empty,
            IsActive = true,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (write.CompanyId is null)
        {
            errors["companyId"] = [RecruitmentErrors.Required];
        }

        ApplyHeader(row, write, errors, creating: true);
        var stages = BuildStages(row.Id, write.Stages, [], errors, now);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (!await scope.AllowsAsync(row, PipelineAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            if (await db.Set<Pipeline>().AnyAsync(p => p.CompanyId == row.CompanyId && p.Code == row.Code && !p.IsDeleted, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["code"] = [PipelineErrors.CodeTaken] });
            }

            await ClearDefaultAsync(row, cancellationToken).ConfigureAwait(false);
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // a row another row's foreign key needs is saved before it
            db.AddRange(stages.Select(s => s.Row));
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: Json(row, stages.Select(s => s.Row)));
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateAsync(Guid id, PipelineWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PipelinesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (write.RowVersion is null)
        {
            return PeopleResult.Invalid(PersonServiceKeys.RowVersionRequired);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pipelines where id = {id} for update", cancellationToken).ConfigureAwait(false);
            var row = await db.Set<Pipeline>().FirstOrDefaultAsync(p => p.Id == id && !p.IsDeleted, cancellationToken).ConfigureAwait(false);
            if (row is null || !await scope.AllowsAsync(row, PipelineAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (row.RowVersion != write.RowVersion)
            {
                return PeopleResult.Conflict(PersonServiceKeys.Concurrency);
            }

            var now = clock.UtcNow;
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            ApplyHeader(row, write, errors, creating: false);
            var existing = await db.Set<PipelineStage>().Where(s => s.PipelineId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
            List<(PipelineStage Row, bool New)> planned = [];
            if (write.Stages is not null)
            {
                planned = BuildStages(id, write.Stages, existing, errors, now);
            }

            if (errors.Count > 0)
            {
                return PeopleResult.Fields(errors);
            }

            if (write.Stages is not null)
            {
                var kept = planned.Select(p => p.Row.Id).ToHashSet();
                var retired = existing.Where(s => !kept.Contains(s.Id)).ToList();
                var referenced = await ReferencedStagesAsync(retired.Select(s => s.Id).ToList(), cancellationToken).ConfigureAwait(false);
                var nextOrder = planned.Count + 1;
                foreach (var gone in retired)
                {
                    if (referenced.Contains(gone.Id))
                    {
                        gone.Active = false; // a stage that applications or history refer to is retired, never deleted
                        gone.SortOrder = nextOrder++;
                        EmploymentApplier.Bump(gone, now, actor.UserId);
                    }
                    else
                    {
                        db.Remove(gone);
                    }
                }

                db.AddRange(planned.Where(p => p.New).Select(p => p.Row));
            }

            await ClearDefaultAsync(row, cancellationToken).ConfigureAwait(false);
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var stages = await db.Set<PipelineStage>().AsNoTracking().Where(s => s.PipelineId == id).OrderBy(s => s.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: Json(row, stages));
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ArchiveAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PipelinesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pipelines where id = {id} for update", cancellationToken).ConfigureAwait(false);
            var row = await db.Set<Pipeline>().FirstOrDefaultAsync(p => p.Id == id && !p.IsDeleted, cancellationToken).ConfigureAwait(false);
            if (row is null || !await scope.AllowsAsync(row, PipelineAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (action.RowVersion is null || row.RowVersion != action.RowVersion)
            {
                return PeopleResult.Conflict(PersonServiceKeys.Concurrency);
            }

            var now = clock.UtcNow;
            row.IsActive = false;
            row.IsDefault = false;
            row.IsDeleted = true;
            row.DeletedAt = now;
            row.DeletedBy = actor.UserId;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id, archived = true });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ the board

    public async Task<PeopleResult> BoardAsync(BoardQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var posting = await db.Set<JobPosting>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == query.PostingId, cancellationToken).ConfigureAwait(false);
        if (posting is null || !await scope.AllowsActionAsync(posting, JobPostingAccess.Scope, RecruitmentPermissions.ApplicationsRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var (pipeline, stages) = await flow.PipelineOfAsync(posting, cancellationToken).ConfigureAwait(false);
        var active = stages.Where(s => s.Active).OrderBy(s => s.SortOrder).ToList();
        if (pipeline is null || active.Count == 0)
        {
            return PeopleResult.Conflict(PipelineErrors.NoPipeline);
        }

        var all = await scope.ApplyAsync(db.Set<JobApplication>().AsNoTracking().Where(a => a.PostingId == posting.Id), ApplicationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var open = all.Where(a => a.Status == RecruitmentCodes.Active);
        var counts = await open.GroupBy(a => a.StageId).Select(g => new { Stage = g.Key, Count = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var first = active[0].Id;
        var byStage = new Dictionary<Guid, int>();
        foreach (var c in counts)
        {
            var key = c.Stage is { } s && active.Any(x => x.Id == s) ? s : first; // no stage, or a retired one, stands in the first
            byStage[key] = byStage.GetValueOrDefault(key) + c.Count;
        }

        var size = Math.Clamp(query.PageSize, 1, 100);
        var pageNo = Math.Max(1, query.Page);
        // Scores and names each with their own right for this posting (S1.84c, R-2600).
        var applied = await OwnApplications.OnPostingAsync(db, posting.Id, actor.UserId, cancellationToken).ConfigureAwait(false); // who applied for it themselves sees neither (R-3959)
        var canScores = !applied && await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardsReadAll, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsActionAsync(posting, JobPostingAccess.Scope, RecruitmentPermissions.ScorecardsReadAll, Source, cancellationToken).ConfigureAwait(false);
        var canNames = !applied && await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsActionAsync(posting, JobPostingAccess.Scope, RecruitmentPermissions.CandidatesRead, Source, cancellationToken).ConfigureAwait(false);
        var activeIds = active.Select(s => s.Id).ToList();
        var columns = new JsonArray();
        var shownNames = new List<JsonObject>();
        var shownAccess = new List<FieldAccessMap>();
        foreach (var stage in active.Where(s => query.StageId is null || s.Id == query.StageId))
        {
            var inStage = stage.Id == first
                ? open.Where(a => a.StageId == null || a.StageId == stage.Id || !activeIds.Contains(a.StageId!.Value))
                : open.Where(a => a.StageId == stage.Id);
            var cards = await (from a in inStage
                               join c in db.Set<Candidate>().AsNoTracking() on a.CandidateId equals c.Id
                               orderby a.SubmittedAt descending, a.Id
                               select new { a, c.FirstName, c.LastName }).Skip((pageNo - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<FieldAccessMap>? access = null;
            if (canNames && cards.Count > 0)
            {
                var plan = await fields.PlanAsync(CandidateAccess.Fields, ApplicationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
                access = await plan.ResolveAsync([.. cards.Select(x => x.a)], Source, cancellationToken).ConfigureAwait(false);
            }

            var cardNodes = new JsonArray();
            for (var i = 0; i < cards.Count; i++)
            {
                var x = cards[i];
                var node = new JsonObject
                {
                    ["id"] = x.a.Id,
                    ["candidateId"] = x.a.CandidateId,
                    ["submittedAt"] = x.a.SubmittedAt,
                    ["reviewNeeded"] = x.a.ReviewNeeded && x.a.ReviewedAt == null,
                    ["rowVersion"] = x.a.RowVersion,
                };
                if (canScores && x.a.ScoreSummary is { } summary)
                {
                    node["score"] = JsonNode.Parse(summary.RootElement.GetRawText());
                }

                if (access is not null)
                {
                    var person = FieldShaping.Shape(new JsonObject { ["id"] = x.a.CandidateId, ["firstName"] = x.FirstName, ["lastName"] = x.LastName }, CandidateAccess.Fields, access[i]);
                    shownNames.Add(person);
                    shownAccess.Add(access[i]);
                    node["candidate"] = person;
                }

                cardNodes.Add(node);
            }

            columns.Add(new JsonObject
            {
                ["id"] = stage.Id,
                ["code"] = stage.Code,
                ["name"] = JsonNode.Parse(stage.NameI18n.RootElement.GetRawText()),
                ["ownerRole"] = stage.OwnerRole,
                ["notifyCandidate"] = stage.NotifyCandidate,
                ["count"] = byStage.GetValueOrDefault(stage.Id),
                ["cards"] = cardNodes,
            });
        }

        if (shownNames.Count > 0)
        {
            var shown = FieldShaping.SensitiveShown(shownNames, CandidateAccess.Fields, shownAccess);
            if (shown.Count > 0)
            {
                await accessLog.RecordAsync(CandidateAccess.Fields.Resource, null, shown, "view", shownNames.Count, cancellationToken).ConfigureAwait(false);
            }
        }

        var reasons = (await options.ItemsAsync(PipelineCodes.RejectReasonList, true, cancellationToken).ConfigureAwait(false)).Select(r => new { code = r.Code, label = new { en = r.Label.En, ur = r.Label.Ur } }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { postingId = posting.Id, pipelineId = pipeline.Id, pipelineCode = pipeline.Code, blind = pipeline.BlindScoring, page = pageNo, pageSize = size, rejectReasons = reasons, columns });
    }

    // ------------------------------------------------------------------ moves

    public async Task<PeopleResult> MoveAsync(Guid applicationId, StageMove move, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(move);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = move.Reason?.Trim();
        if (reason is { Length: > ReasonLength })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [RecruitmentErrors.TooLong] });
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(applicationId, move.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (row!.Status != RecruitmentCodes.Active)
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotActive);
            }

            var posting = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == row.PostingId, cancellationToken).ConfigureAwait(false);
            var (pipeline, stages) = await flow.PipelineOfAsync(posting, cancellationToken).ConfigureAwait(false);
            var rules = ApplicationFlow.Rules(stages);
            var current = PipelineRules.Effective(rules, row.StageId);
            if (pipeline is null || current is null)
            {
                return PeopleResult.Conflict(PipelineErrors.NoPipeline);
            }

            if (row.ReviewNeeded && row.ReviewedAt is null)
            {
                return PeopleResult.Conflict(PipelineErrors.ReviewPending);
            }

            var target = move.StageId is { } wanted ? rules.FirstOrDefault(s => s.Id == wanted && s.Active) : PipelineRules.NextStage(rules, current.Id);
            if (target is null)
            {
                return PeopleResult.Conflict(move.StageId is null ? PipelineErrors.NoNextStage : PipelineErrors.StageUnknown);
            }

            if (target.Id == current.Id)
            {
                return PeopleResult.Conflict(PipelineErrors.SameStage);
            }

            var missing = PipelineRules.MissingActions(current.RequiredActions, await flow.FactsAsync(row, cancellationToken).ConfigureAwait(false));
            if (missing.Count > 0)
            {
                return PeopleResult.Conflict(PipelineErrors.ActionsMissing, new Dictionary<string, object?> { ["missing"] = missing });
            }

            var now = clock.UtcNow;
            row.StageId = target.Id;
            EmploymentApplier.Bump(row, now, actor.UserId);
            flow.History(row, PipelineCodes.Move, current.Id, target.Id, null, reason, null);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var targetRow = stages.First(s => s.Id == target.Id);
            var rejected = await flow.AutoRejectAsync(row, cancellationToken).ConfigureAwait(false);
            if (rejected)
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await NotifyCandidateAsync(row, posting, targetRow, cancellationToken).ConfigureAwait(false); // never beside the word that they were not chosen (R-3577)
            }

            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, stageId = row.StageId, autoRejected = rejected, rowVersion = row.RowVersion });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RejectAsync(Guid applicationId, StageReject reject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reject);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = reject.Reason?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(reject.ReasonCode))
        {
            errors["reasonCode"] = [RecruitmentErrors.Required];
        }
        else if (!(await options.ItemsAsync(PipelineCodes.RejectReasonList, true, cancellationToken).ConfigureAwait(false)).Any(i => i.Code == reject.ReasonCode))
        {
            errors["reasonCode"] = [PipelineErrors.ReasonUnknown];
        }

        if (reason is { Length: > ReasonLength })
        {
            errors["reason"] = [RecruitmentErrors.TooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(applicationId, reject.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (row!.Status != RecruitmentCodes.Active)
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotActive);
            }

            var now = clock.UtcNow;
            var stage = await CurrentStageIdAsync(row, cancellationToken).ConfigureAwait(false);
            row.Status = RecruitmentCodes.Rejected;
            row.RejectReasonCode = reject.ReasonCode;
            row.DispositionReason = reason;
            EmploymentApplier.Bump(row, now, actor.UserId);
            flow.History(row, PipelineCodes.Reject, stage, null, reject.ReasonCode, reason, null);
            await flow.TellRejectedAsync(row, cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, rowVersion = row.RowVersion });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> WithdrawAsync(Guid applicationId, RecruitmentAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = action.Reason?.Trim();
        if (reason is { Length: > ReasonLength })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [RecruitmentErrors.TooLong] });
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(applicationId, action.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (row!.Status is not (RecruitmentCodes.Active or RecruitmentCodes.Rejected))
            {
                return PeopleResult.Conflict(PipelineErrors.AlreadyFinal);
            }

            var now = clock.UtcNow;
            var stage = await CurrentStageIdAsync(row, cancellationToken).ConfigureAwait(false);
            row.Status = RecruitmentCodes.Withdrawn;
            row.WithdrawnAt = now;
            row.DispositionReason = reason;
            EmploymentApplier.Bump(row, now, actor.UserId);
            flow.History(row, PipelineCodes.Withdraw, stage, null, null, reason, null);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, rowVersion = row.RowVersion });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ReopenAsync(Guid applicationId, RecruitmentAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsManage, cancellationToken).ConfigureAwait(false))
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
            var (row, refused) = await LockedAsync(applicationId, action.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (row!.Status != RecruitmentCodes.Rejected)
            {
                return PeopleResult.Conflict(PipelineErrors.NotRejected);
            }

            var posting = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == row.PostingId, cancellationToken).ConfigureAwait(false);
            if (posting.Status != RecruitmentCodes.Published)
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotPublished);
            }

            var now = clock.UtcNow;
            var stage = await CurrentStageIdAsync(row, cancellationToken).ConfigureAwait(false);
            row.Status = RecruitmentCodes.Active;
            row.RejectReasonCode = null;
            row.DispositionReason = null;
            EmploymentApplier.Bump(row, now, actor.UserId);
            flow.History(row, PipelineCodes.Reopen, null, stage, null, reason, null);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, rowVersion = row.RowVersion });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> HistoryAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ApplicationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalAsync(db, row.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var history = await db.Set<ApplicationStageHistory>().AsNoTracking().Where(h => h.ApplicationId == applicationId).OrderBy(h => h.At).ThenBy(h => h.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var stageIds = history.SelectMany(h => new[] { h.FromStageId, h.ToStageId }).Where(i => i is not null).Select(i => i!.Value).Distinct().ToList();
        var names = await db.Set<PipelineStage>().AsNoTracking().Where(s => stageIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => JsonNode.Parse(s.NameI18n.RootElement.GetRawText()), cancellationToken).ConfigureAwait(false);
        var items = history.Select(h => new JsonObject
        {
            ["id"] = h.Id,
            ["kind"] = h.Kind,
            ["from"] = h.FromStageId is { } f ? names.GetValueOrDefault(f)?.DeepClone() : null,
            ["to"] = h.ToStageId is { } t ? names.GetValueOrDefault(t)?.DeepClone() : null,
            ["fromStageId"] = h.FromStageId,
            ["toStageId"] = h.ToStageId,
            ["reasonCode"] = h.ReasonCode,
            ["reason"] = h.Reason,
            ["rule"] = h.Rule is null ? null : JsonNode.Parse(h.Rule.RootElement.GetRawText()),
            ["by"] = h.Kind == PipelineCodes.AutoReject ? null : h.CreatedBy,
            ["at"] = h.At,
        }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    // ------------------------------------------------------------------ helpers

    private async Task<(JobApplication? Row, PeopleResult? Refusal)> LockedAsync(Guid id, long? rowVersion, CancellationToken ct)
    {
        if (rowVersion is null)
        {
            return (null, PeopleResult.Invalid(PersonServiceKeys.RowVersionRequired));
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {id} for update", ct).ConfigureAwait(false);
        var row = await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == id, ct).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ApplicationAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        if (await OwnApplications.RefusalAsync(db, row.PostingId, actor.UserId, ct).ConfigureAwait(false) is { } applied)
        {
            return (null, applied);
        }

        return row.RowVersion != rowVersion ? (null, PeopleResult.Conflict(PersonServiceKeys.Concurrency)) : (row, null);
    }

    /// <summary>The stage an application stands in (its own, or the first of its pipeline); null when no pipeline is set up.</summary>
    private async Task<Guid?> CurrentStageIdAsync(JobApplication row, CancellationToken ct)
    {
        if (row.StageId is { } own)
        {
            return own;
        }

        var posting = await db.Set<JobPosting>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == row.PostingId, ct).ConfigureAwait(false);
        if (posting is null)
        {
            return null;
        }

        var (_, stages) = await flow.PipelineOfAsync(posting, ct).ConfigureAwait(false);
        return PipelineRules.Effective(ApplicationFlow.Rules(stages), null)?.Id;
    }

    private async Task NotifyCandidateAsync(JobApplication application, JobPosting posting, PipelineStage stage, CancellationToken ct)
    {
        if (!stage.NotifyCandidate)
        {
            return;
        }

        var email = await db.Set<Candidate>().AsNoTracking().Where(c => c.Id == application.CandidateId && c.AnonymisedAt == null).Select(c => c.Email).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(email))
        {
            return;
        }

        var language = posting.Language is "ur" ? "ur" : "en";
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction() ?? throw new InvalidOperationException("The candidate's message is queued in the move's transaction.");
        await emails.QueueAsync(new DirectEmail(email, RecruitmentNames.StageUpdateEvent, posting.CompanyId, language, new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["posting_title"] = JsonSerializer.SerializeToElement(posting.Title),
            ["stage_name"] = JsonSerializer.SerializeToElement(Pick(stage.NameI18n, language) ?? stage.Code),
            ["message"] = JsonSerializer.SerializeToElement(stage.MessageI18n is null ? string.Empty : Pick(stage.MessageI18n, language) ?? string.Empty),
        }), transaction, ct).ConfigureAwait(false);
    }

    private static string? Pick(JsonDocument i18n, string language) =>
        i18n.RootElement.ValueKind == JsonValueKind.Object
            ? (i18n.RootElement.TryGetProperty(language, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s
                : i18n.RootElement.TryGetProperty("en", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null)
            : null;

    private async Task ClearDefaultAsync(Pipeline row, CancellationToken ct)
    {
        if (!row.IsDefault)
        {
            return;
        }

        var others = await db.Set<Pipeline>().Where(p => p.CompanyId == row.CompanyId && p.IsDefault && p.Id != row.Id && !p.IsDeleted).ToListAsync(ct).ConfigureAwait(false);
        if (others.Count == 0)
        {
            return;
        }

        // The single-default index is checked row by row, so the earlier defaults give way in a save of their own, before this row's change to default is flushed (FR-HRM-REC-05).
        row.IsDefault = false;
        foreach (var other in others)
        {
            other.IsDefault = false;
            EmploymentApplier.Bump(other, clock.UtcNow, actor.UserId);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        row.IsDefault = true;
    }

    private async Task<HashSet<Guid>> ReferencedStagesAsync(List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var set = new HashSet<Guid>();
        set.UnionWith(await db.Set<JobApplication>().AsNoTracking().Where(a => a.StageId != null && ids.Contains(a.StageId.Value)).Select(a => a.StageId!.Value).Distinct().ToListAsync(ct).ConfigureAwait(false));
        set.UnionWith(await db.Set<ApplicationStageHistory>().AsNoTracking().Where(h => h.FromStageId != null && ids.Contains(h.FromStageId.Value)).Select(h => h.FromStageId!.Value).Distinct().ToListAsync(ct).ConfigureAwait(false));
        set.UnionWith(await db.Set<ApplicationStageHistory>().AsNoTracking().Where(h => h.ToStageId != null && ids.Contains(h.ToStageId.Value)).Select(h => h.ToStageId!.Value).Distinct().ToListAsync(ct).ConfigureAwait(false));
        set.UnionWith(await db.Set<Interview>().AsNoTracking().Where(i => i.StageId != null && ids.Contains(i.StageId.Value)).Select(i => i.StageId!.Value).Distinct().ToListAsync(ct).ConfigureAwait(false));
        set.UnionWith(await db.Set<Assessment>().AsNoTracking().Where(i => i.StageId != null && ids.Contains(i.StageId.Value)).Select(i => i.StageId!.Value).Distinct().ToListAsync(ct).ConfigureAwait(false));
        return set;
    }

    private static void ApplyHeader(Pipeline row, PipelineWrite write, Dictionary<string, string[]> errors, bool creating)
    {
        if (creating)
        {
            if (!PipelineRules.ValidCode(row.Code))
            {
                errors["code"] = [string.IsNullOrEmpty(row.Code) ? RecruitmentErrors.Required : RecruitmentErrors.Invalid];
            }

            if (Name(write.Name) is not { } name)
            {
                errors["name"] = [RecruitmentErrors.Required];
            }
            else
            {
                row.NameI18n = name;
            }
        }
        else if (write.Name is not null)
        {
            if (Name(write.Name) is { } name)
            {
                row.NameI18n = name;
            }
            else
            {
                errors["name"] = [RecruitmentErrors.Invalid];
            }
        }

        if (write.EmploymentType is not null || creating)
        {
            var type = write.EmploymentType?.Trim();
            if (type is { Length: > 40 })
            {
                errors["employmentType"] = [RecruitmentErrors.TooLong];
            }
            else
            {
                row.EmploymentType = string.IsNullOrEmpty(type) ? null : type;
            }
        }

        if (write.IsDefault is { } isDefault)
        {
            row.IsDefault = isDefault;
        }

        if (write.AutoRejectEnabled is { } auto)
        {
            row.AutoRejectEnabled = auto;
        }

        if (write.BlindScoring is { } blind)
        {
            row.BlindScoring = blind;
        }
    }

    /// <summary>The i18n name: an object with an English text and optionally an Urdu one, each at most 100 characters.</summary>
    internal static JsonDocument? Name(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty("en", out var en) || en.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(en.GetString()))
        {
            return null;
        }

        if (o.EnumerateObject().Any(p => p.Name is not ("en" or "ur") || p.Value.ValueKind != JsonValueKind.String || (p.Value.GetString() ?? string.Empty).Length > NameLength))
        {
            return null;
        }

        return JsonDocument.Parse(o.GetRawText());
    }

    private static List<(PipelineStage Row, bool New)> BuildStages(Guid pipelineId, IReadOnlyList<StageWrite>? write, List<PipelineStage> existing, Dictionary<string, string[]> errors, DateTimeOffset now)
    {
        List<(PipelineStage, bool)> result = [];
        if (write is null || write.Count is 0 or > MaxStages)
        {
            errors["stages"] = [PipelineErrors.StagesInvalid];
            return result;
        }

        var codes = new HashSet<string>(StringComparer.Ordinal);
        var order = 1;
        for (var i = 0; i < write.Count; i++)
        {
            var s = write[i];
            var problems = PipelineRules.CheckStage(s.Code?.Trim(), s.RequiredActions, s.AutoReject);
            var name = Name(s.Name);
            var message = s.Message is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } m ? Name(m) : null;
            if (problems.Count > 0 || name is null || (s.Message is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } && message is null)
                || !codes.Add(s.Code!.Trim()) || (s.OwnerRole is { } role && (role.Length > RoleLength || string.IsNullOrWhiteSpace(role))))
            {
                errors[$"stages[{i}]"] = [PipelineErrors.StagesInvalid];
                continue;
            }

            var row = s.Id is { } id ? existing.FirstOrDefault(e => e.Id == id) : null;
            if (s.Id is not null && row is null)
            {
                errors[$"stages[{i}]"] = [PipelineErrors.StageUnknown];
                continue;
            }

            var isNew = row is null;
            row ??= new PipelineStage { Id = Guid.CreateVersion7(now), PipelineId = pipelineId, CreatedAt = now, RowVersion = 1 };
            row.Code = s.Code!.Trim();
            row.NameI18n = name;
            row.SortOrder = order++;
            row.OwnerRole = string.IsNullOrWhiteSpace(s.OwnerRole) ? null : s.OwnerRole.Trim();
            row.RequiredActions = s.RequiredActions is { Count: > 0 } ? JsonDocument.Parse(JsonSerializer.Serialize(s.RequiredActions)) : null;
            row.AutoReject = s.AutoReject is { ValueKind: JsonValueKind.Object } rule ? JsonDocument.Parse(rule.GetRawText()) : null;
            row.NotifyCandidate = s.NotifyCandidate ?? false;
            row.MessageI18n = message;
            row.Active = true;
            if (!isNew)
            {
                row.UpdatedAt = now;
                row.RowVersion++;
            }
            else
            {
                row.UpdatedAt = now;
            }

            result.Add((row, isNew));
        }

        return result;
    }

    private static JsonObject Json(Pipeline p, IEnumerable<PipelineStage> stages) => new()
    {
        ["id"] = p.Id,
        ["companyId"] = p.CompanyId,
        ["code"] = p.Code,
        ["name"] = JsonNode.Parse(p.NameI18n.RootElement.GetRawText()),
        ["employmentType"] = p.EmploymentType,
        ["isDefault"] = p.IsDefault,
        ["autoRejectEnabled"] = p.AutoRejectEnabled,
        ["blindScoring"] = p.BlindScoring,
        ["rowVersion"] = p.RowVersion,
        ["stages"] = new JsonArray([.. stages.OrderBy(s => s.SortOrder).Select(s => (JsonNode)new JsonObject
        {
            ["id"] = s.Id,
            ["code"] = s.Code,
            ["name"] = JsonNode.Parse(s.NameI18n.RootElement.GetRawText()),
            ["sortOrder"] = s.SortOrder,
            ["ownerRole"] = s.OwnerRole,
            ["requiredActions"] = s.RequiredActions is null ? new JsonArray() : JsonNode.Parse(s.RequiredActions.RootElement.GetRawText()),
            ["autoReject"] = s.AutoReject is null ? null : JsonNode.Parse(s.AutoReject.RootElement.GetRawText()),
            ["notifyCandidate"] = s.NotifyCandidate,
            ["message"] = s.MessageI18n is null ? null : JsonNode.Parse(s.MessageI18n.RootElement.GetRawText()),
            ["active"] = s.Active,
        })]),
    };
}
