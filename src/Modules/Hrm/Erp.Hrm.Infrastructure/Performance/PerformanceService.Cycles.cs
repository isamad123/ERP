using System.Text.Json;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Microsoft.EntityFrameworkCore;

using Erp.Hrm.Infrastructure.Performance.Reviews;

namespace Erp.Hrm.Infrastructure.Performance;

internal sealed partial class PerformanceService
{
    private static object CycleView(ReviewCycle c, int? participants = null) => new
    {
        id = c.Id,
        companyId = c.CompanyId,
        name = c.Name,
        cycleType = c.CycleType,
        periodStart = c.PeriodStart,
        periodEnd = c.PeriodEnd,
        formId = c.FormId,
        eligibilityRule = c.EligibilityRule.RootElement,
        phases = c.Phases.RootElement,
        reviewTypes = c.ReviewTypes,
        status = c.Status,
        openedAt = c.OpenedAt,
        closedAt = c.ClosedAt,
        participants,
        rowVersion = c.RowVersion,
    };

    private async Task<bool> MayManageCycleAsync(Guid companyId, CancellationToken ct) =>
        await permissions.HasPermissionAsync(PerformancePermissions.ManageCycles, ct).ConfigureAwait(false)
        && await scope.AllowsAsync(new ReviewCycle { CompanyId = companyId }, ReviewCycleAccess.Scope, "manage", Source, ct).ConfigureAwait(false);

    private async Task<bool> MayManageParticipantsAsync(Guid companyId, Guid employmentId, CancellationToken ct) =>
        await permissions.HasPermissionAsync(PerformancePermissions.ManageParticipants, ct).ConfigureAwait(false)
        && await scope.AllowsAsync(new ReviewParticipant { CompanyId = companyId, EmploymentId = employmentId }, ReviewParticipantAccess.Scope, "manage", Source, ct).ConfigureAwait(false);

    public async Task<PeopleResult> CyclesAsync(string? status, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ReadCycles, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = await scope.ApplyAsync(db.Set<ReviewCycle>().AsNoTracking(), ReviewCycleAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (Trimmed(status) is { } s)
        {
            query = query.Where(c => c.Status == s);
        }

        var cycles = await query.OrderByDescending(c => c.PeriodStart).ThenBy(c => c.Name).ThenBy(c => c.Id).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = cycles.Select(c => c.Id).ToList();
        var counts = await db.Set<ReviewParticipant>().AsNoTracking().Where(p => ids.Contains(p.CycleId) && p.Status != PerformanceStatus.Excluded)
            .GroupBy(p => p.CycleId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = cycles.Select(c => CycleView(c, counts.GetValueOrDefault(c.Id))).ToList() });
    }

