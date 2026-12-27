using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance.Talent;

internal sealed partial class TalentService
{
    // ------------------------------------------------------------------ 9-box grid (FR-HRM-PRF-06)

    public async Task<PeopleResult> SetGridRulesAsync(Guid cycleId, GridRulesInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await Has(TalentPermissions.Grid, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsActionAsync(peek, ReviewCycleAccess.Scope, TalentPermissions.Grid, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var wanted = input.Rules is { ValueKind: not JsonValueKind.Null };
        if (wanted && TalentRules.ParseGridRules(input.Rules) is null)
        {
            return PeopleResult.Invalid(TalentRules.BadGridRules);
        }

        return await InTransactionAsync(cycleId, async () =>
        {
            var cycle = await db.Set<ReviewCycle>().FirstAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
            if (input.RowVersion is { } v && v != cycle.RowVersion)
            {
                return PeopleResult.Conflict(PersonService.Concurrency);
            }

            cycle.GridRules = wanted ? JsonSerializer.SerializeToDocument(input.Rules!.Value) : null;
            EmploymentApplier.Bump(cycle, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { cycleId, gridRules = wanted });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> GridAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        if (!await Has(TalentPermissions.Grid, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await scope.AllowsActionAsync(cycle, ReviewCycleAccess.Scope, TalentPermissions.Grid, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (TalentRules.ParseGridRules(cycle.GridRules?.RootElement) is not { } rules)
        {
            return PeopleResult.Conflict(TalentRules.NoGridRules);
        }

        var inScope = await scope.ApplyAsync(db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycleId && p.SignedOffAt != null && p.FinalScore != null),
            ReviewParticipantAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await inScope.Select(p => new { p.EmploymentId, Score = p.FinalScore!.Value }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(r => r.EmploymentId).ToList();
        var placements = await db.Set<TalentPlacement>().AsNoTracking().Where(t => t.CycleId == cycleId && ids.Contains(t.EmploymentId)).ToDictionaryAsync(t => t.EmploymentId, cancellationToken).ConfigureAwait(false);
        var people = await PeopleAsync(ids, cancellationToken).ConfigureAwait(false);
        var members = rows.OrderBy(r => people.GetValueOrDefault(r.EmploymentId)?.No, StringComparer.Ordinal).Select(r =>
        {
            placements.TryGetValue(r.EmploymentId, out var placed);
            var worked = TalentRules.PerformanceBand(rules, r.Score);
            return new
            {
                employmentId = r.EmploymentId, employeeNo = people.GetValueOrDefault(r.EmploymentId)?.No, name = people.GetValueOrDefault(r.EmploymentId)?.Name,
                performanceBand = placed?.PerformanceBand ?? worked, performanceSource = placed?.PerformanceBand is null ? "review" : "manual", workedOutBand = worked,
                potentialBand = placed?.PotentialBand, reason = placed?.Reason,
            };
        }).ToList();
        var cells = members.Where(m => m.potentialBand is not null && m.performanceBand is not null).GroupBy(m => (m.performanceBand, m.potentialBand))
            .Select(g => new { performanceBand = g.Key.performanceBand, potentialBand = g.Key.potentialBand, count = g.Count() }).OrderBy(c => c.performanceBand).ThenBy(c => c.potentialBand).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            cycleId, performanceBands = rules.PerformanceBands.Select(b => b.Code), potentialBands = rules.PotentialBands, members, cells,
            unplaced = members.Count(m => m.potentialBand is null),
        });
    }

    public async Task<PeopleResult> PlaceAsync(Guid cycleId, Guid employmentId, GridPlacementInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await Has(TalentPermissions.Grid, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewParticipant>().AsNoTracking().FirstOrDefaultAsync(p => p.CycleId == cycleId && p.EmploymentId == employmentId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsActionAsync(peek, ReviewParticipantAccess.Scope, TalentPermissions.Grid, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (TalentRules.ParseGridRules(cycle.GridRules?.RootElement) is not { } rules)
        {
            return PeopleResult.Conflict(TalentRules.NoGridRules);
        }

        var potential = Trimmed(input.PotentialBand);
        var performance = Trimmed(input.PerformanceBand);
        var reason = Trimmed(input.Reason);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (potential is null || !rules.PotentialBands.Contains(potential))
        {
            errors["potentialBand"] = [TalentRules.UnknownBand];
        }

        if (performance is not null && !rules.PerformanceBands.Any(b => b.Code == performance))
        {
            errors["performanceBand"] = [TalentRules.UnknownBand];
        }

        if (performance is not null && reason is null)
        {
            errors["reason"] = [TalentRules.ReasonRequired];
        }

        if (reason is { Length: > TalentRules.MaxText })
        {
            errors["reason"] = [TalentRules.TextTooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await InTransactionAsync(cycleId, async () =>
        {
            var p = await db.Set<ReviewParticipant>().AsNoTracking().FirstAsync(x => x.Id == peek.Id, cancellationToken).ConfigureAwait(false);
            if (p.SignedOffAt is null)
            {
                return PeopleResult.Conflict(TalentRules.NotSignedOff);
            }

            // Nobody places themself (FR-XM-32 spirit: a rating of oneself is never set by oneself).
            if (await IsMineAsync(employmentId, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(TalentRules.NotYourself);
            }

            var now = clock.UtcNow;
            var row = await db.Set<TalentPlacement>().FirstOrDefaultAsync(t => t.CycleId == cycleId && t.EmploymentId == employmentId, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                row = new TalentPlacement
                {
                    Id = Guid.CreateVersion7(now), CompanyId = p.CompanyId, CycleId = cycleId, EmploymentId = employmentId, PotentialBand = potential!, PerformanceBand = performance, Reason = reason,
                    CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                };
                db.Add(row);
            }
            else
            {
                row.PotentialBand = potential!;
                row.PerformanceBand = performance;
                row.Reason = reason;
                EmploymentApplier.Bump(row, now, actor.UserId);
            }

            return new PeopleResult(PeopleOutcome.Done, Body: new { cycleId, employmentId, potentialBand = potential, performanceBand = performance });
        }, cancellationToken).ConfigureAwait(false);
    }
}
