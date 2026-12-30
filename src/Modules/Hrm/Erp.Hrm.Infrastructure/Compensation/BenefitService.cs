using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// Medical and insurance benefits (slice S1.44a Build item 3; FR-HRM-CMP-05, GHR-06, FR-XM-32, CR-100 S1.44a detail f). HR makes plans (kind, provider, the S1.23 eligibility rule,
/// coverage as the customer's data, the pay components of the premiums), enrols employees from a date with the dependants covered (the S1.20 family records, Q4) and the premiums
/// per pay period, and a claim goes from submitted to approved or rejected and then paid. The premium is taken from pay only by the payroll input provider (<see cref="BenefitPremiumInputProvider"/>),
/// never around the engine. Premiums and claim amounts are salary-class fields (reads are access-logged); a claim is read only through the data scope of its employee, so nobody
/// sees another person's claims without the permission and the scope; the dependants' names need the right to read family records. Nobody decides or pays their own claim, nor
/// one they submitted themselves (FR-XM-32). The generated writes of the three tables are closed. No premium, limit or insurance rule is coded or shipped (AS-4).
/// </summary>
internal sealed class BenefitService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ICallerAccess caller,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    IRecordFiles files) : IBenefitService
{
    public const string PlanUnknown = "errors.hrm.benefit.plan_unknown";
    public const string PlanInactive = "errors.hrm.benefit.plan_inactive";
    public const string EmploymentUnknown = "errors.hrm.benefit.employment_unknown";
    public const string ComponentUnknown = "errors.hrm.benefit.component_unknown";
    public const string RuleInvalid = "errors.hrm.benefit.rule_invalid";
    public const string NotEligible = "errors.hrm.benefit.not_eligible";
    public const string RelationNotDependant = "errors.hrm.benefit.relation_not_dependant";
    public const string PremiumComponentMissing = "errors.hrm.benefit.premium_component_missing";
    public const string EnrollmentOverlap = "errors.hrm.benefit.enrollment_overlap";
    public const string EnrollmentUnknown = "errors.hrm.benefit.enrollment_unknown";
    public const string DateOrder = "errors.hrm.benefit.date_order";
    public const string NotInForce = "errors.hrm.benefit.not_in_force";
    public const string PatientNotCovered = "errors.hrm.benefit.patient_not_covered";
    public const string ClaimNotWaiting = "errors.hrm.benefit.claim_not_waiting";
    public const string ClaimNotApproved = "errors.hrm.benefit.claim_not_approved";
    public const string SelfDecision = "errors.hrm.benefit.own_claim";
    public const string NoSalaryAccess = "errors.hrm.comp.salary_class_required";
    public const string OwnEnrollment = "errors.hrm.benefit.own_enrollment";

