using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance.Reviews;

internal sealed partial class ReviewService
{
    private static DateOnly? DueFor(ReviewCycle cycle, string reviewType)
    {
        var phases = PerformanceRules.ParsePhases(cycle.Phases.RootElement, cycle.PeriodStart).Phases;
        return phases is null ? null : phases.TryGetValue(reviewType == "self" ? "self_review" : "manager_review", out var due) ? due : null;
    }

    private ReviewAssignment NewAssignment(ReviewParticipant p, ReviewCycle cycle, string type, Guid reviewer, string status, string source, DateOnly? due, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now), CompanyId = p.CompanyId, ParticipantId = p.Id, ReviewerEmploymentId = reviewer, ReviewType = type, IsAnonymous = ReviewRules.IsAnonymous(type),
        SubjectEmploymentId = p.EmploymentId, Source = source, Status = status, DueDate = due ?? DueFor(cycle, type),
        CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
    };

    // ------------------------------------------------------------------ generate (HR)

    public async Task<PeopleResult> GenerateAssignmentsAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ReviewPermissions.ManageAssignments, cancellationToken).ConfigureAwait(false) || !await IsHrAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsActionAsync(peek, ReviewCycleAccess.Scope, ReviewPermissions.ManageAssignments, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(cycleId, async () =>
        {
            var cycle = await db.Set<ReviewCycle>().FirstAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
            if (cycle.Status == PerformanceStatus.Closed)
            {
                return PeopleResult.Conflict(PerformanceRules.CycleClosed);
            }

            if (!OpenCycle.Contains(cycle.Status))
            {
                return PeopleResult.Conflict(PerformanceRules.CycleNotOpen);
            }

            var now = clock.UtcNow;
            var today = await applier.TodayAsync(cycle.CompanyId, now, cancellationToken).ConfigureAwait(false);
            var participants = await db.Set<ReviewParticipant>().Where(p => p.CycleId == cycleId && p.Status != PerformanceStatus.Excluded && p.SignedOffAt == null).ToListAsync(cancellationToken).ConfigureAwait(false);
            var ids = participants.Select(p => p.EmploymentId).ToList();
            var managers = await ManagersAsync(ids, today, cancellationToken).ConfigureAwait(false);
            var managerOfManager = await ManagersAsync([.. managers.Values.OfType<Guid>().Distinct()], today, cancellationToken).ConfigureAwait(false);
            var existing = (await db.Set<ReviewAssignment>().AsNoTracking().Where(a => participants.Select(p => p.Id).Contains(a.ParticipantId)).Select(a => new { a.ParticipantId, a.ReviewerEmploymentId, a.ReviewType }).ToListAsync(cancellationToken).ConfigureAwait(false))
                .Select(a => (a.ParticipantId, a.ReviewerEmploymentId, a.ReviewType)).ToHashSet();
            var live = await db.Set<Employment>().AsNoTracking().Where(e => CurrentStatuses.Contains(e.Status) && e.CompanyId == cycle.CompanyId).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            var liveSet = live.ToHashSet();
            var made = new Dictionary<string, int> { ["self"] = 0, ["manager"] = 0, ["skip_level"] = 0 };
            foreach (var p in participants)
            {
                var manager = managers.GetValueOrDefault(p.EmploymentId) ?? p.ManagerEmploymentId;
                var wanted = new List<(string Type, Guid? Reviewer)>
                {
                    ("self", p.EmploymentId),
                    ("manager", manager),
                    ("skip_level", manager is { } m ? managerOfManager.GetValueOrDefault(m) : null),
                };
                foreach (var (type, reviewer) in wanted)
                {
                    if (!cycle.ReviewTypes.Contains(type) || reviewer is not { } who || !liveSet.Contains(who) || (type != "self" && who == p.EmploymentId) || existing.Contains((p.Id, who, type)))
                    {
                        continue;
                    }

                    db.Add(NewAssignment(p, cycle, type, who, "pending", "system", null, now));
                    existing.Add((p.Id, who, type));
                    made[type]++;
                }
            }

            return new PeopleResult(PeopleOutcome.Done, Body: new { participants = participants.Count, created = made });
        }, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ assign, propose, decide, cancel

    public async Task<PeopleResult> AssignAsync(Guid participantId, ReviewAssignInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(ReviewPermissions.ManageAssignments, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewParticipant>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == participantId, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var p = await db.Set<ReviewParticipant>().FirstAsync(x => x.Id == participantId, cancellationToken).ConfigureAwait(false);
            if (!await scope.AllowsAsync(new ReviewAssignment { CompanyId = p.CompanyId, SubjectEmploymentId = p.EmploymentId }, ReviewAssignmentAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstAsync(c => c.Id == p.CycleId, cancellationToken).ConfigureAwait(false);
            if (cycle.Status == PerformanceStatus.Closed)
            {
                return PeopleResult.Conflict(PerformanceRules.CycleClosed);
            }

            if (!OpenCycle.Contains(cycle.Status) || p.Status == PerformanceStatus.Excluded)
            {
                return PeopleResult.Conflict(PerformanceRules.CycleNotOpen);
            }

            if (p.SignedOffAt is not null)
            {
                return PeopleResult.Conflict(ReviewRules.SignedOff);
            }

            if (input.ReviewType is not { } type || !ReviewRules.AssignableTypes.Contains(type))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["reviewType"] = [ReviewRules.TypeInvalid] });
            }

            if (!cycle.ReviewTypes.Contains(type))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["reviewType"] = [ReviewRules.TypeNotInCycle] });
            }

            if (input.ReviewerEmploymentId is not { } reviewerId)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["reviewerEmploymentId"] = [ReviewRules.ReviewerRequired] });
            }

            var reviewer = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == reviewerId && e.CompanyId == p.CompanyId && CurrentStatuses.Contains(e.Status), cancellationToken).ConfigureAwait(false);
            if (reviewer is null)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["reviewerEmploymentId"] = [ReviewRules.ReviewerUnknown] });
            }

            if (reviewer.Id == p.EmploymentId)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["reviewerEmploymentId"] = [ReviewRules.ReviewerIsSubject] });
            }

            var subjectIsMe = await IsAboutMeAsync(p.EmploymentId, cancellationToken).ConfigureAwait(false);
            string status;
            string source;
            if (subjectIsMe)
            {
                // The person reviewed proposes peers for themself and nothing more; somebody else decides (FR-XM-32).
                if (type != "peer")
                {
                    return PeopleResult.Forbidden(ReviewRules.ProposeOnlyPeers);
                }

                status = "proposed";
                source = "employee";
            }
            else
            {
                status = "pending";
                source = await IsHrOfAsync(cycle, cancellationToken).ConfigureAwait(false) ? "hr" : "manager";
            }

            // R-3557: the group whose combined result is shown takes nobody more. Submitting, declining and stopping hold the same lock of the cycle.
            var asked = await db.Set<ReviewAssignment>().AsNoTracking().Where(a => a.ParticipantId == p.Id && a.ReviewType == type).Select(a => a.Status).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (ReviewRules.GroupIsComplete(type, asked, await MinRespondentsAsync(p.CompanyId, cancellationToken).ConfigureAwait(false), ShownAt(p, type)))
            {
                return PeopleResult.Conflict(ReviewRules.GroupComplete);
            }

            var duplicate = await db.Set<ReviewAssignment>().AsNoTracking().AnyAsync(a => a.ParticipantId == p.Id && a.ReviewerEmploymentId == reviewer.Id && a.ReviewType == type, cancellationToken).ConfigureAwait(false);
            if (duplicate)
            {
                return PeopleResult.Conflict(ReviewRules.ReviewerDuplicate);
            }

            var row = NewAssignment(p, cycle, type, reviewer.Id, status, source, input.DueDate, clock.UtcNow);
            db.Add(row);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, reviewType = type, status });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> DecideAsync(Guid assignmentId, ReviewDecideInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(ReviewPermissions.ManageAssignments, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await (from a in db.Set<ReviewAssignment>().AsNoTracking() join p in db.Set<ReviewParticipant>().AsNoTracking() on a.ParticipantId equals p.Id where a.Id == assignmentId select new { p.CycleId }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var a = await db.Set<ReviewAssignment>().FirstAsync(x => x.Id == assignmentId, cancellationToken).ConfigureAwait(false);
            if (!await scope.AllowsAsync(a, ReviewAssignmentAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (a.Status != "proposed")
            {
                return PeopleResult.Conflict(ReviewRules.NotProposed);
            }

            if (a.SubjectEmploymentId is { } subject && await IsAboutMeAsync(subject, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(ReviewRules.OwnProposalDecision);
            }

            if (input.Approve is not { } approve)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["approve"] = [PerformanceRules.Required] });
            }

            a.Status = approve ? "pending" : "cancelled";
            a.DeclineReason = approve ? null : Trimmed(input.Reason);
            EmploymentApplier.Bump(a, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = a.Id, status = a.Status });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CancelAssignmentAsync(Guid assignmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ReviewPermissions.ManageAssignments, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await (from a in db.Set<ReviewAssignment>().AsNoTracking() join p in db.Set<ReviewParticipant>().AsNoTracking() on a.ParticipantId equals p.Id where a.Id == assignmentId select new { p.CycleId }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var a = await db.Set<ReviewAssignment>().FirstAsync(x => x.Id == assignmentId, cancellationToken).ConfigureAwait(false);
            if (!await scope.AllowsAsync(a, ReviewAssignmentAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            // A request of an anonymous kind ends with its whole kind (StopAskingAsync); one by one only a proposal that still waits.
            if (a.IsAnonymous && a.Status != "proposed")
            {
                return PeopleResult.Conflict(ReviewRules.EndedByKind);
            }

            if (a.Status is not ("proposed" or "pending") || a.ReviewType == "self")
            {
                return PeopleResult.Conflict(ReviewRules.AssignmentNotOpen);
            }

            if (a.SubjectEmploymentId is { } subject && await IsAboutMeAsync(subject, cancellationToken).ConfigureAwait(false) && !(a.Status == "proposed" && a.Source == "employee"))
            {
                return PeopleResult.Forbidden();
            }

            a.Status = "cancelled";
            EmploymentApplier.Bump(a, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = a.Id, status = a.Status });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks nobody more of an anonymous kind (R-3571): what is still open there is cancelled, a waiting proposal too, so that the combined result can be shown although somebody never answers. The answer names
    /// nobody and says no number, whatever was open.
    /// </summary>
    public async Task<PeopleResult> StopAskingAsync(Guid participantId, ReviewStopInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(ReviewPermissions.ManageAssignments, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewParticipant>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == participantId, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            if (!await scope.AllowsAsync(new ReviewAssignment { CompanyId = peek.CompanyId, SubjectEmploymentId = peek.EmploymentId }, ReviewAssignmentAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (await IsAboutMeAsync(peek.EmploymentId, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            if (input.ReviewType is not { } type || !ReviewRules.IsAnonymous(type))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["reviewType"] = [ReviewRules.TypeInvalid] });
            }

            var now = clock.UtcNow;
            foreach (var a in await db.Set<ReviewAssignment>().Where(a => a.ParticipantId == participantId && a.ReviewType == type && (a.Status == "pending" || a.Status == "proposed")).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                a.Status = "cancelled";
                EmploymentApplier.Bump(a, now, actor.UserId);
            }

            return new PeopleResult(PeopleOutcome.Done, Body: new { participantId, reviewType = type });
        }, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ management reads (no rater of an anonymous type is ever returned)

    public async Task<PeopleResult> ParticipantReviewsAsync(Guid participantId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ReadParticipants, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var p = await db.Set<ReviewParticipant>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == participantId, cancellationToken).ConfigureAwait(false);
        if (p is null || !await scope.AllowsAsync(p, ReviewParticipantAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstAsync(c => c.Id == p.CycleId, cancellationToken).ConfigureAwait(false);
        var subjectIsMe = await IsAboutMeAsync(p.EmploymentId, cancellationToken).ConfigureAwait(false);
        var hr = !subjectIsMe && await IsHrOfAsync(cycle, cancellationToken).ConfigureAwait(false);
        var rows = await db.Set<ReviewAssignment>().AsNoTracking().Where(a => a.ParticipantId == participantId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var min = await MinRespondentsAsync(p.CompanyId, cancellationToken).ConfigureAwait(false);
        var named = rows.Where(a => !a.IsAnonymous && a.Status != "cancelled").ToList();
        var proposals = rows.Where(a => a.Status == "proposed").ToList();
        var people = await PeopleAsync([.. named.Select(a => a.ReviewerEmploymentId), .. proposals.Select(a => a.ReviewerEmploymentId)], cancellationToken).ConfigureAwait(false);
        var groups = new List<object>();
        foreach (var type in ReviewRules.Types.Where(t => cycle.ReviewTypes.Contains(t)))
        {
            if (!ReviewRules.IsAnonymous(type))
            {
                groups.Add(new
                {
                    reviewType = type,
                    anonymous = false,
                    reviewers = named.Where(a => a.ReviewType == type).Select(a => new
                    {
                        assignmentId = a.Id, reviewerEmploymentId = a.ReviewerEmploymentId, employeeNo = people.GetValueOrDefault(a.ReviewerEmploymentId)?.No, name = people.GetValueOrDefault(a.ReviewerEmploymentId)?.Name,
                        status = a.Status, dueDate = a.DueDate,
                    }).ToList(),
                });
                continue;
            }

            // Anonymous types: counts only, by the rule of the results (R-3571). "Invited" is every approved assignment; "answered" is said once nobody is still asked and enough people answered.
            var statuses = rows.Where(a => a.ReviewType == type).Select(a => a.Status).ToList();
            var waiting = statuses.Exists(ReviewRules.StillAsked);
            var answered = (await AnswersAsync(p.Id, type, cancellationToken).ConfigureAwait(false)).Count;
            var shown = ReviewRules.CombinedShown(waiting, answered, min);
            if (shown)
            {
                await RecordShownAsync(p, cycle, type, cancellationToken).ConfigureAwait(false);
            }

            groups.Add(new
            {
                reviewType = type, anonymous = true, waiting, invited = ReviewRules.InvitedShown(statuses, min), answered = shown ? (int?)answered : null, minRespondents = min,
                complete = ReviewRules.GroupIsComplete(type, statuses, min, ShownAt(p, type)),
            });
        }

        var canSeeProposals = subjectIsMe || hr || await scope.AllowsAsync(new ReviewAssignment { CompanyId = p.CompanyId, SubjectEmploymentId = p.EmploymentId }, ReviewAssignmentAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            participantId = p.Id,
            cycle = CycleHead(cycle),
            status = p.Status,
            subjectIsMe,
            canManage = !subjectIsMe && await scope.AllowsAsync(new ReviewAssignment { CompanyId = p.CompanyId, SubjectEmploymentId = p.EmploymentId }, ReviewAssignmentAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false)
                && await permissions.HasPermissionAsync(ReviewPermissions.ManageAssignments, cancellationToken).ConfigureAwait(false),
            canPropose = subjectIsMe && cycle.ReviewTypes.Contains("peer") && OpenCycle.Contains(cycle.Status) && p.SignedOffAt is null
                && !ReviewRules.GroupIsComplete("peer", [.. rows.Where(a => a.ReviewType == "peer").Select(a => a.Status)], min, p.PeerShownAt),
            signedOffAt = p.SignedOffAt,
            groups,
            proposals = !canSeeProposals ? [] : proposals.Select(a => new
            {
                assignmentId = a.Id, reviewType = a.ReviewType, reviewerEmploymentId = a.ReviewerEmploymentId, employeeNo = people.GetValueOrDefault(a.ReviewerEmploymentId)?.No,
                name = people.GetValueOrDefault(a.ReviewerEmploymentId)?.Name, source = a.Source,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> OverviewAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ReadParticipants, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await caller.CoversCompanyAsync(PerformancePermissions.ReadParticipants, cycle.CompanyId, cancellationToken).ConfigureAwait(false)) // R-2673
        {
            return PeopleResult.NotFound;
        }

        var query = await scope.ApplyAsync(db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycleId && p.Status != PerformanceStatus.Excluded), ReviewParticipantAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var participants = await query.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = participants.Select(p => p.Id).ToList();
        var assignments = await db.Set<ReviewAssignment>().AsNoTracking().Where(a => ids.Contains(a.ParticipantId)).Select(a => new { a.ParticipantId, a.ReviewType, a.Status }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var people = await PeopleAsync([.. participants.Select(p => p.EmploymentId), .. participants.Where(p => p.ManagerEmploymentId != null).Select(p => p.ManagerEmploymentId!.Value)], cancellationToken).ConfigureAwait(false);
        var min = await MinRespondentsAsync(cycle.CompanyId, cancellationToken).ConfigureAwait(false);
        var mineIds = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var items = participants.Select(p =>
        {
            var mine = assignments.Where(a => a.ParticipantId == p.Id).ToList();
            bool Done(string type) => mine.Exists(a => a.ReviewType == type && a.Status == "submitted");
            return new
            {
                participantId = p.Id, employmentId = p.EmploymentId, employeeNo = people.GetValueOrDefault(p.EmploymentId)?.No, name = people.GetValueOrDefault(p.EmploymentId)?.Name,
                managerName = p.ManagerEmploymentId is { } m ? people.GetValueOrDefault(m)?.Name : null, status = p.Status, isMine = mineIds.Contains(p.EmploymentId),
                selfSubmitted = Done("self"), managerSubmitted = Done("manager"), skipLevelSubmitted = Done("skip_level"),
                peersInvited = ReviewRules.InvitedShown([.. mine.Where(a => a.ReviewType == "peer").Select(a => a.Status)], min),
                proposals = mine.Count(a => a.Status == "proposed"),
                signoffWaiting = p.SignoffInstanceId != null && p.SignedOffAt == null, signedOffAt = p.SignedOffAt, acknowledgedAt = p.AcknowledgedAt,
            };
        }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { cycle = CycleHead(cycle), items });
    }
}
