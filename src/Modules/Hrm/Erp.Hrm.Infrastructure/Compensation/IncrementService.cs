using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Performance.Reviews;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// Increment cycles (slice S1.44a Build item 2; FR-HRM-CMP-02, PRF-09, GHR-06, FR-XM-32, CR-100 S1.44a detail e). HR opens a cycle with a budget, an eligibility rule (the S1.23 rule
/// language) and guidelines, and makes a proposal for everyone the rule picks who has pay in the cycle's basis component; the review outcome of S1.49 (when the cycle names a review
/// cycle) gives the rating and, from the guidelines, a suggested percentage: a suggestion only, never a pay change. A manager recommends an amount or a percentage, HR reviews and
/// sends it to the approval route (<c>hrm.increment_proposal</c>: the payroll manager), and a raise beyond the budget is refused unless a person other than the cycle's maker has
/// recorded an exception (Q1). The approved raises are applied in bulk only through <see cref="ICompensationService"/>: each is a new compensation revision with the same structure
/// and lines and the basis amount raised, held for a second person while <c>hrm.pay.change_approval</c> is on; a backdated date reaches S1.39a through the revision's event, and
/// no arrears are worked out here. Nobody recommends, reviews, approves or applies their own increment. Every amount is salary-class data: reads are access-logged.
/// </summary>
internal sealed class IncrementService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    EmploymentApplier applier,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    IReviewOutcomes outcomes,
    ICompensationService compensation,
    IWorkflowService workflow) : IIncrementService
{
    public const string BasisRequired = "errors.hrm.comp.basis_required";
    public const string BasisUnknown = "errors.hrm.comp.basis_unknown";
    public const string RuleInvalid = "errors.hrm.comp.rule_invalid";
    public const string ReviewCycleUnknown = "errors.hrm.comp.review_cycle_unknown";
    public const string NothingToApply = "errors.hrm.comp.nothing_to_apply";
    public const string ProposalsWaiting = "errors.hrm.comp.proposals_waiting";
    public const string NothingApproved = "errors.hrm.comp.nothing_approved";
    public const string CurrentChanged = "errors.hrm.comp.current_changed";
    public const string NoPay = "errors.hrm.comp.no_pay";
    public const string CurrencyDiffers = "errors.hrm.comp.currency_differs";
    public const string DecisionInvalid = "errors.hrm.comp.decision_invalid";
    public const string GradeUnknown = "errors.hrm.comp.grade_unknown";
    public const string NoSalaryAccess = "errors.hrm.comp.salary_class_required";
    public const string NameRequired = "errors.data.required";

    private static readonly string[] CurrentStatuses = ["active"];
    private static readonly string[] RecommendFields = ["proposed_amount", "proposed_percent"];
    private static readonly string[] AmountFields = ["current_amount", "proposed_amount", "proposed_percent", "compa_ratio", "suggested_percent"];

    private DbContextScopeSource Source => new(db);

    // ----- cycles -----

    public async Task<PeopleResult> ListCyclesAsync(Guid companyId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.CyclesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var probe = new IncrementCycle { CompanyId = companyId, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(probe, IncrementCycleAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var cycles = await db.Set<IncrementCycle>().AsNoTracking().Where(c => c.CompanyId == companyId).OrderByDescending(c => c.EffectiveDate).ThenBy(c => c.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<Dictionary<string, object?>>();
        foreach (var c in cycles)
        {
            rows.Add(await CycleBodyAsync(c, withBudget: true, cancellationToken).ConfigureAwait(false));
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId, cycles = rows, basisComponents = await BasisChoicesAsync(companyId, cancellationToken).ConfigureAwait(false), reviewCycles = await ReviewChoicesAsync(companyId, cancellationToken).ConfigureAwait(false) });
    }

    /// <summary>
    /// The pay components a cycle may raise, by code (S1.97, R-2944): for whoever may make or change a cycle of the company, who must name one and (HR) holds no right to the list of pay components. No
    /// amount and nothing of the component's rules; empty for everybody else.
    /// </summary>
    private async Task<List<BasisChoice>> BasisChoicesAsync(Guid companyId, CancellationToken ct) =>
        await MayMakeAsync(companyId, ct).ConfigureAwait(false)
            ? await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == companyId && c.IsActive && c.Kind == "earning").OrderBy(c => c.Code).Select(c => new BasisChoice(c.Id, c.Code)).ToListAsync(ct).ConfigureAwait(false)
            : [];

    private sealed record BasisChoice(Guid Id, string Code);

    private async Task<bool> MayMakeAsync(Guid companyId, CancellationToken ct)
    {
        var probe = new IncrementCycle { CompanyId = companyId, CurrencyCode = string.Empty };
        return await scope.AllowsAsync(probe, IncrementCycleAccess.Scope, "create", Source, ct).ConfigureAwait(false) || await scope.AllowsAsync(probe, IncrementCycleAccess.Scope, "update", Source, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The review cycles a round of raises may take its ratings from, by name, with the final ratings their form can give (G8, R-3318): for whoever may make or change a round of the company. A final rating is a whole point
    /// of the form's scale (<see cref="ReviewRules.FinalRating"/>), so a percentage typed for a word nobody can be given would never suggest anything. Nothing of a person or a review is in it.
    /// </summary>
    private async Task<List<ReviewChoice>> ReviewChoicesAsync(Guid companyId, CancellationToken ct)
    {
        if (!await MayMakeAsync(companyId, ct).ConfigureAwait(false))
        {
            return [];
        }

        var cycles = await db.Set<ReviewCycle>().AsNoTracking().Where(c => c.CompanyId == companyId && c.Status != "draft").OrderByDescending(c => c.PeriodEnd).ThenBy(c => c.Name)
            .Select(c => new { c.Id, c.Name, c.FormId }).Take(MaxReviewChoices).ToListAsync(ct).ConfigureAwait(false);
        var forms = cycles.Select(c => c.FormId).Distinct().ToList();
        var versions = await db.Set<FormVersion>().AsNoTracking().Where(v => forms.Contains(v.FormId) && v.Status != "draft").OrderByDescending(v => v.Version).ToListAsync(ct).ConfigureAwait(false);
        var ratings = versions.GroupBy(v => v.FormId).ToDictionary(g => g.Key, g => FormRules.ParseSchema(g.First().Schema.RootElement).Schema is { } schema ? ReviewRules.Ratings(ReviewRules.RatingScale(schema)) : []);
        return [.. cycles.Select(c => new ReviewChoice(c.Id, c.Name, ratings.GetValueOrDefault(c.FormId) ?? []))];
    }

    private const int MaxReviewChoices = 50;

    /// <summary>The rating in force of a review and the percentage the round's guidelines suggest for it (G34, B162): the one place that says what a raise starts from.</summary>
    internal static (string? Rating, decimal? Percent) Suggested(ReviewOutcome? review, JsonElement guidelines) =>
        (review?.RatingInForce, review is { Eligible: true, Suggestion: ReviewEvents.SuggestionIncrement } ? IncrementRules.SuggestedPercent(guidelines, review.RatingInForce) : null);

    private sealed record ReviewChoice(Guid Id, string Name, IReadOnlyList<string> Ratings);

    public async Task<PeopleResult> GetCycleAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.CyclesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<IncrementCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await scope.AllowsAsync(cycle, IncrementCycleAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return new PeopleResult(PeopleOutcome.Done, Body: await CycleBodyAsync(cycle, withBudget: true, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PeopleResult> CreateCycleAsync(IncrementCycleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.CyclesCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.CompanyId is null) { errors["companyId"] = [PersonService.Required]; }
        if (string.IsNullOrWhiteSpace(request.Name)) { errors["name"] = [NameRequired]; }
        if (request.EffectiveDate is null) { errors["effectiveDate"] = [PersonService.Required]; }
        if (request.EligibilityRule is null) { errors["eligibilityRule"] = [PersonService.Required]; }
        if (request.BasisComponentId is null) { errors["basisComponentId"] = [BasisRequired]; }
        if (request.BudgetAmount is < 0) { errors["budgetAmount"] = [IncrementRules.NegativeAmount]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var company = request.CompanyId!.Value;
        var probe = new IncrementCycle { CompanyId = company, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(probe, IncrementCycleAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        if (request.BudgetAmount is not null)
        {
            var map = await fields.ForAsync(IncrementCycleAccess.Fields, "create", company, cancellationToken).ConfigureAwait(false);
            if (!map.CanEdit("budget_amount"))
            {
                return new PeopleResult(PeopleOutcome.Invalid, FieldShaping.NotEditable, FieldErrors: new Dictionary<string, string[]> { ["budgetAmount"] = [FieldShaping.NotEditable] });
            }
        }

        var checkedFields = await CheckFieldsAsync(company, request, cancellationToken).ConfigureAwait(false);
        if (checkedFields.Errors.Count > 0)
        {
            return PeopleResult.Fields(checkedFields.Errors);
        }

        var currency = checkedFields.Currency!;
        var now = clock.UtcNow;
        var row = new IncrementCycle
        {
            Id = Guid.CreateVersion7(now), CompanyId = company, Name = request.Name!.Trim(), EffectiveDate = request.EffectiveDate!.Value,
            BudgetAmount = request.BudgetAmount is { } b ? IncrementRules.Money(b) : null, CurrencyCode = currency,
            EligibilityRule = JsonDocument.Parse(request.EligibilityRule!.Value.GetRawText()), Guidelines = JsonDocument.Parse(request.Guidelines?.GetRawText() ?? "{}"),
            ReviewCycleId = request.ReviewCycleId, BasisComponentId = request.BasisComponentId, Status = IncrementRules.CycleDraft,
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Set<IncrementCycle>().Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName ?? "errors.data.conflict");
        }

        return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, status = row.Status, effectiveDate = row.EffectiveDate });
    }

    public async Task<PeopleResult> UpdateCycleAsync(Guid cycleId, IncrementCycleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.CyclesUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<IncrementCycle>().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await scope.AllowsAsync(cycle, IncrementCycleAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (cycle.Status is not (IncrementRules.CycleDraft or IncrementRules.CycleOpen))
        {
            return PeopleResult.Conflict(IncrementRules.CycleState);
        }

        var draft = cycle.Status == IncrementRules.CycleDraft;
        if (!draft && (request.EffectiveDate is not null || request.EligibilityRule is not null || request.BasisComponentId is not null || request.CurrencyCode is not null || request.ReviewCycleId is not null))
        {
            return PeopleResult.Conflict(IncrementRules.CycleState); // once open the rule, date, basis and currency are what the proposals were made from
        }

        if (request.BudgetAmount is not null)
        {
            var map = await fields.ForAsync(IncrementCycleAccess.Fields, "update", cycle.CompanyId, cancellationToken).ConfigureAwait(false);
            if (!map.CanEdit("budget_amount"))
            {
                return new PeopleResult(PeopleOutcome.Invalid, FieldShaping.NotEditable, FieldErrors: new Dictionary<string, string[]> { ["budgetAmount"] = [FieldShaping.NotEditable] });
            }
        }

        var merged = new IncrementCycleRequest
        {
            CompanyId = cycle.CompanyId, Name = request.Name ?? cycle.Name, EffectiveDate = request.EffectiveDate ?? cycle.EffectiveDate, BudgetAmount = request.BudgetAmount ?? cycle.BudgetAmount,
            CurrencyCode = request.CurrencyCode ?? cycle.CurrencyCode, EligibilityRule = request.EligibilityRule ?? cycle.EligibilityRule.RootElement.Clone(),
            Guidelines = request.Guidelines ?? cycle.Guidelines.RootElement.Clone(), ReviewCycleId = request.ReviewCycleId ?? cycle.ReviewCycleId, BasisComponentId = request.BasisComponentId ?? cycle.BasisComponentId,
        };
        var checkedFields = await CheckFieldsAsync(cycle.CompanyId, merged, cancellationToken).ConfigureAwait(false);
        if (checkedFields.Errors.Count > 0 || merged.BudgetAmount is < 0)
        {
            return PeopleResult.Fields(checkedFields.Errors.Count > 0 ? checkedFields.Errors : new Dictionary<string, string[]> { ["budgetAmount"] = [IncrementRules.NegativeAmount] });
        }

        cycle.Name = merged.Name!.Trim();
        cycle.EffectiveDate = merged.EffectiveDate!.Value;
        cycle.BudgetAmount = merged.BudgetAmount is { } b ? IncrementRules.Money(b) : null;
        cycle.CurrencyCode = checkedFields.Currency!;
        cycle.EligibilityRule = JsonDocument.Parse(merged.EligibilityRule!.Value.GetRawText());
        cycle.Guidelines = JsonDocument.Parse(merged.Guidelines?.GetRawText() ?? "{}");
        cycle.ReviewCycleId = merged.ReviewCycleId;
        cycle.BasisComponentId = merged.BasisComponentId;
        EmploymentApplier.Bump(cycle, clock.UtcNow, actor.UserId);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName ?? "errors.data.conflict");
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { id = cycle.Id, status = cycle.Status });
    }

    public async Task<PeopleResult> MoveCycleAsync(Guid cycleId, string action, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.CyclesUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<IncrementCycle>().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await scope.AllowsAsync(cycle, IncrementCycleAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var next = IncrementRules.Move(cycle.Status, action);
        if (next is null)
        {
            return PeopleResult.Conflict(IncrementRules.CycleState);
        }

        if (action == "open" && cycle.BasisComponentId is null)
        {
            return PeopleResult.Conflict(BasisRequired);
        }

        if (action == "finalize")
        {
            var statuses = await db.Set<IncrementProposal>().AsNoTracking().Where(p => p.CycleId == cycleId).Select(p => p.Status).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (statuses.Contains(IncrementRules.HrReviewed))
            {
                return PeopleResult.Conflict(ProposalsWaiting);
            }

            if (!statuses.Contains(IncrementRules.Approved))
            {
                return PeopleResult.Conflict(NothingApproved);
            }
        }

        cycle.Status = next;
        EmploymentApplier.Bump(cycle, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = cycle.Id, status = cycle.Status });
    }

    public async Task<PeopleResult> ExceptionAsync(Guid cycleId, BudgetOverrun request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.CyclesException, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<IncrementCycle>().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await scope.AllowsAsync(cycle, IncrementCycleAccess.Scope, "exception", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [PersonService.Required] });
        }

        // Nobody approves their own request (FR-XM-32): the person who made the cycle cannot approve spending beyond its budget.
        if (await OwnEmployment.SameAsync(db, cycle.CreatedBy, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(IncrementRules.ExceptionByMaker);
        }

        if (cycle.Status is IncrementRules.CycleApplied or IncrementRules.CycleClosed)
        {
            return PeopleResult.Conflict(IncrementRules.CycleState);
        }

        var now = clock.UtcNow;
        cycle.ExceptionReason = request.Reason.Trim();
        cycle.ExceptionApprovedBy = actor.UserId;
        cycle.ExceptionApprovedAt = now;
        EmploymentApplier.Bump(cycle, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = cycle.Id, exceptionApprovedAt = now });
    }

    // ----- proposals -----

    public async Task<PeopleResult> GenerateAsync(Guid cycleId, bool preview, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.CyclesUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<IncrementCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await scope.AllowsAsync(cycle, IncrementCycleAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (cycle.Status is not (IncrementRules.CycleDraft or IncrementRules.CycleOpen))
        {
            return PeopleResult.Conflict(IncrementRules.CycleNotOpen);
        }

        if (cycle.BasisComponentId is not { } basis)
        {
            return PeopleResult.Conflict(BasisRequired);
        }

        var map = await fields.ForAsync(IncrementProposalAccess.Fields, "update", cycle.CompanyId, cancellationToken).ConfigureAwait(false);
        if (AmountFields.Where(f => f is "current_amount" or "proposed_amount" or "compa_ratio").Any(f => !map.CanEdit(f)))
        {
            return PeopleResult.Forbidden(NoSalaryAccess);
        }

        var (rule, problem) = PolicyRules.Parse(cycle.EligibilityRule.RootElement, PolicyRules.Attributes);
        if (rule is null)
        {
            return PeopleResult.Conflict(problem ?? RuleInvalid);
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(cycle.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var asOf = cycle.EffectiveDate < today ? cycle.EffectiveDate : today;
        var everyone = await PolicyAttributeReader.CompanyAsync(db, cycle.CompanyId, CurrentStatuses, today, cancellationToken).ConfigureAwait(false);
        var roots = PolicyRules.SubtreeRoots(rule).Distinct().ToList();
        var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : await org.SubtreesAsync(roots, today, cancellationToken).ConfigureAwait(false);
        var eligible = everyone.Where(x => PolicyRules.Evaluate(rule, x.Attributes, subtrees).Met).Select(x => x.Employment).ToList();
        var existing = (await db.Set<IncrementProposal>().AsNoTracking().Where(p => p.CycleId == cycleId).Select(p => p.EmploymentId).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var fresh = eligible.Where(e => !existing.Contains(e.Id)).OrderBy(e => e.EmployeeNo, StringComparer.Ordinal).ToList();
        var ids = fresh.Select(e => e.Id).ToList();

        // Pay in force on the day the cycle raises from (or today when that is still ahead): one fixed amount of the basis component.
        var pay = await (from c in db.Set<CompensationAssignment>().AsNoTracking()
                         join l in db.Set<CompensationLine>().AsNoTracking() on c.Id equals l.AssignmentId
                         where ids.Contains(c.EmploymentId) && c.ValidFrom <= asOf && (c.ValidTo == null || c.ValidTo > asOf) && l.ComponentId == basis && l.Amount != null
                         select new { c.EmploymentId, c.CurrencyCode, Amount = l.Amount!.Value }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var grades = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => ids.Contains(a.EmploymentId) && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today)).Select(a => new { a.EmploymentId, a.GradeId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var bands = await db.Set<SalaryBand>().AsNoTracking().Where(b => b.CompanyId == cycle.CompanyId && b.ValidFrom <= asOf && (b.ValidTo == null || b.ValidTo > asOf)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var reviews = cycle.ReviewCycleId is { } reviewCycle
            ? (await outcomes.ForCycleAsync(reviewCycle, cancellationToken).ConfigureAwait(false)).GroupBy(o => o.EmploymentId).ToDictionary(g => g.Key, g => g.OrderByDescending(o => o.SignedOffAt).First())
            : [];

        var skipped = new List<object>();
        var made = new List<IncrementProposal>();
        foreach (var e in fresh)
        {
            var line = pay.FirstOrDefault(p => p.EmploymentId == e.Id);
            if (line is null)
            {
                skipped.Add(new { employmentId = e.Id, employeeNo = e.EmployeeNo, reason = NoPay });
                continue;
            }

            if (!string.Equals(line.CurrencyCode, cycle.CurrencyCode, StringComparison.Ordinal))
            {
                skipped.Add(new { employmentId = e.Id, employeeNo = e.EmployeeNo, reason = CurrencyDiffers });
                continue;
            }

            var current = IncrementRules.Money(line.Amount);
            var gradeId = grades.FirstOrDefault(g => g.EmploymentId == e.Id)?.GradeId;
            var band = gradeId is null ? null : bands.FirstOrDefault(b => b.GradeId == gradeId && b.CurrencyCode == line.CurrencyCode);
            var review = reviews.GetValueOrDefault(e.Id);
            var (rating, suggestion) = Suggested(review, cycle.Guidelines.RootElement);
            made.Add(new IncrementProposal
            {
                Id = Guid.CreateVersion7(now), CompanyId = cycle.CompanyId, CycleId = cycleId, EmploymentId = e.Id, CurrentAmount = current, ProposedAmount = current,
                Rating = rating, CompaRatio = band is null ? null : BandRules.CompaRatio(current, band.Midpoint), SuggestedPercent = suggestion, Status = IncrementRules.Proposed,
                CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
            });
        }

        // A review signed off after its proposal was made (R-3882): adding people again takes its rating, by the right of whoever does it now, while nobody has recommended the raise.
        var rated = 0;
        var without = reviews.Count == 0 ? [] : await db.Set<IncrementProposal>().Where(p => p.CycleId == cycleId && p.Status == IncrementRules.Proposed && p.Rating == null && reviews.Keys.Contains(p.EmploymentId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var p in without)
        {
            var (rating, suggestion) = Suggested(reviews[p.EmploymentId], cycle.Guidelines.RootElement);
            if (rating is null)
            {
                continue;
            }

            rated++;
            if (!preview)
            {
                (p.Rating, p.SuggestedPercent) = (rating, suggestion);
                EmploymentApplier.Bump(p, now, actor.UserId);
            }
        }

        if (!preview && made.Count + rated > 0)
        {
            db.Set<IncrementProposal>().AddRange(made);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!preview && made.Count > 0)
        {
            await accessLog.RecordAsync("hrm.increment_proposals", cycle.CompanyId, ["current_amount", "proposed_amount"], "view", made.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(preview ? PeopleOutcome.Done : PeopleOutcome.Created, Body: new
        {
            cycleId, preview, eligible = eligible.Count, added = made.Count, alreadyIn = eligible.Count(e => existing.Contains(e.Id)), rated, skipped,
            people = made.Take(200).Select(p => new { employmentId = p.EmploymentId, employeeNo = fresh.First(e => e.Id == p.EmploymentId).EmployeeNo }).ToList(),
        });
    }

    public async Task<PeopleResult> ProposalsAsync(Guid cycleId, string? status, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ProposalsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<IncrementCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await scope.AllowsActionAsync(cycle, IncrementCycleAccess.Scope, CompensationPermissions.ProposalsRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var query = db.Set<IncrementProposal>().AsNoTracking().Where(p => p.CycleId == cycleId);
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(p => p.Status == status);
        }

        query = await scope.ApplyAsync(query, IncrementProposalAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderBy(p => p.EmploymentId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plan = await fields.PlanAsync(IncrementProposalAccess.Fields, IncrementProposalAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync(rows, Source, cancellationToken).ConfigureAwait(false);
        var people = await (from e in db.Set<Employment>().AsNoTracking()
                            join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                            where rows.Select(r => r.EmploymentId).Contains(e.Id)
                            select new { e.Id, e.EmployeeNo, Person = p }).ToListAsync(cancellationToken).ConfigureAwait(false);
        // A calibration decided after somebody recommended the raise does not change what they decided on; the list says so (G34, B162). A proposal that was made without a rating shows none (R-3882).
        var shownRatings = rows.Where((r, i) => r.Rating is not null && r.Status is not (IncrementRules.Applied or IncrementRules.Rejected) && access[i].Of("rating") >= FieldAccessLevel.ReadOnly).Select(r => r.EmploymentId).ToList();
        Dictionary<Guid, string> now = [];
        if (cycle.ReviewCycleId is { } reviewCycle && shownRatings.Count > 0)
        {
            var reviewed = db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == reviewCycle && shownRatings.Contains(p.EmploymentId));
            var byParticipant = await RatingsInForce.OfAsync(db, reviewed, cancellationToken).ConfigureAwait(false);
            now = (await reviewed.Select(p => new { p.Id, p.EmploymentId }).ToListAsync(cancellationToken).ConfigureAwait(false)).Where(p => byParticipant.ContainsKey(p.Id)).ToDictionary(p => p.EmploymentId, p => byParticipant[p.Id]);
        }

        var list = new List<Dictionary<string, object?>>();
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var who = people.FirstOrDefault(x => x.Id == r.EmploymentId);
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = r.Id, ["cycleId"] = r.CycleId, ["employmentId"] = r.EmploymentId, ["employeeNo"] = who?.EmployeeNo, ["name"] = who is null ? null : PersonService.DisplayName(who.Person),
                ["status"] = r.Status, ["promotionGradeId"] = r.PromotionGradeId, ["notes"] = r.Notes, ["recommendedBy"] = r.RecommendedBy, ["hrReviewedBy"] = r.HrReviewedBy,
                ["hrReviewedAt"] = r.HrReviewedAt, ["appliedAssignmentId"] = r.AppliedAssignmentId, ["appliedAt"] = r.AppliedAt, ["rowVersion"] = r.RowVersion,
            };
            row["rating"] = access[i].Of("rating") >= FieldAccessLevel.ReadOnly ? r.Rating : null; // a copy of the rating in force when the proposal was made (S1.84a, R-2281; G34): masking would give it away
            row["ratingInForce"] = now.TryGetValue(r.EmploymentId, out var other) && other != r.Rating ? other : null;
            if (access[i].Shows("current_amount")) { row["currentAmount"] = r.CurrentAmount; }
            if (access[i].Shows("proposed_amount")) { row["proposedAmount"] = r.ProposedAmount; row["raise"] = IncrementRules.Raise(r.CurrentAmount, r.ProposedAmount); }
            if (access[i].Shows("proposed_percent")) { row["proposedPercent"] = r.ProposedPercent; }
            if (access[i].Shows("compa_ratio")) { row["compaRatio"] = r.CompaRatio; }
            if (access[i].Shows("suggested_percent")) { row["suggestedPercent"] = r.SuggestedPercent; }
            list.Add(row);
        }

        if (list.Count > 0)
        {
            await accessLog.RecordAsync("hrm.increment_proposals", cycle.CompanyId, AmountFields, "view", list.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { cycleId, status = cycle.Status, proposals = list });
    }

    public async Task<PeopleResult> RecommendAsync(Guid proposalId, IncrementRecommendation request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ProposalsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var proposal = await db.Set<IncrementProposal>().FirstOrDefaultAsync(p => p.Id == proposalId, cancellationToken).ConfigureAwait(false);
        if (proposal is null || !await scope.AllowsAsync(proposal, IncrementProposalAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var cycle = await db.Set<IncrementCycle>().AsNoTracking().FirstAsync(c => c.Id == proposal.CycleId, cancellationToken).ConfigureAwait(false);
        if (cycle.Status != IncrementRules.CycleOpen || proposal.Status is not (IncrementRules.Proposed or IncrementRules.Recommended))
        {
            return PeopleResult.Conflict(cycle.Status != IncrementRules.CycleOpen ? IncrementRules.CycleNotOpen : IncrementRules.ProposalState);
        }

        if (await IsOwnAsync(proposal.EmploymentId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(IncrementRules.OwnIncrement);
        }

        var map = await fields.ForAsync(IncrementProposalAccess.Fields, "update", proposal.CompanyId, cancellationToken).ConfigureAwait(false);
        if (RecommendFields.Where(f => !map.CanEdit(f)).ToList() is { Count: > 0 } denied)
        {
            return new PeopleResult(PeopleOutcome.Invalid, FieldShaping.NotEditable, FieldErrors: denied.ToDictionary(f => f, _ => new[] { FieldShaping.NotEditable }, StringComparer.Ordinal));
        }

        var (amount, percent, error) = IncrementRules.Resolve(proposal.CurrentAmount, request.ProposedAmount, request.ProposedPercent);
        if (error is not null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { [request.ProposedAmount is null ? "proposedPercent" : "proposedAmount"] = [error] });
        }

        if (request.PromotionGradeId is { } grade && !await db.Set<Grade>().AsNoTracking().AnyAsync(g => g.Id == grade && g.CompanyId == proposal.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["promotionGradeId"] = [GradeUnknown] });
        }

        proposal.ProposedAmount = amount!.Value;
        proposal.ProposedPercent = percent;
        proposal.PromotionGradeId = request.PromotionGradeId;
        proposal.Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        proposal.RecommendedBy = actor.UserId;
        proposal.Status = IncrementRules.Recommended;
        EmploymentApplier.Bump(proposal, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = proposal.Id, status = proposal.Status, proposedAmount = proposal.ProposedAmount, proposedPercent = proposal.ProposedPercent });
    }

    public async Task<PeopleResult> ReviewAsync(Guid proposalId, IncrementReview request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ProposalsReview, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var decision = request.Decision?.Trim().ToLowerInvariant();
        if (decision is not ("send" or "return"))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["decision"] = [DecisionInvalid] });
        }

        var proposal = await db.Set<IncrementProposal>().FirstOrDefaultAsync(p => p.Id == proposalId, cancellationToken).ConfigureAwait(false);
        if (proposal is null || !await scope.AllowsAsync(proposal, IncrementProposalAccess.Scope, "review", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var cycle = await db.Set<IncrementCycle>().AsNoTracking().FirstAsync(c => c.Id == proposal.CycleId, cancellationToken).ConfigureAwait(false);
        if (cycle.Status is not (IncrementRules.CycleOpen or IncrementRules.CycleInReview))
        {
            return PeopleResult.Conflict(IncrementRules.CycleNotOpen);
        }

        if (proposal.Status != IncrementRules.Recommended)
        {
            return PeopleResult.Conflict(IncrementRules.ProposalState);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == proposal.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (await OwnEmployment.IsAsync(db, employment, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(IncrementRules.OwnIncrement);
        }

        var now = clock.UtcNow;
        if (decision == "return")
        {
            proposal.Status = IncrementRules.Proposed;
            proposal.HrReviewedBy = actor.UserId;
            proposal.HrReviewedAt = now;
            if (!string.IsNullOrWhiteSpace(request.Notes)) { proposal.Notes = request.Notes.Trim(); }
            EmploymentApplier.Bump(proposal, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = proposal.Id, status = proposal.Status });
        }

        if (request.ProposedAmount is not null || request.ProposedPercent is not null)
        {
            var map = await fields.ForAsync(IncrementProposalAccess.Fields, "update", proposal.CompanyId, cancellationToken).ConfigureAwait(false);
            if (!map.CanEdit("proposed_amount") || !map.CanEdit("proposed_percent"))
            {
                return new PeopleResult(PeopleOutcome.Invalid, FieldShaping.NotEditable);
            }

            var (amount, percent, error) = IncrementRules.Resolve(proposal.CurrentAmount, request.ProposedAmount, request.ProposedPercent);
            if (error is not null)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { [request.ProposedAmount is null ? "proposedPercent" : "proposedAmount"] = [error] });
            }

            proposal.ProposedAmount = amount!.Value;
            proposal.ProposedPercent = percent;
        }

        // Q1: beyond the budget needs a recorded exception. The raises already approved or applied, and those on their way to approval, count.
        var raises = await db.Set<IncrementProposal>().AsNoTracking().Where(p => p.CycleId == cycle.Id && p.Id != proposal.Id).Select(p => new { p.Status, p.CurrentAmount, p.ProposedAmount }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var position = IncrementRules.Position(cycle.BudgetAmount, raises.Select(r => (r.Status, IncrementRules.Raise(r.CurrentAmount, r.ProposedAmount))));
        var thisRaise = IncrementRules.Raise(proposal.CurrentAmount, proposal.ProposedAmount);
        var over = IncrementRules.ExceedsBudget(cycle.BudgetAmount, position.Committed + position.InApproval, thisRaise);
        if (over && cycle.ExceptionApprovedAt is null)
        {
            return PeopleResult.Conflict(IncrementRules.OverBudget, new Dictionary<string, object?> { ["budget"] = cycle.BudgetAmount, ["committed"] = position.Committed + position.InApproval, ["raise"] = thisRaise });
        }

        proposal.Status = IncrementRules.HrReviewed;
        proposal.HrReviewedBy = actor.UserId;
        proposal.HrReviewedAt = now;
        if (!string.IsNullOrWhiteSpace(request.Notes)) { proposal.Notes = request.Notes.Trim(); }
        EmploymentApplier.Bump(proposal, now, actor.UserId);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = JsonSerializer.SerializeToElement(proposal.CompanyId.ToString()),
            ["employment"] = JsonSerializer.SerializeToElement(employment.Id.ToString()),
            ["employee_no"] = JsonSerializer.SerializeToElement(employment.EmployeeNo),
            ["cycle"] = JsonSerializer.SerializeToElement(cycle.Name),
            ["over_budget"] = JsonSerializer.SerializeToElement(over),
            ["reviewer"] = JsonSerializer.SerializeToElement(actor.UserId.ToString()),
        };
        var subjects = await OwnEmployment.UsersAsync(db, employment, cancellationToken).ConfigureAwait(false); // whose manager is meant stands first (R-3953)
        subjects.Add(actor.UserId);
        if (employment.UserRef is { } employee) { values["employee"] = JsonSerializer.SerializeToElement(employee.ToString()); }
        if (proposal.RecommendedBy is { } recommender) { values["recommender"] = JsonSerializer.SerializeToElement(recommender.ToString()); subjects.Add(recommender); }
        var started = await workflow.StartAsync(new WorkflowStartRequest(IncrementEvents.DocumentType, proposal.Id, proposal.CompanyId, subjects, values), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { id = proposal.Id, status = proposal.Status, instanceId = started.InstanceId, overBudget = over });
    }

    // ----- bulk application -----

    public async Task<PeopleResult> ApplyAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.CyclesApply, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<IncrementCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await scope.AllowsAsync(cycle, IncrementCycleAccess.Scope, "apply", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (cycle.Status != IncrementRules.CycleApproved || cycle.BasisComponentId is not { } basis)
        {
            return PeopleResult.Conflict(IncrementRules.CycleState);
        }

        var approved = await db.Set<IncrementProposal>().AsNoTracking().Where(p => p.CycleId == cycleId && p.Status == IncrementRules.Approved).OrderBy(p => p.EmploymentId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (approved.Count == 0)
        {
            return PeopleResult.Conflict(NothingToApply);
        }

        var results = new List<object>();
        int applied = 0, pending = 0, failed = 0;
        foreach (var p in approved)
        {
            var (outcome, error, requestId) = await ApplyOneAsync(cycle, basis, p, cancellationToken).ConfigureAwait(false);
            switch (outcome)
            {
                case "applied": applied++; break;
                case "pending": pending++; break;
                default: failed++; break;
            }

            results.Add(new { proposalId = p.Id, employmentId = p.EmploymentId, outcome, error, requestId });
        }

        db.ChangeTracker.Clear();
        var after = await db.Set<IncrementCycle>().AsNoTracking().Where(c => c.Id == cycleId).Select(c => c.Status).FirstAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { cycleId, status = after, applied, pending, failed, results });
    }

    private async Task<(string Outcome, string? Error, Guid? RequestId)> ApplyOneAsync(IncrementCycle cycle, Guid basis, IncrementProposal proposal, CancellationToken ct)
    {
        var open = await db.Set<CompensationAssignment>().AsNoTracking().Where(a => a.EmploymentId == proposal.EmploymentId && a.ValidTo == null).OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (open is null)
        {
            return ("failed", NoPay, null);
        }

        var lines = await db.Set<CompensationLine>().AsNoTracking().Where(l => l.AssignmentId == open.Id).ToListAsync(ct).ConfigureAwait(false);
        var basisLine = lines.FirstOrDefault(l => l.ComponentId == basis);
        if (basisLine?.Amount is not { } now || IncrementRules.Money(now) != proposal.CurrentAmount)
        {
            return ("failed", CurrentChanged, null); // the pay changed since the proposal was made: it is not applied blindly
        }

        var request = new CompensationRequest
        {
            StructureId = open.StructureId,
            ValidFrom = cycle.EffectiveDate,
            ReasonCode = IncrementEvents.ReasonCode,
            Notes = Truncate("Increment cycle " + cycle.Name, Payroll.CompensationPlanner.NotesLength),
            Reason = Truncate("Increment cycle " + cycle.Name, 500),
            IncrementProposalId = proposal.Id,
            Lines = [.. lines.Select(l => new CompensationLineInput
            {
                ComponentId = l.ComponentId,
                Amount = l.ComponentId == basis ? proposal.ProposedAmount : l.Amount,
                Percent = l.Percent,
                Units = l.Units,
            })],
        };
        var result = await compensation.AssignAsync(proposal.EmploymentId, request, ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        return result.Outcome switch
        {
            PeopleOutcome.Created => ("applied", null, null),
            PeopleOutcome.Pending => ("pending", null, RequestIdOf(result.Body)),
            _ => ("failed", result.FieldErrors?.Values.FirstOrDefault()?.FirstOrDefault() ?? result.Error, null),
        };
    }

    // ----- helpers -----

    private Task<bool> IsOwnAsync(Guid employmentId, CancellationToken ct) => OwnEmployment.IsAsync(db, employmentId, actor.UserId, ct);

    private async Task<(Dictionary<string, string[]> Errors, string? Currency)> CheckFieldsAsync(Guid company, IncrementCycleRequest r, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(r.Name)) { errors["name"] = [NameRequired]; }
        var (rule, problem) = PolicyRules.Parse(r.EligibilityRule!.Value, PolicyRules.Attributes);
        if (rule is null) { errors["eligibilityRule"] = [problem ?? RuleInvalid]; }
        if (r.Guidelines is { } g && IncrementRules.CheckGuidelines(g) is { } bad) { errors["guidelines"] = [bad]; }
        if (r.BasisComponentId is not { } basis || !await db.Set<PayComponent>().AsNoTracking().AnyAsync(c => c.Id == basis && c.CompanyId == company, ct).ConfigureAwait(false))
        {
            errors["basisComponentId"] = [BasisUnknown];
        }

        if (r.ReviewCycleId is { } review && !await db.Set<ReviewCycle>().AsNoTracking().AnyAsync(c => c.Id == review && c.CompanyId == company, ct).ConfigureAwait(false))
        {
            errors["reviewCycleId"] = [ReviewCycleUnknown];
        }

        var companyCurrency = (await db.Database.SqlQuery<string>($"select base_currency_code::text as \"Value\" from org.companies where id = {company}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault();
        var currency = string.IsNullOrWhiteSpace(r.CurrencyCode) ? companyCurrency : r.CurrencyCode.Trim().ToUpperInvariant();
        if (currency is null || (await db.Database.SqlQuery<int>($"select count(*)::int as \"Value\" from ref.currencies where code = {currency}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault() == 0)
        {
            errors["currencyCode"] = [BandService.CurrencyUnknown];
        }

        return (errors, currency);
    }

    private async Task<Dictionary<string, object?>> CycleBodyAsync(IncrementCycle c, bool withBudget, CancellationToken ct)
    {
        var raises = await db.Set<IncrementProposal>().AsNoTracking().Where(p => p.CycleId == c.Id).Select(p => new { p.Status, p.CurrentAmount, p.ProposedAmount }).ToListAsync(ct).ConfigureAwait(false);
        // A line manager opens the round for the direct team (G1 line A30): the numbers of proposals are those of the people in reach, and why more than the budget was allowed goes with the budget.
        var reached = await scope.ApplyAsync(db.Set<IncrementProposal>().AsNoTracking().Where(p => p.CycleId == c.Id), IncrementProposalAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var counts = await reached.GroupBy(p => p.Status).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, StringComparer.Ordinal, ct).ConfigureAwait(false);
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = c.Id, ["companyId"] = c.CompanyId, ["name"] = c.Name, ["effectiveDate"] = c.EffectiveDate, ["status"] = c.Status, ["currencyCode"] = c.CurrencyCode,
            ["eligibilityRule"] = c.EligibilityRule.RootElement.Clone(), ["guidelines"] = c.Guidelines.RootElement.Clone(), ["reviewCycleId"] = c.ReviewCycleId, ["basisComponentId"] = c.BasisComponentId,
            ["exceptionApproved"] = c.ExceptionApprovedAt is not null, ["exceptionReason"] = null, ["exceptionApprovedAt"] = c.ExceptionApprovedAt, ["rowVersion"] = c.RowVersion, ["proposalCounts"] = counts,
        };
        if (withBudget)
        {
            var plan = await fields.PlanAsync(IncrementCycleAccess.Fields, IncrementCycleAccess.Scope, "read", Source, ct).ConfigureAwait(false);
            var access = (await plan.ResolveAsync([c], Source, ct).ConfigureAwait(false))[0];
            if (access.Shows("budget_amount"))
            {
                var position = IncrementRules.Position(c.BudgetAmount, raises.Select(r => (r.Status, IncrementRules.Raise(r.CurrentAmount, r.ProposedAmount))));
                body["exceptionReason"] = c.ExceptionReason;
                body["budget"] = new { amount = position.Budget, committed = position.Committed, inApproval = position.InApproval, recommended = position.Recommended, left = position.Left, over = position.Over };
                await accessLog.RecordAsync("hrm.increment_cycles", c.CompanyId, ["budget_amount"], "view", 1, ct).ConfigureAwait(false);
            }
        }

        return body;
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

    private static Guid? RequestIdOf(object? body)
    {
        if (body is null) { return null; }
        var json = JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web);
        return json.TryGetProperty("requestId", out var id) && id.TryGetGuid(out var g) ? g : null;
    }
}