    private static readonly string[] PremiumFields = ["employee_premium", "employer_premium"];
    private static readonly string[] ClaimFields = ["amount_claimed", "amount_approved"];
    private static readonly string[] CurrentStatuses = ["active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    // ----- plans -----

    public async Task<PeopleResult> PlansAsync(Guid companyId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.PlansRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var probe = new BenefitPlan { CompanyId = companyId, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(probe, BenefitPlanAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var rows = await db.Set<BenefitPlan>().AsNoTracking().Where(p => p.CompanyId == companyId && !p.IsDeleted).OrderBy(p => p.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plans = rows.Select(p => (object)new
        {
            id = p.Id, code = p.Code, name = PolicyAttributeReader.Names(p.NameI18n), kind = p.Kind, provider = p.Provider, eligibilityRule = p.EligibilityRule.RootElement.Clone(),
            coverage = p.Coverage.RootElement.Clone(), employeePremiumComponentId = p.EmployeePremiumComponentId, employerPremiumComponentId = p.EmployerPremiumComponentId,
            currencyCode = p.CurrencyCode, isActive = p.IsActive, rowVersion = p.RowVersion,
        }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId, plans });
    }

    public async Task<PeopleResult> CreatePlanAsync(BenefitPlanRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.PlansCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.CompanyId is null) { errors["companyId"] = [PersonService.Required]; }
        if (string.IsNullOrWhiteSpace(request.Code)) { errors["code"] = [PersonService.Required]; }
        if (request.Kind is null) { errors["kind"] = [PersonService.Required]; }
        else if (!BenefitRules.Kinds.Contains(request.Kind)) { errors["kind"] = [BenefitRules.KindUnknown]; }
        if (request.Name is null || !request.Name.Values.Any(v => !string.IsNullOrWhiteSpace(v))) { errors["name"] = [PersonService.Required]; }
        if (request.EligibilityRule is null) { errors["eligibilityRule"] = [PersonService.Required]; }
        if (request.Coverage is null) { errors["coverage"] = [PersonService.Required]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var company = request.CompanyId!.Value;
        var probe = new BenefitPlan { CompanyId = company, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(probe, BenefitPlanAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var companyCurrency = (await db.Database.SqlQuery<string>($"select base_currency_code::text as \"Value\" from org.companies where id = {company}").ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        if (companyCurrency is null)
        {
            return PeopleResult.NotFound;
        }

        var currency = string.IsNullOrWhiteSpace(request.CurrencyCode) ? companyCurrency : request.CurrencyCode.Trim().ToUpperInvariant();
        if ((await db.Database.SqlQuery<int>($"select count(*)::int as \"Value\" from ref.currencies where code = {currency}").ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault() == 0)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["currencyCode"] = [BandService.CurrencyUnknown] });
        }

        var check = await CheckPlanAsync(company, request, cancellationToken).ConfigureAwait(false);
        if (check.Count > 0)
        {
            return PeopleResult.Fields(check);
        }

        var now = clock.UtcNow;
        var row = new BenefitPlan
        {
            Id = Guid.CreateVersion7(now), CompanyId = company, Code = request.Code!.Trim(), NameI18n = NameOf(request.Name!), Kind = request.Kind!, Provider = request.Provider?.Trim(),
            EligibilityRule = JsonDocument.Parse(request.EligibilityRule!.Value.GetRawText()), Coverage = JsonDocument.Parse(request.Coverage!.Value.GetRawText()),
            EmployeePremiumComponentId = request.EmployeePremiumComponentId, EmployerPremiumComponentId = request.EmployerPremiumComponentId, CurrencyCode = currency,
            IsActive = request.IsActive ?? true, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        try
        {
            db.Set<BenefitPlan>().Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName ?? "errors.data.conflict");
        }

        return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, code = row.Code });
    }

    public async Task<PeopleResult> UpdatePlanAsync(Guid id, BenefitPlanRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.PlansUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var plan = await db.Set<BenefitPlan>().FirstOrDefaultAsync(p => p.Id == id && !p.IsDeleted, cancellationToken).ConfigureAwait(false);
        if (plan is null || !await scope.AllowsAsync(plan, BenefitPlanAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var merged = new BenefitPlanRequest
        {
            Name = request.Name, Provider = request.Provider ?? plan.Provider, EligibilityRule = request.EligibilityRule ?? plan.EligibilityRule.RootElement.Clone(),
            Coverage = request.Coverage ?? plan.Coverage.RootElement.Clone(), EmployeePremiumComponentId = request.EmployeePremiumComponentId ?? plan.EmployeePremiumComponentId,
            EmployerPremiumComponentId = request.EmployerPremiumComponentId ?? plan.EmployerPremiumComponentId, IsActive = request.IsActive ?? plan.IsActive,
        };
        var check = await CheckPlanAsync(plan.CompanyId, merged, cancellationToken, nameOptional: true).ConfigureAwait(false);
        if (check.Count > 0)
        {
            return PeopleResult.Fields(check);
        }

        if (request.Name is not null) { plan.NameI18n = NameOf(request.Name); }
        plan.Provider = merged.Provider?.Trim();
        plan.EligibilityRule = JsonDocument.Parse(merged.EligibilityRule!.Value.GetRawText());
        plan.Coverage = JsonDocument.Parse(merged.Coverage!.Value.GetRawText());
        plan.EmployeePremiumComponentId = merged.EmployeePremiumComponentId;
        plan.EmployerPremiumComponentId = merged.EmployerPremiumComponentId;
        plan.IsActive = merged.IsActive ?? true;
        EmploymentApplier.Bump(plan, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = plan.Id, rowVersion = plan.RowVersion });
    }

    private async Task<Dictionary<string, string[]>> CheckPlanAsync(Guid company, BenefitPlanRequest r, CancellationToken ct, bool nameOptional = false)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var (rule, problem) = PolicyRules.Parse(r.EligibilityRule!.Value, PolicyRules.Attributes);
        if (rule is null) { errors["eligibilityRule"] = [problem ?? RuleInvalid]; }
        if (BenefitRules.CheckCoverage(r.Coverage!.Value) is { } bad) { errors["coverage"] = [bad]; }
        if (!nameOptional || r.Name is not null)
        {
            if (r.Name is null || !r.Name.Values.Any(v => !string.IsNullOrWhiteSpace(v))) { errors["name"] = [PersonService.Required]; }
        }

        foreach (var (key, component) in new[] { ("employeePremiumComponentId", r.EmployeePremiumComponentId), ("employerPremiumComponentId", r.EmployerPremiumComponentId) })
        {
            if (component is { } c && !await db.Set<PayComponent>().AsNoTracking().AnyAsync(x => x.Id == c && x.CompanyId == company, ct).ConfigureAwait(false))
            {
                errors[key] = [ComponentUnknown];
            }
        }

        return errors;
    }

    private static JsonDocument NameOf(Dictionary<string, string> name) =>
        JsonSerializer.SerializeToDocument(name.Select(n => (Key: n.Key.Trim().ToLowerInvariant(), Value: n.Value?.Trim() ?? string.Empty)).Where(n => n.Value.Length > 0)
            .DistinctBy(n => n.Key).ToDictionary(n => n.Key, n => n.Value));

    // ----- enrolments -----

    public async Task<PeopleResult> EnrollmentsAsync(Guid companyId, Guid? employmentId, Guid? planId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.EnrollmentsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = db.Set<BenefitEnrollment>().AsNoTracking().Where(e => e.CompanyId == companyId);
        if (employmentId is { } emp) { query = query.Where(e => e.EmploymentId == emp); }
        if (planId is { } pl) { query = query.Where(e => e.PlanId == pl); }
        if (asOf is { } day) { query = query.Where(e => e.ValidFrom <= day && (e.ValidTo == null || e.ValidTo > day)); }
        query = await scope.ApplyAsync(query, BenefitEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderBy(e => e.EmploymentId).ThenBy(e => e.PlanId).ThenBy(e => e.ValidFrom).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId, enrollments = await ShapeEnrollmentsAsync(rows, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> EnrollAsync(BenefitEnrollmentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.EnrollmentsCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.PlanId is null) { errors["planId"] = [PersonService.Required]; }
        if (request.EmploymentId is null) { errors["employmentId"] = [PersonService.Required]; }
        if (request.ValidFrom is null) { errors["validFrom"] = [PersonService.Required]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await WriteAsync(request.PlanId!.Value, request.EmploymentId!.Value, request.ValidFrom!.Value, request, previous: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ChangeEnrollmentAsync(Guid id, BenefitEnrollmentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.EnrollmentsCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.ValidFrom is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["validFrom"] = [PersonService.Required] });
        }

        var current = await db.Set<BenefitEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false);
        if (current is null || !await scope.AllowsAsync(current, BenefitEnrollmentAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return await WriteAsync(current.PlanId, current.EmploymentId, request.ValidFrom.Value, request, current, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PeopleResult> WriteAsync(Guid planId, Guid employmentId, DateOnly from, BenefitEnrollmentRequest r, BenefitEnrollment? previous, CancellationToken ct)
    {
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        var plan = await db.Set<BenefitPlan>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == planId && !p.IsDeleted, ct).ConfigureAwait(false);
        if (employment is null || plan is null || plan.CompanyId != employment.CompanyId)
        {
            return PeopleResult.NotFound;
        }

        var probe = new BenefitEnrollment { CompanyId = employment.CompanyId, EmploymentId = employment.Id };
        if (!await scope.AllowsAsync(probe, BenefitEnrollmentAccess.Scope, "create", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound; // an employment outside the data scope is not described
        }

        if (await OwnEmployment.IsAsync(db, employment, actor.UserId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(OwnEnrollment); // nobody acts on their own record (FR-XM-32)
        }

        if (!plan.IsActive)
        {
            return PeopleResult.Conflict(PlanInactive);
        }

        if (!CurrentStatuses.Contains(employment.Status))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [EmploymentUnknown] });
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var level = r.CoverageLevel ?? previous?.CoverageLevel;
        var relationIds = (r.CoveredRelationIds ?? (previous is null ? [] : [.. previous.CoveredRelationIds])).Distinct().ToList();
        var employee = Money(r.EmployeePremium ?? previous?.EmployeePremium);
        var employer = Money(r.EmployerPremium ?? previous?.EmployerPremium);
        if (employee < 0m || employer < 0m) { errors["employeePremium"] = [BenefitRules.AmountInvalid]; }
        if (employee > 0m && plan.EmployeePremiumComponentId is null) { errors["employeePremium"] = [PremiumComponentMissing]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        // Premiums are salary-class fields: only someone who may edit them can set them.
        if ((r.EmployeePremium is not null || r.EmployerPremium is not null)
            && await fields.ForAsync(BenefitEnrollmentAccess.Fields, "create", employment.CompanyId, ct).ConfigureAwait(false) is var map && PremiumFields.Any(f => !map.CanEdit(f)))
        {
            return PeopleResult.Forbidden(NoSalaryAccess);
        }

        if (previous is not null && (from <= previous.ValidFrom || (previous.ValidTo is not null && from >= previous.ValidTo)))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["validFrom"] = [DateOrder] });
        }

        // Who may enrol: the plan's eligibility rule (S1.23 language) on the start date.
        var (rule, problem) = PolicyRules.Parse(plan.EligibilityRule.RootElement, PolicyRules.Attributes);
        if (rule is null)
        {
            return PeopleResult.Conflict(problem ?? RuleInvalid);
        }

        var attributes = await PolicyAttributeReader.OneAsync(db, employment.Id, from, ct).ConfigureAwait(false);
        var roots = PolicyRules.SubtreeRoots(rule).Distinct().ToList();
        var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : await org.SubtreesAsync(roots, from, ct).ConfigureAwait(false);
        if (attributes is null || !PolicyRules.Evaluate(rule, attributes, subtrees).Met)
        {
            return PeopleResult.Conflict(NotEligible);
        }

        // Dependants come from the family records of this person (Q4): each must be a live dependant of the employee.
        if (relationIds.Count > 0
            && await db.Set<PersonRelation>().AsNoTracking().CountAsync(x => relationIds.Contains(x.Id) && x.PersonId == employment.PersonId && x.IsDependent && !x.IsDeleted, ct).ConfigureAwait(false) != relationIds.Count)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["coveredRelationIds"] = [RelationNotDependant] });
        }

        if (BenefitRules.CheckEnrolment(plan.Coverage.RootElement, level, relationIds.Count) is { } refused)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { [refused == BenefitRules.LevelUnknown ? "coverageLevel" : "coveredRelationIds"] = [refused] });
        }

