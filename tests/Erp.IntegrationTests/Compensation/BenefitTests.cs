using System.Net;
using System.Text;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Compensation;

/// <summary>
/// Benefits and the allowance report (slice S1.44a Build items 3 and 4) through the real API pipeline, the real access engine and a real PostgreSQL: FR-HRM-CMP-05 (plans, enrolment
/// with dependants from the family records, claims, the premium as a payroll input), FR-XM-32 (nobody decides or pays their own claim), GHR-06 (premiums and amounts are salary class,
/// nobody sees another person's claims) and FR-HRM-CMP-03 (allowances and perquisites by employee and type).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class BenefitTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Employments = "/api/hrm/employments";
    private const string Plans = "/api/hrm/comp/benefit-plans";
    private const string Enrollments = "/api/hrm/comp/benefit-enrollments";
    private const string Claims = "/api/hrm/comp/benefit-claims";
    private AccessHarness _h = null!;

    private static readonly string[] Levels = ["single", "family"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] Permissions =
    [
        "hrm.pay_components.read", "hrm.pay_components.create", "hrm.pay_components.update", "hrm.pay_component_versions.read",
        "hrm.salary_structures.read", "hrm.salary_structures.create", "hrm.salary_structures.update", "hrm.salary_structure_components.read", "hrm.salary_structure_components.update",
        "hrm.compensation_assignments.read", "hrm.compensation_assignments.create", "hrm.compensation_lines.read", "hrm.compensation_lines.create", "hrm.pay.compensation.read",
        "hrm.employments.read", "hrm.employment_assignments.read", "aud.history.view", "hrm.comp.allowances.read",
    ];

    private sealed record Rig(Guid Company, (Guid OrgUnit, Guid Branch) Place, Guid Officer, Guid Hr, Guid Plain, Guid Basic, Guid Allowance, Guid Premium, Guid Structure);

    private async Task SettingAsync(Guid admin, Guid second, Guid company, string key, object value)
    {
        var held = await _h.PutAsync(admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = company, value, reason = "test" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
    }

    private async Task<Guid> ComponentAsync(Guid officer, Guid company, string kind, int order)
    {
        var made = await _h.PostAsync(officer, "/api/hrm/pay-components", new
        {
            companyId = company, code = Code("C"), nameI18n = new { en = "Component " + kind, ur = "جزو" }, kind, payslipOrder = order, isRecurring = true,
            version = new { validFrom = Iso(Today.AddYears(-2)), method = "fixed", proRataRule = "none", statutoryFlags = new { } },
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<Rig> RigAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        var tenantA = await _h.UserAsync(Ct, null, "tenant_admin");
        var tenantB = await _h.UserAsync(Ct, null, "tenant_admin");
        await SettingAsync(tenantA, tenantB, company, "hrm.employment_events.approval_kinds", Array.Empty<string>());
        await SettingAsync(tenantA, tenantB, company, "hrm.pay.change_approval", false);
        var officer = await _h.UserAsync(Ct);
        await _h.AssignAsync(officer, await _h.RoleAsync(Ct, Permissions, [("*", "all")], [("*", "class:salary", "editable")]), null, Today.AddDays(-1), null, Ct);
        var plain = await _h.UserAsync(Ct);
        await _h.AssignAsync(plain, await _h.RoleAsync(Ct, Permissions, [("*", "all")]), null, Today.AddDays(-1), null, Ct); // the same permissions, no salary field class
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var basic = await ComponentAsync(officer, company, "earning", 1);
        var allowance = await ComponentAsync(officer, company, "earning", 2);
        var premium = await ComponentAsync(officer, company, "deduction", 3);
        var structure = await _h.PostAsync(officer, "/api/hrm/salary-structures", new { companyId = company, code = Code("S"), nameI18n = new { en = "Structure", ur = "ڈھانچہ" } }, Ct);
        var structureId = structure.Json.GetProperty("id").GetGuid();
        var set = await _h.PutAsync(officer, "/api/hrm/salary-structures/" + structureId, new
        {
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.salary_structures where id = $1", Ct, structureId),
            components = new
            {
                validFrom = Iso(Today.AddYears(-1)),
                items = new[]
                {
                    new { componentId = basic, evaluationOrder = 1, defaultAmount = (decimal?)null, defaultPercent = (decimal?)null, isMandatory = true },
                    new { componentId = allowance, evaluationOrder = 2, defaultAmount = (decimal?)null, defaultPercent = (decimal?)null, isMandatory = false },
                },
            },
        }, Ct);
        Assert.True(set.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, set.Body);
        return new Rig(company, await _h.PlaceAsync(company, Ct), officer, hr, plain, basic, allowance, premium, structureId);
    }

    private async Task<Guid> HireAsync(Rig rig, Guid? user = null, decimal? basic = null, decimal? allowance = null)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var hired = await _h.PostAsync(rig.Hr, Employments, new
        {
            personId = person, companyId = rig.Company, employeeType = "permanent", joiningDate = Iso(Today.AddDays(-400)),
            assignment = new { orgUnitId = rig.Place.OrgUnit, branchId = rig.Place.Branch, title = "Analyst" },
        }, Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        var employment = hired.Json.GetProperty("id").GetGuid();
        if (basic is { } amount)
        {
            var lines = allowance is { } extra
                ? new[] { new { componentId = rig.Basic, amount }, new { componentId = rig.Allowance, amount = extra } }
                : new[] { new { componentId = rig.Basic, amount } };
            var done = await _h.PostAsync(rig.Officer, $"{Employments}/{employment}/compensation", new { structureId = rig.Structure, validFrom = Iso(Today.AddDays(-300)), reasonCode = "initial_pay", lines }, Ct);
            Assert.True(done.Status == HttpStatusCode.Created, done.Body);
        }

        if (user is { } linked)
        {
            await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, linked, employment);
        }

        return employment;
    }

    private async Task<Guid> RelationAsync(Guid employment, bool dependent)
    {
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
        return (Guid)(await _h.RowAsync("hrm.person_relations", Guid.Empty, new Dictionary<string, object?> { ["person_id"] = person, ["relation"] = "child", ["is_dependent"] = dependent }, Ct))["id"]!;
    }

    private async Task<Guid> PlanAsync(Rig rig, object? coverage = null, bool withComponents = true)
    {
        var made = await _h.PostAsync(rig.Hr, Plans, new
        {
            companyId = rig.Company, code = Code("MED"), name = new { en = "Medical", ur = "طبی" }, kind = "medical", provider = "Test insurer",
            eligibilityRule = new { conditions = new[] { new { attribute = "unit", @operator = "equals", values = new[] { rig.Place.OrgUnit } } } },
            coverage = coverage ?? new { dependentsAllowed = true, maxDependents = 1, levels = Levels },
            employeePremiumComponentId = withComponents ? rig.Premium : (Guid?)null,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<Guid> EnrolAsync(Rig rig, Guid plan, Guid employment, decimal premium = 500m, Guid[]? covered = null, string level = "single", DateOnly? from = null)
    {
        var made = await _h.PostAsync(rig.Hr, Enrollments, new
        {
            planId = plan, employmentId = employment, validFrom = Iso(from ?? Today.AddDays(-60)), coverageLevel = level, coveredRelationIds = covered ?? [],
            employeePremium = premium, employerPremium = 700m, policyNumber = "POL-1",
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<T> InCustomerScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using var scope = _h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        return await action(scope.ServiceProvider);
    }

    // ------------------------------------------------------------------ plans and enrolment

    [Fact]
    public async Task X3_FR_XM_32_FR_HRM_CMP_05_an_enrolment_and_its_premium_are_entered_changed_and_ended_by_somebody_else_for_every_employment_of_the_person()
    {
        var rig = await RigAsync();
        var plan = await PlanAsync(rig);
        var me = await _h.UserAsync(Ct, null, "hr_admin");
        var mine = await HireAsync(rig, me);
        var other = await HireAsync(rig);
        await _h.ExecAsync("update hrm.employments set is_primary = false, person_id = (select person_id from hrm.employments where id = $1) where id = $2", Ct, mine, other);
        foreach (var employment in new[] { mine, other })
        {
            object Body(decimal premium) => new { planId = plan, employmentId = employment, validFrom = Iso(Today.AddDays(-60)), coverageLevel = "single", coveredRelationIds = Array.Empty<Guid>(), employeePremium = premium, employerPremium = 700m };
            var refused = await _h.PostAsync(me, Enrollments, Body(1m), Ct);
            Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.benefit.own_enrollment"), (refused.Status, refused.Text("title")));
            var enrolment = await EnrolAsync(rig, plan, employment);
            foreach (var answer in new[]
            {
                await _h.PostAsync(me, $"{Enrollments}/{enrolment}/change", Body(1m), Ct),
                await _h.PostAsync(me, $"{Enrollments}/{enrolment}/end", new { validTo = Iso(Today) }, Ct),
            })
            {
                Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.benefit.own_enrollment"), (answer.Status, answer.Text("title")));
            }

            Assert.Equal(500m, await _h.ScalarAsync<decimal>("select employee_premium from hrm.benefit_enrollments where employment_id = $1", Ct, employment));
        }

        Assert.NotEqual(Guid.Empty, await EnrolAsync(rig with { Hr = me }, plan, await HireAsync(rig))); // a colleague's is theirs to enter
    }

    [Fact]
    public async Task FR_HRM_CMP_05_a_plan_checks_eligibility_dependants_and_levels_and_the_enrolment_is_a_dated_row_that_changes_from_a_date()
    {
        var rig = await RigAsync();
        var plan = await PlanAsync(rig);
        var employment = await HireAsync(rig);
        var child = await RelationAsync(employment, dependent: true);
        var second = await RelationAsync(employment, dependent: true);
        var stranger = (Guid)(await _h.RowAsync("hrm.person_relations", Guid.Empty, new Dictionary<string, object?> { ["relation"] = "child", ["is_dependent"] = true }, Ct))["id"]!;
        var notDependant = await RelationAsync(employment, dependent: false);
        var start = Iso(Today.AddDays(-60));

        async Task<(HttpStatusCode Status, string Body)> TryAsync(object body)
        {
            var r = await _h.PostAsync(rig.Hr, Enrollments, body, Ct);
            return (r.Status, r.Body);
        }

        // Dependants must be the person's own live dependants from the family records (Q4), within the plan's own limit, and the level one of the plan's.
        Assert.Contains("relation_not_dependant", (await TryAsync(new { planId = plan, employmentId = employment, validFrom = start, coverageLevel = "family", coveredRelationIds = new[] { stranger }, employeePremium = 500m })).Body, StringComparison.Ordinal);
        Assert.Contains("relation_not_dependant", (await TryAsync(new { planId = plan, employmentId = employment, validFrom = start, coverageLevel = "family", coveredRelationIds = new[] { notDependant }, employeePremium = 500m })).Body, StringComparison.Ordinal);
        Assert.Contains("too_many_dependents", (await TryAsync(new { planId = plan, employmentId = employment, validFrom = start, coverageLevel = "family", coveredRelationIds = new[] { child, second }, employeePremium = 500m })).Body, StringComparison.Ordinal);
        Assert.Contains("level_unknown", (await TryAsync(new { planId = plan, employmentId = employment, validFrom = start, coverageLevel = "gold", employeePremium = 500m })).Body, StringComparison.Ordinal);

        var enrolment = await EnrolAsync(rig, plan, employment, 500m, [child], "family");
        var overlap = await TryAsync(new { planId = plan, employmentId = employment, validFrom = Iso(Today.AddDays(-10)), coverageLevel = "single", employeePremium = 500m });
        Assert.Equal(HttpStatusCode.Conflict, overlap.Status);
        Assert.Contains("enrollment_overlap", overlap.Body, StringComparison.Ordinal);

        // Somebody who is not in the plan's unit is not eligible (the plan's S1.23 rule).
        var other = await _h.PlaceAsync(rig.Company, Ct);
        var outsider = await _h.PostAsync(rig.Hr, Employments, new
        {
            personId = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!, companyId = rig.Company, employeeType = "permanent", joiningDate = Iso(Today.AddDays(-400)),
            assignment = new { orgUnitId = other.OrgUnit, branchId = other.Branch, title = "Analyst" },
        }, Ct);
        var refused = await TryAsync(new { planId = plan, employmentId = outsider.Json.GetProperty("id").GetGuid(), validFrom = start, coverageLevel = "single", employeePremium = 500m });
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("not_eligible", refused.Body, StringComparison.Ordinal);

        // A premium needs a component to be deducted from; a plan without one refuses a premium rather than lose it silently.
        var bare = await PlanAsync(rig, withComponents: false);
        var noComponent = await TryAsync(new { planId = bare, employmentId = employment, validFrom = start, coverageLevel = "single", employeePremium = 500m });
        Assert.Contains("premium_component_missing", noComponent.Body, StringComparison.Ordinal);

        // A change from a date ends the row in force on that date and starts a new one in one step; the change keeps what it does not name.
        var changed = await _h.PostAsync(rig.Hr, $"{Enrollments}/{enrolment}/change", new { validFrom = Iso(Today.AddDays(-5)), employeePremium = 650m }, Ct);
        Assert.True(changed.Status == HttpStatusCode.Created, changed.Body);
        Assert.Equal(Iso(Today.AddDays(-5)), await _h.ScalarAsync<string>("select valid_to::text from hrm.benefit_enrollments where id = $1", Ct, enrolment));
        var after = await _h.ScalarAsync<decimal>("select employee_premium from hrm.benefit_enrollments where id = $1", Ct, changed.Json.GetProperty("id").GetGuid());
        Assert.Equal(650m, after);
        Assert.Equal(1, await _h.ScalarAsync<int>("select cardinality(covered_relation_ids) from hrm.benefit_enrollments where id = $1", Ct, changed.Json.GetProperty("id").GetGuid()));

        // The plan can be switched off; nobody is enrolled in it afterwards.
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(rig.Hr, $"{Plans}/{plan}", new { isActive = false }, Ct)).Status);
        var late = await TryAsync(new { planId = plan, employmentId = await HireAsync(rig), validFrom = start, coverageLevel = "single" });
        Assert.Equal(HttpStatusCode.Conflict, late.Status);
    }

    [Fact]
    public async Task GHR_06_premiums_are_salary_class_and_enrolments_are_read_only_by_scope_and_permission()
    {
        var rig = await RigAsync();
        var plan = await PlanAsync(rig);
        var staff = await HireAsync(rig);
        var employee = await _h.UserAsync(Ct, null, "employee");
        var mine = await HireAsync(rig, employee);
        await EnrolAsync(rig, plan, staff, 500m);
        await EnrolAsync(rig, plan, mine, 450m);

        var hr = await _h.GetAsync(rig.Hr, $"{Enrollments}?companyId={rig.Company}", Ct);
        Assert.Equal(HttpStatusCode.OK, hr.Status);
        Assert.Equal(2, hr.Json.GetProperty("enrollments").GetArrayLength());
        Assert.Contains("employeePremium", hr.Body, StringComparison.Ordinal);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.benefit_enrollments'", Ct) > 0, "the view of premiums is access-logged");

        // S1.93 (R-2840): a masked premium is not shown.
        var masked = await _h.GetAsync(await _h.MaskedAsync(rig.Hr, Ct), $"{Enrollments}?companyId={rig.Company}", Ct);
        Assert.True(masked.Status == HttpStatusCode.OK, masked.Body);
        Assert.Equal(2, masked.Json.GetProperty("enrollments").GetArrayLength());
        Assert.DoesNotContain("employeePremium", masked.Body, StringComparison.Ordinal);

        // The employee sees their own enrolment and nobody else's.
        var own = await _h.GetAsync(employee, "/api/hrm/my/benefits", Ct);
        Assert.Equal(HttpStatusCode.OK, own.Status);
        var rows = own.Json.GetProperty("enrollments").EnumerateArray().ToList();
        Assert.Single(rows);
        Assert.Equal(mine, rows[0].GetProperty("employmentId").GetGuid());
        var peek = await _h.GetAsync(employee, $"{Enrollments}?companyId={rig.Company}&employmentId={staff}", Ct);
        Assert.Equal(HttpStatusCode.OK, peek.Status);
        Assert.Equal(0, peek.Json.GetProperty("enrollments").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, Enrollments, new { planId = plan, employmentId = mine, validFrom = Iso(Today), employeePremium = 1m }, Ct)).Status);

        // A line manager has no benefit permission at all.
        var manager = await _h.UserAsync(Ct, null, "line_manager");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(manager, $"{Enrollments}?companyId={rig.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(manager, $"{Claims}?companyId={rig.Company}", Ct)).Status);

        // Somebody who may enrol but may not edit the salary class cannot set a premium.
        var limited = await _h.UserAsync(Ct);
        await _h.AssignAsync(limited, await _h.RoleAsync(Ct, ["hrm.benefit_enrollments.create", "hrm.benefit_enrollments.read"], [("*", "all")], [("*", "class:salary", "read_only")]), null, Today.AddDays(-1), null, Ct);
        var denied = await _h.PostAsync(limited, Enrollments, new { planId = plan, employmentId = await HireAsync(rig), validFrom = Iso(Today.AddDays(-60)), coverageLevel = "single", employeePremium = 500m }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
    }

    // ------------------------------------------------------------------ claims

    [Fact]
    public async Task FR_HRM_CMP_05_FR_XM_32_a_claim_is_submitted_for_a_covered_patient_and_decided_by_somebody_else()
    {
        var rig = await RigAsync();
        var plan = await PlanAsync(rig);
        var employee = await _h.UserAsync(Ct, null, "employee");
        var employment = await HireAsync(rig, employee);
        var child = await RelationAsync(employment, dependent: true);
        var uncovered = await RelationAsync(employment, dependent: true);
        var enrolment = await EnrolAsync(rig, plan, employment, 500m, [child], "family", Today.AddDays(-60));
        var date = Iso(Today.AddDays(-3));

        // Only a covered dependant or the employee can be the patient; the date must be inside the enrolment.
        var wrongPatient = await _h.PostAsync(employee, Claims, new { enrollmentId = enrolment, claimDate = date, patientRelationId = uncovered, amountClaimed = 1_000m }, Ct);
        Assert.True(wrongPatient.Body.Contains("patient_not_covered", StringComparison.Ordinal), $"{wrongPatient.Status}: {wrongPatient.Body}");
        var early = await _h.PostAsync(employee, Claims, new { enrollmentId = enrolment, claimDate = Iso(Today.AddDays(-90)), amountClaimed = 1_000m }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Contains("not_in_force", early.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(employee, Claims, new { enrollmentId = enrolment, claimDate = date, amountClaimed = 0m }, Ct)).Status);

        var made = await _h.PostAsync(employee, Claims, new { enrollmentId = enrolment, claimDate = date, patientRelationId = child, amountClaimed = 1_234.56m }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var claim = made.Json.GetProperty("id").GetGuid();

        // Another employee cannot claim against it, and cannot see it.
        var colleague = await _h.UserAsync(Ct, null, "employee");
        await HireAsync(rig, colleague);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(colleague, Claims, new { enrollmentId = enrolment, claimDate = date, amountClaimed = 10m }, Ct)).Status);
        var seen = await _h.GetAsync(colleague, $"{Claims}?companyId={rig.Company}", Ct);
        Assert.Equal(0, seen.Json.GetProperty("claims").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, $"{Claims}/{claim}/decide", new { decision = "approve", amountApproved = 1_000m }, Ct)).Status); // no right to decide

        // HR decides: not above the claim, once.
        Assert.Contains("approved_over_claimed", (await _h.PostAsync(rig.Hr, $"{Claims}/{claim}/decide", new { decision = "approve", amountApproved = 2_000m }, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Hr, $"{Claims}/{claim}/paid", null, Ct)).Status); // not approved yet
        var decided = await _h.PostAsync(rig.Hr, $"{Claims}/{claim}/decide", new { decision = "approve", amountApproved = 1_000.5m, reason = "TEST part of the bill" }, Ct);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Hr, $"{Claims}/{claim}/decide", new { decision = "reject", reason = "TEST not covered" }, Ct)).Status);
        var listed = (await _h.GetAsync(rig.Hr, $"{Claims}?companyId={rig.Company}&status=approved", Ct)).Json.GetProperty("claims").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == claim);
        Assert.Equal(1_234.56m, listed.GetProperty("amountClaimed").GetDecimal());
        Assert.Equal(1_000.5m, listed.GetProperty("amountApproved").GetDecimal());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"{Claims}/{claim}/paid", null, Ct)).Status);
        Assert.Equal("paid", await _h.ScalarAsync<string>("select status from hrm.benefit_claims where id = $1", Ct, claim));

        // A rejection keeps no approved amount.
        var second = (await _h.PostAsync(employee, Claims, new { enrollmentId = enrolment, claimDate = date, amountClaimed = 80m }, Ct)).Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"{Claims}/{second}/decide", new { decision = "reject", reason = "TEST not covered" }, Ct)).Status);
        Assert.True(await _h.ScalarAsync<bool>("select amount_approved is null from hrm.benefit_claims where id = $1", Ct, second));
    }

    [Fact]
    public async Task FR_XM_32_nobody_decides_or_pays_their_own_claim_or_one_they_submitted()
    {
        var rig = await RigAsync();
        var plan = await PlanAsync(rig);
        var hrPerson = await HireAsync(rig, rig.Hr); // the HR administrator is an employee too
        var other = await _h.UserAsync(Ct, null, "hr_admin");
        var enrolment = await EnrolAsync(rig with { Hr = other }, plan, hrPerson); // a colleague enrols them: nobody does that for themselves either
        var own = (await _h.PostAsync(rig.Hr, Claims, new { enrollmentId = enrolment, claimDate = Iso(Today.AddDays(-2)), amountClaimed = 500m }, Ct)).Json.GetProperty("id").GetGuid();
        var refused = await _h.PostAsync(rig.Hr, $"{Claims}/{own}/decide", new { decision = "approve", amountApproved = 500m }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Contains("own_claim", refused.Body, StringComparison.Ordinal);

        // A claim that HR submitted for somebody else cannot be decided by the same person either.
        var staff = await HireAsync(rig);
        var theirs = await EnrolAsync(rig, plan, staff);
        var forStaff = (await _h.PostAsync(rig.Hr, Claims, new { enrollmentId = theirs, claimDate = Iso(Today.AddDays(-2)), amountClaimed = 300m }, Ct)).Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Hr, $"{Claims}/{forStaff}/decide", new { decision = "approve", amountApproved = 300m }, Ct)).Status);

        var linked = await _h.OnePersonAsync(rig.Hr, other, Ct); // R-3958: nor by the sign-in of another employment
        Assert.Contains("own_claim", (await _h.PostAsync(other, $"{Claims}/{forStaff}/decide", new { decision = "approve", amountApproved = 300m }, Ct)).Body, StringComparison.Ordinal);
        await _h.UnlinkAsync(linked, Ct);

        // A second HR administrator can decide both, and the first cannot pay the one that is theirs.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(other, $"{Claims}/{own}/decide", new { decision = "approve", amountApproved = 500m }, Ct)).Status);
        var pay = await _h.PostAsync(rig.Hr, $"{Claims}/{own}/paid", null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, pay.Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(other, $"{Claims}/{own}/paid", null, Ct)).Status);
    }

    // ------------------------------------------------------------------ the premium as a payroll input

    private Task<IReadOnlyList<PayInputItem>> InputsAsync(Rig rig, Guid employment, DateOnly start, DateOnly end, string kind = PayRunKinds.Regular) =>
        InCustomerScopeAsync(async sp => await sp.GetServices<IPayInputProvider>().Single(p => p.Code == "benefits")
            .ForAsync(new PayInputRequest(rig.Company, Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), start, end, [employment], kind), Ct));

    [Fact]
    public async Task FR_HRM_CMP_05_the_premium_reaches_payroll_only_as_an_input_of_the_plans_component_for_a_regular_run()
    {
        var rig = await RigAsync();
        var plan = await PlanAsync(rig);
        var employment = await HireAsync(rig);
        var periodStart = new DateOnly(Today.Year, Today.Month, 1);
        var periodEnd = periodStart.AddMonths(1).AddDays(-1);
        await EnrolAsync(rig, plan, employment, 500.25m, from: periodStart.AddMonths(-3));

        var items = await InputsAsync(rig, employment, periodStart, periodEnd);
        var item = Assert.Single(items);
        Assert.Equal(rig.Premium, item.ComponentId);
        Assert.Equal(500.25m, item.Amount);
        Assert.Equal("benefits", item.Provider);
        Assert.Equal(employment, item.EmploymentId);

        // Off-cycle runs pay only their own inputs; no premium is taken there.
        Assert.Empty(await InputsAsync(rig, employment, periodStart, periodEnd, PayRunKinds.Bonus));

        // An enrolment ending on the last day of the period is no longer in force on it (the end day is excluded); one ending the day after is taken once.
        var rowId = await _h.ScalarAsync<Guid>("select id from hrm.benefit_enrollments where employment_id = $1", Ct, employment);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"{Enrollments}/{rowId}/end", new { validTo = Iso(periodEnd) }, Ct)).Status);
        Assert.Empty(await InputsAsync(rig, employment, periodStart, periodEnd));
        Assert.Single(await InputsAsync(rig, employment, periodStart.AddMonths(-1), periodStart.AddDays(-1)));

        // A switched-off plan and a zero premium give nothing.
        var later = await HireAsync(rig);
        await EnrolAsync(rig, plan, later, 0m, from: periodStart.AddMonths(-3));
        Assert.Empty(await InputsAsync(rig, later, periodStart, periodEnd));
    }

    // ------------------------------------------------------------------ allowances and perquisites

    [Fact]
    public async Task FR_HRM_CMP_03_GHR_06_the_allowance_report_lists_people_and_types_with_exact_totals_and_needs_the_salary_class()
    {
        var rig = await RigAsync();
        var a = await HireAsync(rig, basic: 100_000m, allowance: 5_000.25m);
        var b = await HireAsync(rig, basic: 90_000m, allowance: 1_000m);
        await HireAsync(rig, basic: 80_000m); // no allowance line
        var url = $"/api/hrm/comp/allowance-report?companyId={rig.Company}&componentId={rig.Allowance}";

        var report = await _h.GetAsync(rig.Officer, url, Ct);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        var rows = report.Json.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal([5_000.25m, 1_000m], rows.Select(r => r.GetProperty("amount").GetDecimal()).OrderByDescending(x => x).ToArray());
        var total = Assert.Single(report.Json.GetProperty("totals").EnumerateArray());
        Assert.Equal(6_000.25m, total.GetProperty("total").GetDecimal());
        Assert.Equal(2, total.GetProperty("people").GetInt32());
        Assert.Equal(new[] { a, b }.Order().ToArray(), rows.Select(r => r.GetProperty("employmentId").GetGuid()).Order().ToArray());

        // All types of the company: the basic is an earning too, a deduction is not listed.
        var all = await _h.GetAsync(rig.Officer, $"/api/hrm/comp/allowance-report?companyId={rig.Company}", Ct);
        Assert.Equal(2, all.Json.GetProperty("totals").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(rig.Officer, url + "&kind=bogus", Ct)).Status);

        // Without the salary field class the report is refused, not shown with blanks; the view is access-logged.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Plain, url, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.MaskedAsync(rig.Officer, Ct), url, Ct)).Status); // S1.93 (R-2840)
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Hr, url, Ct)).Status); // HR has the permission but no pay permission
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.compensation_lines'", Ct) > 0);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(rig.Officer, $"/api/hrm/comp/allowance-report?companyId={Guid.CreateVersion7()}", Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_CMP_03_FR_ADM_DAT_04_the_allowance_report_is_exported_as_the_requester_with_amounts_only_for_the_salary_class()
    {
        var rig = await RigAsync();
        await HireAsync(rig, basic: 100_000m, allowance: 4_321.5m);
        await _h.AssignAsync(rig.Officer, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, Today.AddDays(-1), null, Ct);
        string[] columns = ["employeeNo", "name", "componentCode", "kind", "currencyCode", "amount"];
        var asked = await _h.PostAsync(rig.Officer, "/api/itg/exports", new
        {
            source = "hrm.rpt_comp_allowances", query = new { companyId = rig.Company, componentId = rig.Allowance }, format = "csv", companyId = rig.Company, language = "en", reason = "Allowance review (pay amounts are in the file)",
            columns = columns.Select(c => new { field = c, label = c }).ToArray(),
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        await using (var job = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await job.RunUntilIdleAsync(job.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        Assert.Equal("done", (await _h.GetAsync(rig.Officer, $"/api/itg/exports/{id}", Ct)).Json.GetProperty("status").GetString());
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(rig.Officer));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{id}/download", UriKind.Relative), Ct);
        var text = Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
        Assert.Contains("4321.5", text, StringComparison.Ordinal);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where action = 'export' and entity_type = 'hrm.compensation_lines'", Ct) > 0, "the export of pay amounts is access-logged");

        // A person without the salary class gets no file: the export is refused or empty, never a file with amounts.
        await _h.AssignAsync(rig.Plain, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, Today.AddDays(-1), null, Ct);
        var refused = await _h.PostAsync(rig.Plain, "/api/itg/exports", new
        {
            source = "hrm.rpt_comp_allowances", query = new { companyId = rig.Company }, format = "csv", companyId = rig.Company, language = "en", reason = "Allowance review (pay amounts are in the file)",
            columns = columns.Select(c => new { field = c, label = c }).ToArray(),
        }, Ct);
        if (refused.Status == HttpStatusCode.Accepted)
        {
            await using var job = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
            await job.RunUntilIdleAsync(job.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
            using var other = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(rig.Plain));
            using var attempt = await other.GetAsync(new Uri($"/api/itg/exports/{refused.Json.GetProperty("id").GetGuid()}/download", UriKind.Relative), Ct);
            Assert.DoesNotContain("4321.5", Encoding.UTF8.GetString(await attempt.Content.ReadAsByteArrayAsync(Ct)), StringComparison.Ordinal);
        }
        else
        {
            Assert.True(refused.Status is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest, refused.Body);
        }
    }
}
