using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Performance.Talent;

/// <summary>
/// Calibration, talent grid, continuous feedback, check-ins and improvement plans (slice S1.73c; FR-HRM-PRF-05 to PRF-08, FR-XM-32, R-1470 to R-1479). A review's own rating is never changed: a calibration
/// is a new row that waits for approval (document type <c>hrm.calibration</c>; HR decides, never the proposer or the person) and the effective rating is the latest approved one. No band, limit or
/// threshold is built in: the guideline and the 9-box rules are the customer's entries on the cycle.
/// </summary>
internal sealed partial class TalentService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    EmploymentApplier applier,
    IWorkflowService workflow) : ITalentService
{
    private static readonly string[] CurrentStatuses = ["active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    private async Task<PeopleResult> InTransactionAsync(Guid? lockOn, Func<Task<PeopleResult>> work, CancellationToken ct)
    {
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult result = PeopleResult.NotFound;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                if (lockOn is { } id)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({PerformanceLock.Key(id)}, 0))", ct).ConfigureAwait(false);
                }

                result = await work().ConfigureAwait(false);
                if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done or PeopleOutcome.Pending)
                {
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            return result;
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    private static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private async Task<bool> Has(string permission, CancellationToken ct) => await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false);

    private async Task<Guid[]> MyEmploymentsAsync(CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).Select(e => e.Id).ToArrayAsync(ct).ConfigureAwait(false);

    private async Task<bool> IsMineAsync(Guid employmentId, CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == employmentId && e.UserRef == actor.UserId, ct).ConfigureAwait(false);

    private sealed record Person(string No, string Name);

    private async Task<Dictionary<Guid, Person>> PeopleAsync(IReadOnlyCollection<Guid> employmentIds, CancellationToken ct)
    {
        var rows = await (from e in db.Set<Employment>().AsNoTracking()
                          join p in db.Set<Domain.Generated.Person>().AsNoTracking() on e.PersonId equals p.Id
                          where employmentIds.Contains(e.Id)
                          select new { e.Id, e.EmployeeNo, p.FirstName, p.LastName }).ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => new Person(r.EmployeeNo, string.Join(' ', new[] { r.FirstName, r.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)))));
    }

    /// <summary>The effective rating of each participant of a cycle: the latest approved calibration, else the review's own final rating.</summary>
    private async Task<Dictionary<Guid, string>> EffectiveRatingsAsync(Guid cycleId, CancellationToken ct)
    {
        var participants = await db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycleId && p.SignedOffAt != null && p.FinalRating != null)
            .Select(p => new { p.Id, p.FinalRating }).ToListAsync(ct).ConfigureAwait(false);
        var approved = await db.Set<CalibrationAdjustment>().AsNoTracking().Where(a => a.CycleId == cycleId && a.Status == "approved").OrderBy(a => a.DecidedAt).ThenBy(a => a.Id)
            .Select(a => new { a.ParticipantId, a.NewRating }).ToListAsync(ct).ConfigureAwait(false);
        var result = participants.ToDictionary(p => p.Id, p => p.FinalRating!);
        foreach (var a in approved)
        {
            if (result.ContainsKey(a.ParticipantId))
            {
                result[a.ParticipantId] = a.NewRating;
            }
        }

        return result;
    }

    private async Task<FormScale?> ScaleOfAsync(Guid participantId, CancellationToken ct)
    {
        var formVersionId = await (from a in db.Set<ReviewAssignment>().AsNoTracking()
                                   join r in db.Set<FormResponse>().AsNoTracking() on a.FormResponseId equals r.Id
                                   where a.ParticipantId == participantId && a.ReviewType == "manager" && r.Score != null
                                   orderby r.SubmittedAt
                                   select (Guid?)r.FormVersionId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (formVersionId is null)
        {
            return null;
        }

        var version = await db.Set<FormVersion>().AsNoTracking().FirstAsync(v => v.Id == formVersionId, ct).ConfigureAwait(false);
        var schema = FormRules.ParseSchema(version.Schema.RootElement).Schema;
        return schema is null ? null : ReviewRules.RatingScale(schema);
    }

    // ------------------------------------------------------------------ calibration (FR-HRM-PRF-05)

    public async Task<PeopleResult> CalibrationAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        if (!await Has(TalentPermissions.Calibrate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await scope.AllowsActionAsync(cycle, ReviewCycleAccess.Scope, TalentPermissions.Calibrate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var inScope = await scope.ApplyAsync(db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycleId && p.SignedOffAt != null && p.FinalRating != null),
            ReviewParticipantAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await inScope.Select(p => new { p.Id, p.EmploymentId, p.ManagerEmploymentId, p.FinalRating }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var effective = await EffectiveRatingsAsync(cycleId, cancellationToken).ConfigureAwait(false);
        var today = await applier.TodayAsync(cycle.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(r => r.EmploymentId).ToList();
        var units = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => ids.Contains(a.EmploymentId) && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today))
            .Select(a => new { a.EmploymentId, a.OrgUnitId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var unitOf = units.GroupBy(u => u.EmploymentId).ToDictionary(g => g.Key, g => g.First().OrgUnitId);

        var items = rows.Select(r => (r.Id, r.EmploymentId, r.ManagerEmploymentId, Original: r.FinalRating!, Rating: effective.GetValueOrDefault(r.Id, r.FinalRating!), Unit: unitOf.GetValueOrDefault(r.EmploymentId))).ToList();
        var names = await PeopleAsync(items.Select(i => i.ManagerEmploymentId).Where(m => m is not null).Select(m => m!.Value).Distinct().ToList(), cancellationToken).ConfigureAwait(false);
        var guideline = TalentRules.ParseGuideline(cycle.CalibrationGuideline?.RootElement);
        var counts = TalentRules.Counts(items.Select(i => i.Rating));
        var pending = await db.Set<CalibrationAdjustment>().AsNoTracking().Where(a => a.CycleId == cycleId && a.Status == "pending")
            .Select(a => new { a.Id, a.ParticipantId, a.EmploymentId, a.OriginalRating, a.NewRating, a.Reason, a.InstanceId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var pendingPeople = await PeopleAsync(pending.Select(p => p.EmploymentId).ToList(), cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            cycleId,
            cycleStatus = cycle.Status,
            total = items.Count,
            guideline = cycle.CalibrationGuideline?.RootElement,
            counts,
            breaches = guideline is null ? [] : TalentRules.Breaches(guideline, counts),
            byUnit = items.GroupBy(i => i.Unit).OrderBy(g => g.Key).Select(g => new { unitId = g.Key, total = g.Count(), counts = TalentRules.Counts(g.Select(i => i.Rating)) }).ToList(),
            byManager = items.GroupBy(i => i.ManagerEmploymentId).OrderBy(g => g.Key).Select(g => new
            {
                managerEmploymentId = g.Key, employeeNo = g.Key is { } m ? names.GetValueOrDefault(m)?.No : null, name = g.Key is { } m2 ? names.GetValueOrDefault(m2)?.Name : null,
                total = g.Count(), counts = TalentRules.Counts(g.Select(i => i.Rating)),
            }).ToList(),
            adjusted = items.Count(i => i.Rating != i.Original),
            pending = pending.Select(p => new { adjustmentId = p.Id, participantId = p.ParticipantId, employmentId = p.EmploymentId, employeeNo = pendingPeople.GetValueOrDefault(p.EmploymentId)?.No,
                name = pendingPeople.GetValueOrDefault(p.EmploymentId)?.Name, original = p.OriginalRating, proposed = p.NewRating, reason = p.Reason, instanceId = p.InstanceId }).ToList(),
        });
    }

    public async Task<PeopleResult> SetGuidelineAsync(Guid cycleId, GuidelineInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await Has(TalentPermissions.Calibrate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsActionAsync(peek, ReviewCycleAccess.Scope, TalentPermissions.Calibrate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var wanted = input.Guideline is { ValueKind: not JsonValueKind.Null };
        if (wanted && TalentRules.ParseGuideline(input.Guideline) is null)
        {
            return PeopleResult.Invalid(TalentRules.BadGuideline);
        }

        return await InTransactionAsync(cycleId, async () =>
        {
            var cycle = await db.Set<ReviewCycle>().FirstAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
            if (cycle.Status == PerformanceStatus.Closed)
            {
                return PeopleResult.Conflict(TalentRules.CycleClosed);
            }

            if (input.RowVersion is { } v && v != cycle.RowVersion)
            {
                return PeopleResult.Conflict(PersonService.Concurrency);
            }

            cycle.CalibrationGuideline = wanted ? JsonSerializer.SerializeToDocument(input.Guideline!.Value) : null;
            EmploymentApplier.Bump(cycle, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { cycleId, guideline = wanted });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ProposeAdjustmentAsync(Guid cycleId, CalibrationProposeInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await Has(TalentPermissions.Calibrate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var newRating = Trimmed(input.NewRating);
        var reason = Trimmed(input.Reason);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.ParticipantId is null)
        {
            errors["participantId"] = ["errors.data.required"];
        }

        if (newRating is null)
        {
            errors["newRating"] = ["errors.data.required"];
        }

        if (reason is null)
        {
            errors["reason"] = [TalentRules.ReasonRequired];
        }
        else if (reason.Length > TalentRules.MaxText)
        {
            errors["reason"] = [TalentRules.TextTooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var peek = await db.Set<ReviewParticipant>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == input.ParticipantId && p.CycleId == cycleId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsActionAsync(peek, ReviewParticipantAccess.Scope, TalentPermissions.Calibrate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(cycleId, async () =>
        {
            var p = await db.Set<ReviewParticipant>().FirstAsync(x => x.Id == peek.Id, cancellationToken).ConfigureAwait(false);
            var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
            if (cycle.Status == PerformanceStatus.Closed)
            {
                return PeopleResult.Conflict(TalentRules.CycleClosed);
            }

            if (p.SignedOffAt is null || p.FinalRating is null)
            {
                return PeopleResult.Conflict(TalentRules.NotSignedOff);
            }

            // Nobody calibrates their own rating (FR-XM-32).
            if (await IsMineAsync(p.EmploymentId, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(TalentRules.NotYourself);
            }

            var current = (await EffectiveRatingsAsync(cycleId, cancellationToken).ConfigureAwait(false)).GetValueOrDefault(p.Id, p.FinalRating);
            if (newRating == current)
            {
                return PeopleResult.Conflict(TalentRules.SameRating);
            }

            if (await db.Set<CalibrationAdjustment>().AnyAsync(a => a.ParticipantId == p.Id && a.Status == "pending", cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(TalentRules.PendingExists);
            }

            var scale = await ScaleOfAsync(p.Id, cancellationToken).ConfigureAwait(false);
            if (scale is not null && !(int.TryParse(newRating, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var step) && step >= scale.Min && step <= scale.Max))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["newRating"] = [TalentRules.UnknownBand] });
            }

            var now = clock.UtcNow;
            var row = new CalibrationAdjustment
            {
                Id = Guid.CreateVersion7(now), CompanyId = p.CompanyId, CycleId = cycleId, ParticipantId = p.Id, EmploymentId = p.EmploymentId, OriginalRating = p.FinalRating,
                NewRating = newRating!, Reason = reason!, Status = "pending", CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
            };
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var subject = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == p.EmploymentId, cancellationToken).ConfigureAwait(false);
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["company"] = JsonSerializer.SerializeToElement(p.CompanyId.ToString()),
                ["employment"] = JsonSerializer.SerializeToElement(subject.Id.ToString()),
                ["employee_no"] = JsonSerializer.SerializeToElement(subject.EmployeeNo),
                ["cycle"] = JsonSerializer.SerializeToElement(cycle.Name),
            };
            if (subject.UserRef is { } user)
            {
                values["employee"] = JsonSerializer.SerializeToElement(user.ToString());
            }

            var transaction = db.Database.CurrentTransaction!.GetDbTransaction();
            var started = await workflow.StartAsync(new WorkflowStartRequest(TalentEvents.CalibrationDocumentType, row.Id, p.CompanyId, subject.UserRef is { } u ? [u] : [], values), transaction, cancellationToken).ConfigureAwait(false);
            row.InstanceId = started.InstanceId;
            EmploymentApplier.Bump(row, now, actor.UserId);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { adjustmentId = row.Id, instanceId = started.InstanceId });
        }, cancellationToken).ConfigureAwait(false);
    }
}