        var now = clock.UtcNow;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.benefit_enrollments:" + employment.Id + plan.Id}, 0))", ct).ConfigureAwait(false);
            if (previous is not null)
            {
                var open = await db.Set<BenefitEnrollment>().FirstAsync(e => e.Id == previous.Id, ct).ConfigureAwait(false);
                open.ValidTo = from;
                EmploymentApplier.Bump(open, now, actor.UserId);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            else if (await db.Set<BenefitEnrollment>().AnyAsync(e => e.EmploymentId == employment.Id && e.PlanId == plan.Id && (e.ValidTo == null || e.ValidTo > from), ct).ConfigureAwait(false))
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                return PeopleResult.Conflict(EnrollmentOverlap);
            }

            var row = new BenefitEnrollment
            {
                Id = Guid.CreateVersion7(now), CompanyId = employment.CompanyId, PlanId = plan.Id, EmploymentId = employment.Id, CoverageLevel = level, CoveredRelationIds = [.. relationIds],
                EmployeePremium = employee, EmployerPremium = employer, PolicyNumber = r.PolicyNumber ?? previous?.PolicyNumber, ValidFrom = from,
                CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
            };
            db.Set<BenefitEnrollment>().Add(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, planId = plan.Id, employmentId = employment.Id, validFrom = from });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.SqlState == "23P01" ? EnrollmentOverlap : pg.ConstraintName ?? "errors.data.conflict");
        }
    }

    public async Task<PeopleResult> EndEnrollmentAsync(Guid id, BenefitEnrollmentEnd request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.EnrollmentsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.ValidTo is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["validTo"] = [PersonService.Required] });
        }

        var row = await db.Set<BenefitEnrollment>().FirstOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, BenefitEnrollmentAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if ((await OwnEmployment.IdsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false)).Contains(row.EmploymentId))
        {
            return PeopleResult.Forbidden(OwnEnrollment);
        }

        var to = request.ValidTo.Value;
        if (to <= row.ValidFrom || (row.ValidTo is { } current && to > current))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["validTo"] = [DateOrder] });
        }

        row.ValidTo = to;
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, validTo = to });
    }

    // ----- claims -----

    public async Task<PeopleResult> ClaimsAsync(Guid companyId, Guid? employmentId, string? status, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ClaimsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var enrolments = db.Set<BenefitEnrollment>().AsNoTracking().Where(e => e.CompanyId == companyId);
        if (employmentId is { } emp) { enrolments = enrolments.Where(e => e.EmploymentId == emp); }
        enrolments = await scope.ApplyActionAsync(enrolments, BenefitEnrollmentAccess.Scope, CompensationPermissions.ClaimsRead, Source, cancellationToken).ConfigureAwait(false);
        var query = db.Set<BenefitClaim>().AsNoTracking().Where(c => c.CompanyId == companyId && enrolments.Any(e => e.Id == c.EnrollmentId));
        if (!string.IsNullOrWhiteSpace(status)) { query = query.Where(c => c.Status == status); }
        var rows = await query.OrderByDescending(c => c.ClaimDate).ThenBy(c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId, claims = await ShapeClaimsAsync(rows, companyId, own: false, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> SubmitClaimAsync(BenefitClaimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ClaimsCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.EnrollmentId is null) { errors["enrollmentId"] = [PersonService.Required]; }
        if (request.ClaimDate is null) { errors["claimDate"] = [PersonService.Required]; }
        if (request.AmountClaimed is null) { errors["amountClaimed"] = [PersonService.Required]; }
        else if (request.AmountClaimed <= 0m) { errors["amountClaimed"] = [BenefitRules.AmountInvalid]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        // A claim has only the company as its own scope: who may act on it is decided by the data scope of the employee's enrolment, also for the right to submit (S1.84b, R-2288): an employee,
        // who submits their own, submits nothing for the people another role lets them read.
        var enrolment = await db.Set<BenefitEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == request.EnrollmentId, cancellationToken).ConfigureAwait(false);
        if (enrolment is null || !await scope.AllowsActionAsync(enrolment, BenefitEnrollmentAccess.Scope, CompensationPermissions.ClaimsCreate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound; // another person's enrolment is not described
        }

        var date = request.ClaimDate!.Value;
        if (enrolment.ValidFrom > date || (enrolment.ValidTo is { } to && date >= to))
        {
            return PeopleResult.Conflict(NotInForce);
        }

        if (request.PatientRelationId is { } patient && !enrolment.CoveredRelationIds.Contains(patient))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["patientRelationId"] = [PatientNotCovered] });
        }

        var now = clock.UtcNow;
        var row = new BenefitClaim
        {
            Id = Guid.CreateVersion7(now), CompanyId = enrolment.CompanyId, EnrollmentId = enrolment.Id, ClaimDate = date, PatientRelationId = request.PatientRelationId,
            AmountClaimed = Money(request.AmountClaimed)!.Value, FileIds = [], Status = BenefitRules.Submitted,
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Set<BenefitClaim>().Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, status = row.Status });
    }

    public async Task<PeopleResult> DecideClaimAsync(Guid id, BenefitClaimDecision request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ClaimsDecide, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var claim = await db.Set<BenefitClaim>().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        var enrolment = claim is null ? null : await db.Set<BenefitEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == claim.EnrollmentId, cancellationToken).ConfigureAwait(false);
        if (claim is null || enrolment is null || !await scope.AllowsAsync(enrolment, BenefitEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // The right must be held for the claim's company: the records may come from another role (review S1.84 O1, R-2287).
        if (!await caller.CoversCompanyAsync(CompensationPermissions.ClaimsDecide, claim.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await IsPartyAsync(claim, enrolment, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(SelfDecision); // nobody decides their own claim (FR-XM-32)
        }

        if (claim.Status != BenefitRules.Submitted)
        {
            return PeopleResult.Conflict(ClaimNotWaiting);
        }

        var decision = request.Decision ?? string.Empty;
        if (BenefitRules.CheckDecision(decision, claim.AmountClaimed, request.AmountApproved) is { } bad)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { [decision == "approve" ? "amountApproved" : "decision"] = [bad] });
        }

        if (decision == "approve" && !(await fields.ForAsync(BenefitClaimAccess.Fields, "update", claim.CompanyId, cancellationToken).ConfigureAwait(false)).CanEdit("amount_approved"))
        {
            return PeopleResult.Forbidden(NoSalaryAccess);
        }

        claim.Status = decision == "approve" ? BenefitRules.Approved : BenefitRules.Rejected;
        claim.AmountApproved = decision == "approve" ? Money(request.AmountApproved) : null;
        claim.FileIds = [.. await files.CurrentAsync(BenefitClaimEvents.OwnerType, claim.Id, null, cancellationToken).ConfigureAwait(false)]; // the proof as it stood when decided
        EmploymentApplier.Bump(claim, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = claim.Id, status = claim.Status });
    }

    public async Task<PeopleResult> MarkClaimPaidAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ClaimsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var claim = await db.Set<BenefitClaim>().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        var enrolment = claim is null ? null : await db.Set<BenefitEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == claim.EnrollmentId, cancellationToken).ConfigureAwait(false);
        if (claim is null || enrolment is null || !await scope.AllowsAsync(enrolment, BenefitEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // The right must be held for the claim's company: the records may come from another role (review S1.84 O1, R-2287).
        if (!await caller.CoversCompanyAsync(CompensationPermissions.ClaimsUpdate, claim.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await IsOwnerAsync(enrolment, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(SelfDecision);
        }

        if (claim.Status != BenefitRules.Approved)
        {
            return PeopleResult.Conflict(ClaimNotApproved);
        }

        claim.Status = BenefitRules.Paid;
        EmploymentApplier.Bump(claim, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = claim.Id, status = claim.Status });
    }

    public async Task<PeopleResult> MineAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.EnrollmentsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).Select(e => e.Id);
        var enrolments = await scope.ApplyAsync(db.Set<BenefitEnrollment>().AsNoTracking().Where(e => own.Contains(e.EmploymentId)), BenefitEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await enrolments.OrderBy(e => e.PlanId).ThenBy(e => e.ValidFrom).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(e => e.Id).ToList();
        var claims = await permissions.HasPermissionAsync(CompensationPermissions.ClaimsRead, cancellationToken).ConfigureAwait(false)
            ? await db.Set<BenefitClaim>().AsNoTracking().Where(c => ids.Contains(c.EnrollmentId)).OrderByDescending(c => c.ClaimDate).ToListAsync(cancellationToken).ConfigureAwait(false)
            : [];
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            enrollments = await ShapeEnrollmentsAsync(rows, cancellationToken).ConfigureAwait(false),
            claims = await ShapeClaimsAsync(claims, rows.Select(r => r.CompanyId).FirstOrDefault(), own: true, cancellationToken).ConfigureAwait(false),
        });
    }

    // ----- shaping -----

    private async Task<List<Dictionary<string, object?>>> ShapeEnrollmentsAsync(List<BenefitEnrollment> rows, CancellationToken ct)
    {
        var plan = await fields.PlanAsync(BenefitEnrollmentAccess.Fields, BenefitEnrollmentAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var access = await plan.ResolveAsync(rows, Source, ct).ConfigureAwait(false);
        var planIds = rows.Select(r => r.PlanId).Distinct().ToList();
        var plans = await db.Set<BenefitPlan>().AsNoTracking().Where(p => planIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        var empIds = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var people = await (from e in db.Set<Employment>().AsNoTracking()
                            join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                            where empIds.Contains(e.Id)
                            select new { e.Id, e.EmployeeNo, Person = p }).ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        var relationIds = rows.SelectMany(r => r.CoveredRelationIds).Distinct().ToList();
        var relations = await ReadableRelationsAsync(relationIds, ct).ConfigureAwait(false);
        var list = new List<Dictionary<string, object?>>();
        var shown = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            people.TryGetValue(r.EmploymentId, out var who);
            plans.TryGetValue(r.PlanId, out var p);
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = r.Id, ["companyId"] = r.CompanyId, ["planId"] = r.PlanId, ["planCode"] = p?.Code, ["planName"] = p is null ? null : PolicyAttributeReader.Names(p.NameI18n), ["planKind"] = p?.Kind,
                ["provider"] = p?.Provider, ["currencyCode"] = p?.CurrencyCode, ["employmentId"] = r.EmploymentId, ["employeeNo"] = who?.EmployeeNo, ["name"] = who is null ? null : PersonService.DisplayName(who.Person),
                ["coverageLevel"] = r.CoverageLevel, ["policyNumber"] = r.PolicyNumber, ["validFrom"] = r.ValidFrom, ["validTo"] = r.ValidTo, ["coveredRelationIds"] = r.CoveredRelationIds,
                ["covered"] = r.CoveredRelationIds.Select(rid => relations.TryGetValue(rid, out var rel) ? (object)new { id = rid, rel.Relation, rel.Name } : new { id = rid, Relation = (string?)null, Name = (string?)null }).ToList(),
                ["rowVersion"] = r.RowVersion,
            };
            if (access[i].Shows("employee_premium")) { row["employeePremium"] = r.EmployeePremium; shown++; }
            if (access[i].Shows("employer_premium")) { row["employerPremium"] = r.EmployerPremium; shown++; }
            list.Add(row);
        }

        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.benefit_enrollments", rows.Select(r => r.CompanyId).FirstOrDefault(), PremiumFields, "view", list.Count, ct).ConfigureAwait(false);
        }

        return list;
    }

    private async Task<List<Dictionary<string, object?>>> ShapeClaimsAsync(List<BenefitClaim> rows, Guid companyId, bool own, CancellationToken ct)
    {
        // One's own claims, and whoever decides claims of the company: they open the files. Everybody else by the rule of the files (S1.84a, R-2280).
        var files = own || await caller.CoversCompanyAsync(CompensationPermissions.ClaimsDecide, companyId, ct).ConfigureAwait(false)
            ? null
            : await fields.PlanAsync(Documents.RecordFileRules.BenefitClaims, BenefitEnrollmentAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var plan = await fields.PlanAsync(BenefitClaimAccess.Fields, BenefitClaimAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var access = await plan.ResolveAsync(rows, Source, ct).ConfigureAwait(false);
        var enrolIds = rows.Select(r => r.EnrollmentId).Distinct().ToList();
        var enrolments = await db.Set<BenefitEnrollment>().AsNoTracking().Where(e => enrolIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
        var planIds = enrolments.Values.Select(e => e.PlanId).Distinct().ToList();
        var plans = await db.Set<BenefitPlan>().AsNoTracking().Where(p => planIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        var empIds = enrolments.Values.Select(e => e.EmploymentId).Distinct().ToList();
        var people = await (from e in db.Set<Employment>().AsNoTracking()
                            join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                            where empIds.Contains(e.Id)
                            select new { e.Id, e.EmployeeNo, Person = p }).ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        var relations = await ReadableRelationsAsync(rows.Where(r => r.PatientRelationId is not null).Select(r => r.PatientRelationId!.Value).Distinct().ToList(), ct).ConfigureAwait(false);
        var list = new List<Dictionary<string, object?>>();
        var shown = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            var c = rows[i];
            enrolments.TryGetValue(c.EnrollmentId, out var e);
            var who = e is null ? null : people.GetValueOrDefault(e.EmploymentId);
            var p = e is null ? null : plans.GetValueOrDefault(e.PlanId);
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = c.Id, ["enrollmentId"] = c.EnrollmentId, ["employmentId"] = e?.EmploymentId, ["employeeNo"] = who?.EmployeeNo, ["name"] = who is null ? null : PersonService.DisplayName(who.Person),
                ["planCode"] = p?.Code, ["planName"] = p is null ? null : PolicyAttributeReader.Names(p.NameI18n), ["currencyCode"] = p?.CurrencyCode, ["claimDate"] = c.ClaimDate, ["patientRelationId"] = c.PatientRelationId,
                ["patient"] = c.PatientRelationId is { } pid && relations.TryGetValue(pid, out var rel) ? rel.Name : null, ["status"] = c.Status, ["rowVersion"] = c.RowVersion,
            };
            if (files is null || (e is not null && files.OfCovered(e).Of("file_ids") >= FieldAccessLevel.ReadOnly)) { row["fileIds"] = c.FileIds; } // that a medical paper exists is itself told only to who may open it (review S1.84 M2)
            if (access[i].Shows("amount_claimed")) { row["amountClaimed"] = c.AmountClaimed; shown++; }
            if (access[i].Shows("amount_approved")) { row["amountApproved"] = c.AmountApproved; shown++; }
            list.Add(row);
        }

        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.benefit_claims", companyId, ClaimFields, "view", list.Count, ct).ConfigureAwait(false);
        }

        return list;
    }

    /// <summary>Dependants' names and kinds, only for family records the caller may read (permission and the person's data scope).</summary>
    private async Task<Dictionary<Guid, (string Relation, string Name)>> ReadableRelationsAsync(List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0 || !await permissions.HasPermissionAsync("hrm.person_relations.read", ct).ConfigureAwait(false))
        {
            return [];
        }

        var query = await scope.ApplyAsync(db.Set<PersonRelation>().AsNoTracking().Where(r => ids.Contains(r.Id) && !r.IsDeleted), PersonRelationAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        return (await query.Select(r => new { r.Id, r.Relation, r.FullName }).ToListAsync(ct).ConfigureAwait(false)).ToDictionary(r => r.Id, r => (r.Relation, r.FullName));
    }

    private async Task<bool> IsOwnerAsync(BenefitEnrollment enrolment, CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == enrolment.EmploymentId && e.UserRef == actor.UserId, ct).ConfigureAwait(false);

    private async Task<bool> IsPartyAsync(BenefitClaim claim, BenefitEnrollment enrolment, CancellationToken ct) =>
        claim.CreatedBy == actor.UserId || await IsOwnerAsync(enrolment, ct).ConfigureAwait(false);

    private static decimal? Money(decimal? v) => BenefitRules.Money(v);
}
