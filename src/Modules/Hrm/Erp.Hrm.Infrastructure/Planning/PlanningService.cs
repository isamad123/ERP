using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Planning;

/// <summary>
/// Headcount plans and succession (slice S1.73d; FR-HRM-WFP-01, WFP-02, FR-XM-32, R-1480 to R-1489). A plan is a draft of one organization unit and period with a scenario name; amounts and growth are the
/// customer's own entries (no cost value is built in), the lines name positions or grades and a requisition by a free reference; a second person approves a plan (never its drafter, a database rule too)
/// and the approved plan of the same unit and period is superseded. Succession names critical roles and successors with a readiness code of the customer's option list; vacancy risk is derived and shown
/// with its reasons. Headcount counts people on the company's date, never FTE and never cost.
/// </summary>
internal sealed class PlanningService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    EmploymentApplier applier,
    IOrgStructure org,
    IOptionListReader options,
    ISettings settings) : IPlanningService
{
    private static readonly string[] CurrentStatuses = ["active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    private async Task<bool> Has(string permission, CancellationToken ct) => await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false);

    private static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private async Task<PeopleResult> InTransactionAsync(Func<Task<PeopleResult>> work, CancellationToken ct)
    {
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult result = PeopleResult.NotFound;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                result = await work().ConfigureAwait(false);
                if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done)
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
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return pg.ConstraintName switch
            {
                "ck_headcount_plans_two_people" => PeopleResult.Forbidden(TalentRules.PlanSelfApproval),
                _ when pg.ConstraintName?.Contains("headcount_plans", StringComparison.Ordinal) == true && pg.SqlState == "23505" => PeopleResult.Conflict(TalentRules.PlanApprovedOnce),
                _ => PersonService.Refusal(pg),
            };
        }
    }

    /// <summary>People on the company's date: in one unit, or in one position.</summary>
    private async Task<(int Unit, Dictionary<Guid, int> ByPosition)> HeadcountAsync(Guid companyId, Guid unitId, DateOnly day, CancellationToken ct)
    {
        var rows = await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                          join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                          where a.CompanyId == companyId && a.OrgUnitId == unitId && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day) && CurrentStatuses.Contains(e.Status)
                          select new { a.EmploymentId, a.PositionId }).ToListAsync(ct).ConfigureAwait(false);
        return (rows.Select(r => r.EmploymentId).Distinct().Count(), rows.Where(r => r.PositionId != null).GroupBy(r => r.PositionId!.Value).ToDictionary(g => g.Key, g => g.Select(x => x.EmploymentId).Distinct().Count()));
    }

    private static string? Money(decimal? value) => value?.ToString("0.0000", CultureInfo.InvariantCulture);

    private static bool TryMoney(string? text, out decimal? value)
    {
        value = null;
        if (Trimmed(text) is not { } t)
        {
            return true;
        }

        if (!decimal.TryParse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d) || d < 0 || decimal.Round(d, 4) != d)
        {
            return false;
        }

        value = d;
        return true;
    }

    // ------------------------------------------------------------------ headcount plans (FR-HRM-WFP-01)

    public async Task<PeopleResult> PlansAsync(Guid? orgUnitId, CancellationToken cancellationToken)
    {
        if (!await Has("hrm.headcount_plans.read", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = await scope.ApplyAsync(db.Set<HeadcountPlan>().AsNoTracking().Where(p => orgUnitId == null || p.OrgUnitId == orgUnitId), HeadcountPlanAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderByDescending(p => p.PeriodStart).ThenBy(p => p.Scenario).ThenBy(p => p.Id).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        var amounts = await Has(PlanningPermissions.PlansManage, cancellationToken).ConfigureAwait(false) || await Has(PlanningPermissions.PlansApprove, cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(r => r.Id).ToList();
        var totals = (await db.Set<HeadcountPlanLine>().AsNoTracking().Where(l => ids.Contains(l.PlanId)).GroupBy(l => l.PlanId).Select(g => new { g.Key, Count = g.Sum(l => l.PlannedHeadcount), Lines = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(x => x.Key);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(p => new
            {
                id = p.Id, orgUnitId = p.OrgUnitId, name = p.Name, scenario = p.Scenario, periodStart = p.PeriodStart, periodEnd = p.PeriodEnd, status = p.Status, growthPercent = p.GrowthPercent,
                budgetAmount = amounts ? Money(p.BudgetAmount) : null, currencyCode = amounts ? p.CurrencyCode : null, plannedHeadcount = totals.GetValueOrDefault(p.Id)?.Count ?? 0, lines = totals.GetValueOrDefault(p.Id)?.Lines ?? 0,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> PlanAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await Has("hrm.headcount_plans.read", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var plan = await db.Set<HeadcountPlan>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
        if (plan is null || !await scope.AllowsAsync(plan, HeadcountPlanAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var amounts = await Has(PlanningPermissions.PlansManage, cancellationToken).ConfigureAwait(false) || await Has(PlanningPermissions.PlansApprove, cancellationToken).ConfigureAwait(false);
        var lines = await db.Set<HeadcountPlanLine>().AsNoTracking().Where(l => l.PlanId == id).OrderBy(l => l.CreatedAt).ThenBy(l => l.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var today = await applier.TodayAsync(plan.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var (unitNow, byPosition) = await HeadcountAsync(plan.CompanyId, plan.OrgUnitId, today, cancellationToken).ConfigureAwait(false);
        var positionIds = lines.Where(l => l.PositionId != null).Select(l => l.PositionId!.Value).ToList();
        var positions = await db.Set<Position>().AsNoTracking().Where(p => positionIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken).ConfigureAwait(false);
        var planned = lines.Sum(l => l.PlannedHeadcount);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            id = plan.Id, orgUnitId = plan.OrgUnitId, name = plan.Name, scenario = plan.Scenario, periodStart = plan.PeriodStart, periodEnd = plan.PeriodEnd, status = plan.Status,
            growthPercent = plan.GrowthPercent, budgetAmount = amounts ? Money(plan.BudgetAmount) : null, currencyCode = amounts ? plan.CurrencyCode : null, assumptions = plan.Assumptions,
            approvedAt = plan.ApprovedAt, rowVersion = plan.RowVersion,
            comparison = new { asOf = today, currentHeadcount = unitNow, plannedHeadcount = planned, difference = planned - unitNow },
            lines = lines.Select(l => new
            {
                id = l.Id, positionId = l.PositionId, positionCode = l.PositionId is { } pid ? positions.GetValueOrDefault(pid)?.PositionCode : null, positionTitle = l.PositionId is { } pid2 ? positions.GetValueOrDefault(pid2)?.Title : null,
                gradeId = l.GradeId, plannedHeadcount = l.PlannedHeadcount, currentHeadcount = l.PositionId is { } p3 ? byPosition.GetValueOrDefault(p3) : (int?)null, lineBudget = amounts ? Money(l.LineBudget) : null,
                requisitionId = l.RequisitionId, note = l.Note,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> DraftAsync(HeadcountPlanInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await Has(PlanningPermissions.PlansManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var name = Trimmed(input.Name);
        var scenario = Trimmed(input.Scenario);
        var currency = Trimmed(input.CurrencyCode);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.OrgUnitId is null)
        {
            errors["orgUnitId"] = ["errors.data.required"];
        }

        if (name is null)
        {
            errors["name"] = [TalentRules.TextRequired];
        }

        if (scenario is null)
        {
            errors["scenario"] = [TalentRules.TextRequired];
        }

        if (input.PeriodStart is null || input.PeriodEnd is null || input.PeriodEnd < input.PeriodStart)
        {
            errors["periodStart"] = [TalentRules.BadDates];
        }

        if (!TryMoney(input.BudgetAmount, out var budget) || (budget is not null && (currency is null || currency.Length != 3 || currency.Any(c => c is < 'A' or > 'Z'))))
        {
            errors["budgetAmount"] = [TalentRules.BudgetCurrency];
        }

        if (input.GrowthPercent is { } g && (g < -100m || g > 1000m))
        {
            errors["growthPercent"] = ["errors.data.invalid_value"];
        }

        if (name is { Length: > 200 } || (input.Assumptions?.Length ?? 0) > TalentRules.MaxText)
        {
            errors["name"] = [TalentRules.TextTooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var units = await org.FindAsync(OrgRecordKind.OrgUnit, [input.OrgUnitId!.Value], cancellationToken).ConfigureAwait(false);
        var unit = units.Count > 0 ? units[0] : null;
        if (unit is null)
        {
            return PeopleResult.NotFound;
        }

        if (!unit.IsActive)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["orgUnitId"] = [TalentRules.UnitUnknown] });
        }

        var now = clock.UtcNow;
        var plan = new HeadcountPlan
        {
            Id = Guid.CreateVersion7(now), CompanyId = unit.CompanyId, OrgUnitId = unit.Id, Name = name!, Scenario = scenario!, PeriodStart = input.PeriodStart!.Value, PeriodEnd = input.PeriodEnd!.Value,
            GrowthPercent = input.GrowthPercent, BudgetAmount = budget, CurrencyCode = budget is null ? null : currency, Assumptions = Trimmed(input.Assumptions), Status = "draft",
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        if (!await scope.AllowsActionAsync(plan, HeadcountPlanAccess.Scope, PlanningPermissions.PlansManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        db.Add(plan);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { planId = plan.Id });
    }

    public async Task<PeopleResult> ReplaceLinesAsync(Guid id, IReadOnlyList<HeadcountLineInput> lines, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (!await Has(PlanningPermissions.PlansManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (lines.Count > 500)
        {
            return PeopleResult.Invalid(TalentRules.TextTooLong);
        }

        // A planned number the person was not shown comes from the line they send back (R-3198): the same post or grade of the same request.
        var unseen = await db.UnseenAsync("hrm.headcount_plan_lines", cancellationToken).ConfigureAwait(false);
        var before = unseen.Contains("planned_headcount") ? await db.Set<HeadcountPlanLine>().AsNoTracking().Where(l => l.PlanId == id).ToListAsync(cancellationToken).ConfigureAwait(false) : [];
        HeadcountPlanLine? Same(HeadcountLineInput l) => before.Find(b => b.PositionId == l.PositionId && b.GradeId == l.GradeId && b.RequisitionId == l.RequisitionId);
        if (before.Count > 0)
        {
            lines = [.. lines.Select(l => l with { PlannedHeadcount = l.PlannedHeadcount ?? Same(l)?.PlannedHeadcount })];
            if (lines.Any(l => Same(l) is { } b && b.PlannedHeadcount != l.PlannedHeadcount))
            {
                return PeopleResult.Forbidden(FieldShaping.NotEditable);
            }
        }

        var budgets = new List<decimal?>();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.PlannedHeadcount is null or < 0 || (l.PositionId is null && l.GradeId is null) || !TryMoney(l.LineBudget, out var b) || (l.Note?.Length ?? 0) > TalentRules.MaxText)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { [$"lines[{i}]"] = ["errors.data.invalid_value"] });
            }

            budgets.Add(b);
        }

        // One line for a post (R-3488): its number is planned once.
        var posts = new HashSet<Guid>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].PositionId is { } post && !posts.Add(post))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { [$"lines[{i}]"] = [TalentRules.PostTwice] });
            }
        }

        return await InTransactionAsync(async () =>
        {
            var plan = await db.Set<HeadcountPlan>().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
            if (plan is null || !await scope.AllowsActionAsync(plan, HeadcountPlanAccess.Scope, PlanningPermissions.PlansManage, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (plan.Status != "draft")
            {
                return PeopleResult.Conflict(TalentRules.NoPeriodPlan);
            }

            var positionIds = lines.Where(l => l.PositionId != null).Select(l => l.PositionId!.Value).Distinct().ToList();
            var known = await db.Set<Position>().AsNoTracking().Where(p => positionIds.Contains(p.Id) && p.CompanyId == plan.CompanyId).Select(p => p.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (known.Count != positionIds.Count)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["lines"] = ["errors.data.not_found"] });
            }

            var gradeIds = lines.Where(l => l.GradeId != null).Select(l => l.GradeId!.Value).Distinct().ToList();
            if (gradeIds.Count != await db.Set<Grade>().AsNoTracking().CountAsync(g => gradeIds.Contains(g.Id) && g.CompanyId == plan.CompanyId, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["lines"] = ["errors.data.not_found"] });
            }

            // A newly linked vacancy request must be one of the plan's company (gap part G16, B14; R-3852); a link the plan already holds is kept.
            var kept = await db.Set<HeadcountPlanLine>().AsNoTracking().Where(l => l.PlanId == id && l.RequisitionId != null).Select(l => l.RequisitionId!.Value).ToListAsync(cancellationToken).ConfigureAwait(false);
            var linked = lines.Where(l => l.RequisitionId is { } r && !kept.Contains(r)).Select(l => l.RequisitionId!.Value).Distinct().ToList();
            if (linked.Count != await db.Set<Requisition>().AsNoTracking().CountAsync(r => linked.Contains(r.Id) && r.CompanyId == plan.CompanyId, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["lines"] = ["errors.data.not_found"] });
            }

            var now = clock.UtcNow;
            db.RemoveRange(await db.Set<HeadcountPlanLine>().Where(l => l.PlanId == id).ToListAsync(cancellationToken).ConfigureAwait(false));
            for (var i = 0; i < lines.Count; i++)
            {
                var l = lines[i];
                db.Add(new HeadcountPlanLine
                {
                    Id = Guid.CreateVersion7(now), CompanyId = plan.CompanyId, PlanId = id, PositionId = l.PositionId, GradeId = l.GradeId, PlannedHeadcount = l.PlannedHeadcount!.Value, LineBudget = budgets[i],
                    RequisitionId = l.RequisitionId, Note = Trimmed(l.Note), CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                });
            }

            EmploymentApplier.Bump(plan, now, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { planId = id, lines = lines.Count });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ApproveAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await Has(PlanningPermissions.PlansApprove, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await InTransactionAsync(async () =>
        {
            var plan = await db.Set<HeadcountPlan>().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
            if (plan is null || !await scope.AllowsActionAsync(plan, HeadcountPlanAccess.Scope, PlanningPermissions.PlansApprove, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (plan.Status != "draft")
            {
                return PeopleResult.Conflict(TalentRules.NoPeriodPlan);
            }

            // Nobody approves a plan they drafted or last changed (FR-XM-32); the database also refuses the drafter.
            if (await OwnEmployment.SameAsync(db, plan.CreatedBy, actor.UserId, cancellationToken).ConfigureAwait(false) || await OwnEmployment.SameAsync(db, plan.UpdatedBy, actor.UserId, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(TalentRules.PlanSelfApproval);
            }

            var now = clock.UtcNow;
            foreach (var old in await db.Set<HeadcountPlan>().Where(p => p.OrgUnitId == plan.OrgUnitId && p.PeriodStart == plan.PeriodStart && p.PeriodEnd == plan.PeriodEnd && p.Status == "approved").ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                old.Status = "superseded";
                EmploymentApplier.Bump(old, now, actor.UserId);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            plan.Status = "approved";
            plan.ApprovedAt = now;
            plan.ApprovedBy = actor.UserId;
            EmploymentApplier.Bump(plan, now, actor.UserId);
            db.Add(new OutboxMessage
            {
                Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = PlanningEvents.PlanApproved, AggregateType = "hrm.headcount_plans", AggregateId = plan.Id,
                Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>(StringComparer.Ordinal) { ["plan_id"] = plan.Id, ["org_unit_id"] = plan.OrgUnitId, ["company_id"] = plan.CompanyId, ["scenario"] = plan.Scenario }, JsonSerializerOptions.Web),
                Headers = JsonSerializer.SerializeToDocument(new { actor = actor.UserId }, JsonSerializerOptions.Web),
            });
            return new PeopleResult(PeopleOutcome.Done, Body: new { planId = id, status = plan.Status });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CancelAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await Has(PlanningPermissions.PlansManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await InTransactionAsync(async () =>
        {
            var plan = await db.Set<HeadcountPlan>().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
            if (plan is null || !await scope.AllowsActionAsync(plan, HeadcountPlanAccess.Scope, PlanningPermissions.PlansManage, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (plan.Status is not ("draft" or "approved"))
            {
                return PeopleResult.Conflict(TalentRules.NoPeriodPlan);
            }

            plan.Status = "cancelled";
            EmploymentApplier.Bump(plan, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { planId = id, status = plan.Status });
        }, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ succession (FR-HRM-WFP-02)

    private async Task<HashSet<string>> ReadinessAsync(CancellationToken ct) =>
        [.. (await options.ItemsAsync(PlanningEvents.ReadinessList, true, ct).ConfigureAwait(false)).Select(i => i.Code)];

    /// <summary>The ratings the customer says mean ready (setting <c>hrm.wfp.ready_readiness</c>); none named means no successor is ready.</summary>
    private async Task<HashSet<string>> ReadyCodesAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(Contracts.Generated.HrmSettingKeys.HrmWfpReadyReadiness, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)] : [];
    }

    public async Task<PeopleResult> NameSuccessorAsync(SuccessorInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await Has(PlanningPermissions.SuccessionManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var readiness = Trimmed(input.Readiness);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.CriticalRoleId is null)
        {
            errors["criticalRoleId"] = ["errors.data.required"];
        }

        if (input.EmploymentId is null)
        {
            errors["employmentId"] = ["errors.data.required"];
        }

        if (input.ReviewedOn is null)
        {
            errors["reviewedOn"] = ["errors.data.required"];
        }

        if (readiness is null)
        {
            errors["readiness"] = ["errors.data.required"];
        }

        if ((input.Note?.Length ?? 0) > TalentRules.MaxText)
        {
            errors["note"] = [TalentRules.TextTooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await InTransactionAsync(async () =>
        {
            var role = await db.Set<CriticalRole>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == input.CriticalRoleId && r.IsActive, cancellationToken).ConfigureAwait(false);
            if (role is null || !await scope.AllowsActionAsync(role, CriticalRoleAccess.Scope, PlanningPermissions.SuccessionManage, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (!(await ReadinessAsync(cancellationToken).ConfigureAwait(false)).Contains(readiness!))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["readiness"] = [TalentRules.ReadinessUnknown] });
            }

            var person = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == input.EmploymentId && e.CompanyId == role.CompanyId && CurrentStatuses.Contains(e.Status), cancellationToken).ConfigureAwait(false);
            if (person is null)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = ["errors.data.not_found"] });
            }

            var now = clock.UtcNow;
            var existing = await db.Set<SuccessionCandidate>().FirstOrDefaultAsync(c => c.CriticalRoleId == role.Id && c.EmploymentId == person.Id && c.Status == "active", cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                // A re-rating of the same person is a change of the one active row (the change log keeps the earlier rating).
                existing.Readiness = readiness!;
                existing.Note = Trimmed(input.Note);
                existing.ReviewedOn = input.ReviewedOn!.Value;
                EmploymentApplier.Bump(existing, now, actor.UserId);
                return new PeopleResult(PeopleOutcome.Done, Body: new { successorId = existing.Id });
            }

            var row = new SuccessionCandidate
            {
                Id = Guid.CreateVersion7(now), CompanyId = role.CompanyId, CriticalRoleId = role.Id, EmploymentId = person.Id, Readiness = readiness!, Note = Trimmed(input.Note), ReviewedOn = input.ReviewedOn!.Value,
                Status = "active", CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
            };
            db.Add(row);
            return new PeopleResult(PeopleOutcome.Created, Body: new { successorId = row.Id });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> WithdrawSuccessorAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await Has(PlanningPermissions.SuccessionManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await InTransactionAsync(async () =>
        {
            var row = await db.Set<SuccessionCandidate>().FirstOrDefaultAsync(c => c.Id == id && c.Status == "active", cancellationToken).ConfigureAwait(false);
            if (row is null || !await scope.AllowsActionAsync(row, SuccessionCandidateAccess.Scope, PlanningPermissions.SuccessionManage, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            row.Status = "withdrawn";
            EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { successorId = id });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SuccessionAsync(CancellationToken cancellationToken)
    {
        if (!await Has(PlanningPermissions.SuccessionRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var roles = await (await scope.ApplyActionAsync(db.Set<CriticalRole>().AsNoTracking().Where(r => r.IsActive), CriticalRoleAccess.Scope, PlanningPermissions.SuccessionRead, Source, cancellationToken).ConfigureAwait(false))
            .OrderBy(r => r.Code).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        var roleIds = roles.Select(r => r.Id).ToList();
        var candidates = await (await scope.ApplyAsync(db.Set<SuccessionCandidate>().AsNoTracking().Where(c => c.Status == "active" && roleIds.Contains(c.CriticalRoleId)), SuccessionCandidateAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var readyByCompany = new Dictionary<Guid, HashSet<string>>();
        foreach (var company in roles.Select(r => r.CompanyId).Distinct())
        {
            readyByCompany[company] = await ReadyCodesAsync(company, cancellationToken).ConfigureAwait(false);
        }

        var positionIds = roles.Select(r => r.PositionId).ToList();
        var positions = await db.Set<Position>().AsNoTracking().Where(p => positionIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken).ConfigureAwait(false);
        var today = roles.Count == 0 ? DateOnly.FromDateTime(clock.UtcNow.UtcDateTime) : await applier.TodayAsync(roles[0].CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var holders = await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                             join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                             where a.PositionId != null && positionIds.Contains(a.PositionId.Value) && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today) && CurrentStatuses.Contains(e.Status)
                             select new { PositionId = a.PositionId!.Value, e.Id, e.Status }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = candidates.Select(c => c.EmploymentId).Concat(holders.Select(h => h.Id)).Distinct().ToList();
        var people = await (from e in db.Set<Employment>().AsNoTracking()
                            join p in db.Set<Domain.Generated.Person>().AsNoTracking() on e.PersonId equals p.Id
                            where ids.Contains(e.Id)
                            select new { e.Id, e.EmployeeNo, p.FirstName, p.LastName }).ToDictionaryAsync(x => x.Id, cancellationToken).ConfigureAwait(false);
        // R-3263 (gap B54): the customer's ratings with their labels come with the list, so naming a successor needs no right to read option lists. A rating switched off keeps its label for those who hold it.
        var ratings = await options.ItemsAsync(PlanningEvents.ReadinessList, false, cancellationToken).ConfigureAwait(false);
        string? NameOf(Guid i) => people.TryGetValue(i, out var p) ? string.Join(' ', new[] { p.FirstName, p.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))) : null;
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            asOf = today,
            readiness = ratings.Select(i => new { code = i.Code, label = i.Label, isActive = i.IsActive }).ToList(),
            items = roles.Select(r =>
            {
                var mine = candidates.Where(c => c.CriticalRoleId == r.Id).OrderBy(c => c.Readiness, StringComparer.Ordinal).ThenBy(c => c.Id).ToList();
                var held = holders.Where(h => h.PositionId == r.PositionId).ToList();
                var ready = mine.Count(c => readyByCompany[r.CompanyId].Contains(c.Readiness));
                return new
                {
                    id = r.Id, code = r.Code, positionId = r.PositionId, positionCode = positions.GetValueOrDefault(r.PositionId)?.PositionCode, positionTitle = positions.GetValueOrDefault(r.PositionId)?.Title, rationale = r.Rationale,
                    holders = held.Select(h => new { employmentId = h.Id, employeeNo = people.GetValueOrDefault(h.Id)?.EmployeeNo, name = NameOf(h.Id), onNotice = h.Status == "on_notice" }).ToList(),
                    successors = mine.Select(c => new { id = c.Id, employmentId = c.EmploymentId, employeeNo = people.GetValueOrDefault(c.EmploymentId)?.EmployeeNo, name = NameOf(c.EmploymentId), readiness = c.Readiness, ready = readyByCompany[r.CompanyId].Contains(c.Readiness), note = c.Note, reviewedOn = c.ReviewedOn }).ToList(),
                    vacancyRisk = TalentRules.VacancyRisk(ready, held.Any(h => h.Status == "on_notice"), held.Count == 0),
                };
            }).ToList(),
        });
    }
}