    public async Task<PeopleResult> CycleAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ReadCycles, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await scope.AllowsAsync(cycle, ReviewCycleAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var counts = await db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycleId).GroupBy(p => p.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            cycle = CycleView(cycle, counts.Where(x => x.Key != PerformanceStatus.Excluded).Sum(x => x.N)),
            participantsByStatus = counts.ToDictionary(x => x.Key, x => x.N),
            minRespondents = await ReviewService.MinRespondentsAsync(settings, cycle.CompanyId, cancellationToken).ConfigureAwait(false), // G33: 0 = peer and 360 results are never shown; the page says so before the round is opened
        });
    }

    /// <summary>Checks a cycle's fields; the values are returned parsed so the caller writes what it checked.</summary>
    private async Task<(Dictionary<string, string[]> Errors, IReadOnlyDictionary<string, DateOnly>? Phases, PolicyRule? Rule)> CheckCycleAsync(CycleInput input, Guid companyId, bool draft, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            errors["name"] = [PerformanceRules.Required];
        }
        else if (input.Name.Trim().Length > 200)
        {
            errors["name"] = [PerformanceRules.TextTooLong];
        }

        IReadOnlyDictionary<string, DateOnly>? phases = null;
        PolicyRule? rule = null;
        if (draft)
        {
            if (input.CycleType is null || !PerformanceRules.CycleTypes.Contains(input.CycleType))
            {
                errors["cycleType"] = [PerformanceRules.CycleTypeInvalid];
            }

            if (input.PeriodStart is null || input.PeriodEnd is null || input.PeriodEnd <= input.PeriodStart)
            {
                errors["periodEnd"] = [PerformanceRules.PeriodInvalid];
            }

            if (PerformanceRules.CheckReviewTypes(input.ReviewTypes) is { } rt)
            {
                errors["reviewTypes"] = [rt];
            }

            if (input.EligibilityRule is not { } json)
            {
                errors["eligibilityRule"] = [PerformanceRules.Required];
            }
            else
            {
                var (parsed, problem) = PolicyRules.Parse(json, PolicyRules.Attributes);
                if (problem is not null)
                {
                    errors["eligibilityRule"] = [problem];
                }
                else
                {
                    rule = parsed;
                    var unknown = await UnknownRuleIdsAsync(companyId, parsed!, ct).ConfigureAwait(false);
                    if (unknown)
                    {
                        errors["eligibilityRule"] = [PerformanceRules.RuleInvalid];
                    }
                }
            }

            if (input.FormId is not { } formId)
            {
                errors["formId"] = [PerformanceRules.Required];
            }
            else if (!await db.Set<FormDefinition>().AsNoTracking().AnyAsync(f => f.Id == formId && f.CompanyId == companyId && !f.IsDeleted && f.IsActive && f.Purpose == "appraisal", ct).ConfigureAwait(false))
            {
                errors["formId"] = [PerformanceRules.FormUnknown];
            }
        }

        if (input.PeriodStart is { } start || !draft)
        {
            var (parsedPhases, error) = PerformanceRules.ParsePhases(input.Phases, input.PeriodStart ?? DateOnly.MinValue);
            if (error is not null)
            {
                errors["phases"] = [error];
            }
            else
            {
                phases = parsedPhases;
            }
        }
        else
        {
            errors["periodStart"] = [PerformanceRules.PeriodInvalid];
        }

        return (errors, phases, rule);
    }

    /// <summary>True when the rule names a location, branch, grade or unit that does not exist in the company (a typo must not select nobody quietly).</summary>
    private async Task<bool> UnknownRuleIdsAsync(Guid companyId, PolicyRule rule, CancellationToken ct)
    {
        var grades = PolicyRules.Ids(rule, PolicyRules.Grade).Distinct().ToList();
        if (grades.Count > 0 && await db.Set<Grade>().AsNoTracking().CountAsync(g => grades.Contains(g.Id) && g.CompanyId == companyId, ct).ConfigureAwait(false) != grades.Count)
        {
            return true;
        }

        var units = PolicyRules.Ids(rule, PolicyRules.Unit).Distinct().ToList();
        if (units.Count > 0 && (await org.FindAsync(Erp.Kernel.Contracts.Org.OrgRecordKind.OrgUnit, units, ct).ConfigureAwait(false)).Count != units.Count)
        {
            return true;
        }

        var branches = PolicyRules.Ids(rule, PolicyRules.Branch).Distinct().ToList();
        if (branches.Count > 0 && (await org.FindAsync(Erp.Kernel.Contracts.Org.OrgRecordKind.Branch, branches, ct).ConfigureAwait(false)).Count != branches.Count)
        {
            return true;
        }

        var locations = PolicyRules.Ids(rule, PolicyRules.Location).Distinct().ToList();
        return locations.Count > 0 && (await org.FindAsync(Erp.Kernel.Contracts.Org.OrgRecordKind.Location, locations, ct).ConfigureAwait(false)).Count != locations.Count;
    }

    public async Task<PeopleResult> CreateCycleAsync(CycleInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageCycles, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (input.CompanyId is not { } companyId || !await MayManageCycleAsync(companyId, cancellationToken).ConfigureAwait(false))
        {
            return input.CompanyId is null ? PeopleResult.Fields(Single("companyId", PerformanceRules.Required)) : PeopleResult.NotFound;
        }

        var (errors, phases, rule) = await CheckCycleAsync(input, companyId, true, cancellationToken).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var cycle = new ReviewCycle
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = companyId,
            Name = input.Name!.Trim(),
            CycleType = input.CycleType!,
            PeriodStart = input.PeriodStart!.Value,
            PeriodEnd = input.PeriodEnd!.Value,
            FormId = input.FormId!.Value,
            EligibilityRule = rule!.ToJson(),
            Phases = JsonDocument.Parse(PerformanceRules.PhasesJson(phases!)),
            ReviewTypes = [.. input.ReviewTypes!],
            Status = PerformanceStatus.Draft,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        return await InTransactionAsync(null, () =>
        {
            db.Add(cycle);
            return Task.FromResult(new PeopleResult(PeopleOutcome.Created, Body: CycleView(cycle, 0)));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateCycleAsync(Guid cycleId, CycleInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageCycles, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await MayManageCycleAsync(peek.CompanyId, cancellationToken).ConfigureAwait(false))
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

            if (input.RowVersion is { } v && v != cycle.RowVersion)
            {
                return PeopleResult.Conflict(Erp.Hrm.Infrastructure.People.PersonService.Concurrency);
            }

            var draft = cycle.Status == PerformanceStatus.Draft;
            // The cycle's own values stand where the caller sent none; an open cycle takes only a new name and new deadlines.
            var merged = input with
            {
                CompanyId = cycle.CompanyId,
                Name = input.Name ?? cycle.Name,
                CycleType = input.CycleType ?? cycle.CycleType,
                PeriodStart = input.PeriodStart ?? cycle.PeriodStart,
                PeriodEnd = input.PeriodEnd ?? cycle.PeriodEnd,
                FormId = input.FormId ?? cycle.FormId,
                EligibilityRule = input.EligibilityRule ?? cycle.EligibilityRule.RootElement.Clone(),
                Phases = input.Phases ?? cycle.Phases.RootElement.Clone(),
                ReviewTypes = input.ReviewTypes ?? cycle.ReviewTypes,
            };
            if (!draft && (merged.CycleType != cycle.CycleType || merged.PeriodStart != cycle.PeriodStart || merged.PeriodEnd != cycle.PeriodEnd || merged.FormId != cycle.FormId
                           || !merged.ReviewTypes!.SequenceEqual(cycle.ReviewTypes) || input.EligibilityRule is not null))
            {
                return PeopleResult.Conflict(PerformanceRules.CycleNotDraft);
            }

            var (errors, phases, rule) = await CheckCycleAsync(merged, cycle.CompanyId, draft, cancellationToken).ConfigureAwait(false);
            if (errors.Count > 0)
            {
                return PeopleResult.Fields(errors);
            }

            if (!draft)
            {
                await MoveReviewDatesAsync(cycle, phases!, cancellationToken).ConfigureAwait(false);
            }

            cycle.Name = merged.Name!.Trim();
            cycle.Phases = JsonDocument.Parse(PerformanceRules.PhasesJson(phases!));
            if (draft)
            {
                cycle.CycleType = merged.CycleType!;
                cycle.PeriodStart = merged.PeriodStart!.Value;
                cycle.PeriodEnd = merged.PeriodEnd!.Value;
                cycle.FormId = merged.FormId!.Value;
                cycle.EligibilityRule = rule!.ToJson();
                cycle.ReviewTypes = [.. merged.ReviewTypes!];
            }
            else
            {
                cycle.PhaseReminders = null; // a moved deadline is reminded again when it comes
            }

            Employments.EmploymentApplier.Bump(cycle, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: CycleView(cycle));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A moved deadline of the round moves the date of the reviews that still wait and followed it (a date given to one review by hand stays), and their reminder starts again (G34, B156).
    /// </summary>
    private async Task MoveReviewDatesAsync(ReviewCycle cycle, IReadOnlyDictionary<string, DateOnly> phases, CancellationToken ct)
    {
        var before = PerformanceRules.ParsePhases(cycle.Phases.RootElement, DateOnly.MinValue).Phases;
        var waiting = await db.Set<ReviewAssignment>().Where(a => (a.Status == "pending" || a.Status == "proposed") && a.DueDate != null && db.Set<ReviewParticipant>().Any(p => p.Id == a.ParticipantId && p.CycleId == cycle.Id)).ToListAsync(ct).ConfigureAwait(false);
        foreach (var a in waiting)
        {
            var phase = ReviewRules.PhaseOf(a.ReviewType);
            if (before?[phase] != a.DueDate || phases[phase] == a.DueDate)
            {
                continue;
            }

            if (a.IsAnonymous)
            {
                // The change log has the round's new deadline; an anonymous review gets no entry of its own.
                db.Entry(a).State = EntityState.Detached;
                var moved = phases[phase];
                await db.Set<ReviewAssignment>().Where(x => x.Id == a.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.DueDate, moved).SetProperty(x => x.ReminderStage, (string?)null), ct).ConfigureAwait(false);
                continue;
            }

            a.DueDate = phases[phase];
            a.ReminderStage = null;
            Employments.EmploymentApplier.Bump(a, clock.UtcNow, actor.UserId);
        }
    }

    public Task<PeopleResult> OpenCycleAsync(Guid cycleId, long? rowVersion, CancellationToken cancellationToken) =>
        MoveCycleAsync(cycleId, rowVersion, async cycle =>
        {
            if (cycle.Status != PerformanceStatus.Draft)
            {
                return PeopleResult.Conflict(PerformanceRules.CycleNotDraft);
            }

            var form = await db.Set<FormDefinition>().AsNoTracking().FirstOrDefaultAsync(f => f.Id == cycle.FormId && !f.IsDeleted && f.IsActive, cancellationToken).ConfigureAwait(false);
            if (form is null || form.ActiveVersionId is null)
            {
                return PeopleResult.Conflict(PerformanceRules.FormNotPublished);
            }

            if (!await db.Set<ReviewParticipant>().AnyAsync(p => p.CycleId == cycle.Id && p.Status != PerformanceStatus.Excluded, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(PerformanceRules.CycleNoParticipants);
            }

            cycle.Status = PerformanceStatus.GoalSetting;
            cycle.OpenedAt = clock.UtcNow;
            cycle.PhaseReminders = null;
            await TellOpenedAsync(cycle, await db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycle.Id && p.Status != PerformanceStatus.Excluded).ToListAsync(cancellationToken).ConfigureAwait(false), true, cancellationToken).ConfigureAwait(false);
            return null;
        }, cancellationToken);

    /// <summary>
    /// Tells the people of a round that it has opened (G34, B156, R-3868): everybody who takes part and, when the round itself opens, their line managers; one notice each, with the day the goals are due
    /// while it is still ahead (R-3885: whoever joins later is not told to finish on a day that has passed).
    /// </summary>
    private async Task TellOpenedAsync(ReviewCycle cycle, List<ReviewParticipant> participants, bool withManagers, CancellationToken ct)
    {
        if (!PerformanceRules.IsOpen(cycle.Status) || participants.Count == 0)
        {
            return;
        }

        var own = participants.Select(p => p.EmploymentId).ToHashSet();
        var managers = withManagers ? participants.Where(p => p.ManagerEmploymentId != null).Select(p => p.ManagerEmploymentId!.Value).ToHashSet() : [];
        var ids = own.Union(managers).ToList();
        var users = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id) && CurrentStatuses.Contains(e.Status) && e.UserRef != null).Select(e => new { e.Id, User = e.UserRef!.Value }).ToListAsync(ct).ConfigureAwait(false);
        var goalsBy = PerformanceRules.ParsePhases(cycle.Phases.RootElement, DateOnly.MinValue).Phases?["goal_setting"];
        var ahead = goalsBy >= await applier.TodayAsync(cycle.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        foreach (var person in users.GroupBy(u => u.User))
        {
            applier.RaiseFor(PerformanceEvents.RoundOpened, PerformanceEvents.CycleAggregateType, cycle.Id, clock.UtcNow, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["cycle_id"] = cycle.Id, ["cycle_name"] = cycle.Name, ["goals"] = ahead ? "ahead" : "past", ["goals_by"] = goalsBy?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                ["recipient_user_id"] = person.Key, ["company_id"] = cycle.CompanyId, ["link"] = person.Any(u => own.Contains(u.Id)) ? "/performance/goals" : "/performance/team",
            });
        }
    }

    public Task<PeopleResult> AdvanceCycleAsync(Guid cycleId, long? rowVersion, CancellationToken cancellationToken) =>
        MoveCycleAsync(cycleId, rowVersion, cycle =>
        {
            if (cycle.Status == PerformanceStatus.Closed)
            {
                return Task.FromResult<PeopleResult?>(PeopleResult.Conflict(PerformanceRules.CycleClosed));
            }

            if (PerformanceRules.NextStatus(cycle.Status) is not { } next)
            {
                return Task.FromResult<PeopleResult?>(PeopleResult.Conflict(PerformanceRules.CannotAdvance));
            }

            cycle.Status = next;
            return Task.FromResult<PeopleResult?>(null);
        }, cancellationToken);

    public Task<PeopleResult> CloseCycleAsync(Guid cycleId, long? rowVersion, CancellationToken cancellationToken) =>
        MoveCycleAsync(cycleId, rowVersion, cycle =>
        {
            if (!PerformanceRules.IsOpen(cycle.Status))
            {
                return Task.FromResult<PeopleResult?>(PeopleResult.Conflict(cycle.Status == PerformanceStatus.Closed ? PerformanceRules.CycleClosed : PerformanceRules.CycleNotOpen));
            }

            cycle.Status = PerformanceStatus.Closed;
            cycle.ClosedAt = clock.UtcNow;
            return Task.FromResult<PeopleResult?>(null);
        }, cancellationToken);

    private async Task<PeopleResult> MoveCycleAsync(Guid cycleId, long? rowVersion, Func<ReviewCycle, Task<PeopleResult?>> change, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageCycles, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, ct).ConfigureAwait(false);
        if (peek is null || !await MayManageCycleAsync(peek.CompanyId, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(cycleId, async () =>
        {
            var cycle = await db.Set<ReviewCycle>().FirstAsync(c => c.Id == cycleId, ct).ConfigureAwait(false);
            if (rowVersion is { } v && v != cycle.RowVersion)
            {
                return PeopleResult.Conflict(Erp.Hrm.Infrastructure.People.PersonService.Concurrency);
            }

            if (await change(cycle).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            Employments.EmploymentApplier.Bump(cycle, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: CycleView(cycle));
        }, ct).ConfigureAwait(false);
    }

    // ---- participants ----------------------------------------------------------------------------------------------------------------------------------------

    public async Task<PeopleResult> ParticipantsAsync(Guid cycleId, string? status, int? limit, int? offset, CancellationToken cancellationToken)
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

        var query = await scope.ApplyAsync(db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycleId), ReviewParticipantAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (Trimmed(status) is { } s)
        {
            query = query.Where(p => p.Status == s);
        }

        var take = Math.Clamp(limit ?? 500, 1, 2000);
        var rows = await query.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).Skip(Math.Max(0, offset ?? 0)).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(p => p.EmploymentId).Concat(rows.Where(p => p.ManagerEmploymentId != null).Select(p => p.ManagerEmploymentId!.Value)).Distinct().ToList();
        var people = await PeopleAsync(ids, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            cycleId,
            items = rows.Select(p => new
            {
                id = p.Id,
                employmentId = p.EmploymentId,
                employeeNo = people.GetValueOrDefault(p.EmploymentId)?.No,
                name = people.GetValueOrDefault(p.EmploymentId)?.Name,
                managerEmploymentId = p.ManagerEmploymentId,
                managerName = p.ManagerEmploymentId is { } m ? people.GetValueOrDefault(m)?.Name : null,
                status = p.Status,
                source = p.Source,
                reason = p.Reason,
                rowVersion = p.RowVersion,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> GenerateParticipantsAsync(Guid cycleId, GenerateInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageParticipants, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await MayManageParticipantsAsync(peek.CompanyId, Guid.Empty, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var preview = input.Preview == true;
        return await InTransactionAsync(cycleId, async () =>
        {
            var cycle = await db.Set<ReviewCycle>().FirstAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
            if (cycle.Status == PerformanceStatus.Closed)
            {
                return PeopleResult.Conflict(PerformanceRules.CycleClosed);
            }

            var (rule, problem) = PolicyRules.Parse(cycle.EligibilityRule.RootElement, PolicyRules.Attributes);
            if (rule is null)
            {
                return PeopleResult.Conflict(problem ?? PerformanceRules.RuleInvalid);
            }

            var now = clock.UtcNow;
            var today = await applier.TodayAsync(cycle.CompanyId, now, cancellationToken).ConfigureAwait(false);
            var everyone = await PolicyAttributeReader.CompanyAsync(db, cycle.CompanyId, CurrentStatuses, today, cancellationToken).ConfigureAwait(false);
            var roots = PolicyRules.SubtreeRoots(rule).Distinct().ToList();
            var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : await org.SubtreesAsync(roots, today, cancellationToken).ConfigureAwait(false);
            var eligible = everyone.Where(x => PolicyRules.Evaluate(rule, x.Attributes, subtrees).Met).Select(x => x.Employment).ToList();

            var existing = await db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycleId).ToDictionaryAsync(p => p.EmploymentId, p => p.Status, cancellationToken).ConfigureAwait(false);
            var fresh = eligible.Where(e => !existing.ContainsKey(e.Id)).OrderBy(e => e.EmployeeNo, StringComparer.Ordinal).ToList();
            var assignments = await AssignmentsAsync(fresh.Select(e => e.Id).ToList(), today, cancellationToken).ConfigureAwait(false);
            var people = await PeopleAsync(fresh.Select(e => e.Id).ToList(), cancellationToken).ConfigureAwait(false);
            if (!preview)
            {
                var added = new List<ReviewParticipant>();
                foreach (var e in fresh)
                {
                    added.Add(new ReviewParticipant
                    {
                        Id = Guid.CreateVersion7(now),
                        CompanyId = cycle.CompanyId,
                        CycleId = cycleId,
                        EmploymentId = e.Id,
                        ManagerEmploymentId = assignments.GetValueOrDefault(e.Id).ManagerId,
                        Status = PerformanceStatus.NotStarted,
                        Source = "rule",
                        CreatedAt = now,
                        CreatedBy = actor.UserId,
                        UpdatedAt = now,
                        UpdatedBy = actor.UserId,
                        RowVersion = 1,
                    });
                }

                db.AddRange(added);
                await TellOpenedAsync(cycle, added, false, cancellationToken).ConfigureAwait(false);
            }

            return new PeopleResult(preview ? PeopleOutcome.Done : PeopleOutcome.Created, Body: new
            {
                cycleId,
                preview,
                eligible = eligible.Count,
                added = fresh.Count,
                alreadyIn = eligible.Count(e => existing.TryGetValue(e.Id, out var st) && st != PerformanceStatus.Excluded),
                leftOut = eligible.Count(e => existing.TryGetValue(e.Id, out var st) && st == PerformanceStatus.Excluded),
                people = fresh.Take(200).Select(e => new { employmentId = e.Id, employeeNo = e.EmployeeNo, name = people.GetValueOrDefault(e.Id)?.Name }).ToList(),
            });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> AddParticipantAsync(Guid cycleId, ParticipantAddInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageParticipants, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.EmploymentId is null)
        {
            errors["employmentId"] = [PerformanceRules.Required];
        }

        if (Trimmed(input.Reason) is null)
        {
            errors["reason"] = [PerformanceRules.ReasonRequired];
        }
        else if (input.Reason!.Trim().Length > 500)
        {
            errors["reason"] = [PerformanceRules.TextTooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == input.EmploymentId!.Value && e.CompanyId == peek.CompanyId, cancellationToken).ConfigureAwait(false);
        if (employment is null || !await MayManageParticipantsAsync(peek.CompanyId, employment.Id, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!CurrentStatuses.Contains(employment.Status))
        {
            return PeopleResult.Conflict(PerformanceRules.EmploymentClosed);
        }

        return await InTransactionAsync(cycleId, async () =>
        {
            var cycle = await db.Set<ReviewCycle>().FirstAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
            if (cycle.Status == PerformanceStatus.Closed)
            {
                return PeopleResult.Conflict(PerformanceRules.CycleClosed);
            }

            var now = clock.UtcNow;
            var today = await applier.TodayAsync(cycle.CompanyId, now, cancellationToken).ConfigureAwait(false);
            var manager = (await AssignmentsAsync([employment.Id], today, cancellationToken).ConfigureAwait(false)).GetValueOrDefault(employment.Id).ManagerId;
            var row = await db.Set<ReviewParticipant>().FirstOrDefaultAsync(p => p.CycleId == cycleId && p.EmploymentId == employment.Id, cancellationToken).ConfigureAwait(false);
            if (row is not null)
            {
                if (row.Status != PerformanceStatus.Excluded)
                {
                    return PeopleResult.Conflict(PerformanceRules.ParticipantExists);
                }

                row.Status = PerformanceStatus.NotStarted;
                row.ManagerEmploymentId = manager;
                row.Source = "manual";
                row.Reason = input.Reason!.Trim();
                Employments.EmploymentApplier.Bump(row, now, actor.UserId);
            }
            else
            {
                row = new ReviewParticipant
                {
                    Id = Guid.CreateVersion7(now),
                    CompanyId = cycle.CompanyId,
                    CycleId = cycleId,
                    EmploymentId = employment.Id,
                    ManagerEmploymentId = manager,
                    Status = PerformanceStatus.NotStarted,
                    Source = "manual",
                    Reason = input.Reason!.Trim(),
                    CreatedAt = now,
                    CreatedBy = actor.UserId,
                    UpdatedAt = now,
                    UpdatedBy = actor.UserId,
                    RowVersion = 1,
                };
                db.Add(row);
            }

            await TellOpenedAsync(cycle, [row], false, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, cycleId, employmentId = row.EmploymentId, status = row.Status, source = row.Source, reason = row.Reason, rowVersion = row.RowVersion });
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<PeopleResult> ExcludeParticipantAsync(Guid participantId, ParticipantReasonInput input, CancellationToken cancellationToken) =>
        ChangeParticipantAsync(participantId, input, exclude: true, cancellationToken);

    public Task<PeopleResult> IncludeParticipantAsync(Guid participantId, ParticipantReasonInput input, CancellationToken cancellationToken) =>
        ChangeParticipantAsync(participantId, input, exclude: false, cancellationToken);

    private async Task<PeopleResult> ChangeParticipantAsync(Guid participantId, ParticipantReasonInput input, bool exclude, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageParticipants, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewParticipant>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == participantId, ct).ConfigureAwait(false);
        if (peek is null || !await MayManageParticipantsAsync(peek.CompanyId, peek.EmploymentId, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var reason = Trimmed(input.Reason);
        if (reason is null)
        {
            return PeopleResult.Fields(Single("reason", PerformanceRules.ReasonRequired));
        }

        if (reason.Length > 500)
        {
            return PeopleResult.Fields(Single("reason", PerformanceRules.TextTooLong));
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var row = await db.Set<ReviewParticipant>().FirstAsync(p => p.Id == participantId, ct).ConfigureAwait(false);
            if (input.RowVersion is { } v && v != row.RowVersion)
            {
                return PeopleResult.Conflict(Erp.Hrm.Infrastructure.People.PersonService.Concurrency);
            }

            if (exclude && row.Status == PerformanceStatus.Excluded)
            {
                return PeopleResult.Conflict(PerformanceRules.AlreadyExcluded);
            }

            if (!exclude && row.Status != PerformanceStatus.Excluded)
            {
                return PeopleResult.Conflict(PerformanceRules.NotExcluded);
            }

            if (exclude && row.Status == "signed_off")
            {
                return PeopleResult.Conflict(PerformanceRules.CycleClosed);
            }

            row.Status = exclude ? PerformanceStatus.Excluded : PerformanceStatus.NotStarted;
            row.Reason = reason;
            Employments.EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
            if (!exclude)
            {
                await TellOpenedAsync(await db.Set<ReviewCycle>().AsNoTracking().FirstAsync(c => c.Id == row.CycleId, ct).ConfigureAwait(false), [row], false, ct).ConfigureAwait(false);
            }

            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, cycleId = row.CycleId, employmentId = row.EmploymentId, status = row.Status, reason = row.Reason, rowVersion = row.RowVersion });
        }, ct).ConfigureAwait(false);
    }
}
