using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Compensation;

/// <summary>
/// Increment cycles (slice S1.44a Build item 2) through the real API pipeline, the real access engine, the real approval route and a real PostgreSQL: FR-HRM-CMP-02
/// (eligibility, manager recommendation, HR review, approval, the budget with its exception, bulk application as compensation revisions, held for a second person),
/// FR-XM-32 (nobody recommends, reviews or approves their own increment) and GHR-06 (salary class).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class IncrementTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Employments = "/api/hrm/employments";
    private const string Cycles = "/api/hrm/comp/increment-cycles";
    private AccessHarness _h = null!;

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
        "hrm.employments.read", "hrm.employment_assignments.read", "hrm.salary_bands.read", "hrm.comp.bands.read", "hrm.salary_bands.create", "aud.history.view",
        "hrm.increment_cycles.read", "hrm.increment_cycles.create", "hrm.increment_cycles.update", "hrm.increment_cycles.apply", "hrm.increment_proposals.read", "hrm.increment_proposals.update",
    ];

    private sealed record Rig(Guid Company, (Guid OrgUnit, Guid Branch) Place, Guid Officer, Guid Hr, Guid Approver, Guid Plain, Guid Basic, Guid Structure, Guid Admin, Guid Admin2);

    private async Task SettingAsync(Guid admin, Guid second, Guid company, string key, object value)
    {
        var held = await _h.PutAsync(admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = company, value, reason = "test" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
    }

    private async Task<Rig> RigAsync(bool secondPersonOnPay)
    {
        var company = await _h.CompanyAsync(Ct);
        var tenantA = await _h.UserAsync(Ct, null, "tenant_admin");
        var tenantB = await _h.UserAsync(Ct, null, "tenant_admin");
        await SettingAsync(tenantA, tenantB, company, "hrm.employment_events.approval_kinds", Array.Empty<string>());
        await SettingAsync(tenantA, tenantB, company, "hrm.pay.change_approval", secondPersonOnPay);
        var officer = await _h.UserAsync(Ct);
        await _h.AssignAsync(officer, await _h.RoleAsync(Ct, Permissions, [("*", "all")], [("*", "class:salary", "editable")]), null, Today.AddDays(-1), null, Ct);
        var plain = await _h.UserAsync(Ct);
        await _h.AssignAsync(plain, await _h.RoleAsync(Ct, Permissions, [("*", "all")]), null, Today.AddDays(-1), null, Ct); // the same permissions, no salary field class
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "payroll_manager");
        var basic = await _h.PostAsync(officer, "/api/hrm/pay-components", new
        {
            companyId = company, code = Code("B"), nameI18n = new { en = "Basic", ur = "بنیادی" }, kind = "earning", payslipOrder = 1, isRecurring = true,
            version = new { validFrom = Iso(Today.AddYears(-2)), method = "fixed", proRataRule = "none", statutoryFlags = new { } },
        }, Ct);
        Assert.True(basic.Status == HttpStatusCode.Created, basic.Body);
        var basicId = basic.Json.GetProperty("id").GetGuid();
        var structure = await _h.PostAsync(officer, "/api/hrm/salary-structures", new { companyId = company, code = Code("S"), nameI18n = new { en = "Structure", ur = "ڈھانچہ" } }, Ct);
        var structureId = structure.Json.GetProperty("id").GetGuid();
        var set = await _h.PutAsync(officer, "/api/hrm/salary-structures/" + structureId, new
        {
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.salary_structures where id = $1", Ct, structureId),
            components = new { validFrom = Iso(Today.AddYears(-1)), items = new[] { new { componentId = basicId, evaluationOrder = 1, defaultAmount = (decimal?)null, defaultPercent = (decimal?)null, isMandatory = true } } },
        }, Ct);
        Assert.True(set.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, set.Body);
        return new Rig(company, await _h.PlaceAsync(company, Ct), officer, hr, approver, plain, basicId, structureId, tenantA, tenantB);
    }

    private async Task<Guid> HireAsync(Rig rig, decimal? pay, Guid? user = null)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var hired = await _h.PostAsync(rig.Hr, Employments, new
        {
            personId = person, companyId = rig.Company, employeeType = "permanent", joiningDate = Iso(Today.AddDays(-400)),
            assignment = new { orgUnitId = rig.Place.OrgUnit, branchId = rig.Place.Branch, title = "Analyst" },
        }, Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        var employment = hired.Json.GetProperty("id").GetGuid();
        if (pay is { } amount)
        {
            var done = await _h.PostAsync(rig.Officer, $"{Employments}/{employment}/compensation", new
            {
                structureId = rig.Structure, validFrom = Iso(Today.AddDays(-300)), reasonCode = "initial_pay", lines = new[] { new { componentId = rig.Basic, amount } },
            }, Ct);
            Assert.True(done.Status == HttpStatusCode.Created, done.Body);
        }

        if (user is { } linked)
        {
            await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, linked, employment);
        }

        return employment;
    }

    /// <summary>A cycle for the people of the rig's own unit (a customer's cases share one company), opened and with its proposals made.</summary>
    private async Task<Guid> CycleAsync(Rig rig, decimal? budget, DateOnly? effective = null, bool open = true, string? name = null)
    {
        var made = await _h.PostAsync(rig.Officer, Cycles, new
        {
            companyId = rig.Company, name = name ?? Code("Cycle"), effectiveDate = Iso(effective ?? Today.AddDays(-5)), budgetAmount = budget, basisComponentId = rig.Basic,
            eligibilityRule = new { conditions = new[] { new { attribute = "unit", @operator = "equals", values = new[] { rig.Place.OrgUnit } } } },
            guidelines = new { ratings = new[] { new { rating = "A", percent = 8 } } },
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        if (open)
        {
            var moved = await _h.PostAsync(rig.Officer, $"{Cycles}/{id}/move", new { action = "open" }, Ct);
            Assert.True(moved.Status == HttpStatusCode.OK, moved.Body);
        }

        return id;
    }

    private async Task<Guid> ProposalOfAsync(Guid cycle, Guid employment) =>
        await _h.ScalarAsync<Guid>("select id from hrm.increment_proposals where cycle_id = $1 and employment_id = $2", Ct, cycle, employment);

    private Task<string> StatusAsync(Guid proposal) => _h.ScalarAsync<string>("select status from hrm.increment_proposals where id = $1", Ct, proposal);

    private async Task<Answer> RecommendAsync(Guid user, Guid proposal, decimal percent) =>
        await _h.PostAsync(user, $"/api/hrm/comp/increment-proposals/{proposal}/recommend", new { proposedPercent = percent, notes = "good year" }, Ct);

    private Task<Guid> TaskOfAsync(Answer sent) =>
        _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, sent.Json.GetProperty("instanceId").GetGuid());

    /// <summary>Recommends (as the officer), sends to approval (as HR) and approves (as the payroll manager); returns the approval's answer.</summary>
    private async Task<Answer> ThroughApprovalAsync(Rig rig, Guid proposal, decimal percent)
    {
        Assert.Equal(HttpStatusCode.OK, (await RecommendAsync(rig.Officer, proposal, percent)).Status);
        var sent = await _h.PostAsync(rig.Hr, $"/api/hrm/comp/increment-proposals/{proposal}/review", new { decision = "send" }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        return await _h.PostAsync(rig.Approver, $"/api/wf/tasks/{await TaskOfAsync(sent)}/approve", new { comment = "ok" }, Ct);
    }

    // The basis component of the newest cycle of the employment's own company (each rig has one): a cycle another test makes at the same time is never taken.
    private async Task<decimal> BasicOfAsync(Guid employment) =>
        await _h.ScalarAsync<decimal>(
            "select l.amount from hrm.compensation_lines l join hrm.compensation_assignments a on a.id = l.assignment_id where a.employment_id = $1 and a.valid_to is null and l.component_id = (select c.basis_component_id from hrm.increment_cycles c where c.company_id = a.company_id order by c.created_at desc limit 1)",
            Ct, employment);

    [Fact]
    public async Task FR_HRM_CMP_02_a_cycle_makes_proposals_for_the_eligible_with_pay_recommends_reviews_approves_and_applies_them_as_revisions()
    {
        var rig = await RigAsync(secondPersonOnPay: false);
        var low = await HireAsync(rig, 100_000m);
        var high = await HireAsync(rig, 200_000m);
        var noPay = await HireAsync(rig, null);
        var cycle = await CycleAsync(rig, 50_000m, open: false);
        Assert.Equal("draft", (await _h.GetAsync(rig.Officer, $"{Cycles}/{cycle}", Ct)).Json.GetProperty("status").GetString());

        var preview = await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/generate", new { preview = true }, Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.increment_proposals where cycle_id = $1", Ct, cycle)); // a preview writes nothing
        Assert.Equal(2, preview.Json.GetProperty("added").GetInt32());
        Assert.Equal(noPay, preview.Json.GetProperty("skipped").EnumerateArray().Single().GetProperty("employmentId").GetGuid()); // no pay: listed, never guessed

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/move", new { action = "open" }, Ct)).Status);
        var made = await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/generate", new { }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var again = await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/generate", new { }, Ct);
        Assert.Equal(0, again.Json.GetProperty("added").GetInt32()); // people already in the cycle are left as they are
        var pLow = await ProposalOfAsync(cycle, low);
        var pHigh = await ProposalOfAsync(cycle, high);
        Assert.Equal("proposed", await StatusAsync(pLow));

        // The manager recommends a percentage; HR reviews and sends it to the payroll manager, who approves it.
        var rec = await RecommendAsync(rig.Officer, pLow, 10m);
        Assert.True(rec.Status == HttpStatusCode.OK, rec.Body);
        Assert.Equal(110_000m, rec.Json.GetProperty("proposedAmount").GetDecimal());
        Assert.Equal("recommended", await StatusAsync(pLow));
        Assert.Equal(HttpStatusCode.OK, (await ThroughApprovalAsync(rig, pHigh, 5m)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ThroughApprovalAsync(rig, pLow, 10m)).Status);
        Assert.Equal("approved", await StatusAsync(pLow));
        Assert.Equal("approved", await StatusAsync(pHigh));

        var position = (await _h.GetAsync(rig.Officer, $"{Cycles}/{cycle}", Ct)).Json.GetProperty("budget");
        Assert.Equal(20_000m, position.GetProperty("committed").GetDecimal()); // 10,000 + 10,000
        Assert.Equal(30_000m, position.GetProperty("left").GetDecimal());
        Assert.False(position.GetProperty("over").GetBoolean());

        // Applying needs the cycle finalized; then each raise is a compensation revision from the cycle's date, with the same structure and the other lines kept.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/apply", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/move", new { action = "review" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/move", new { action = "finalize" }, Ct)).Status);
        var applied = await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/apply", null, Ct);
        Assert.True(applied.Status == HttpStatusCode.OK, applied.Body);
        Assert.Equal(2, applied.Json.GetProperty("applied").GetInt32());
        Assert.Equal("applied", applied.Json.GetProperty("status").GetString());
        Assert.Equal(110_000m, await BasicOfAsync(low));
        Assert.Equal(210_000m, await BasicOfAsync(high));
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from hrm.compensation_assignments where employment_id = $1 and increment_proposal_id = $2 and valid_to is null", Ct, low, pLow));
        Assert.Equal("applied", await StatusAsync(pLow));
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from hrm.employment_events where employment_id = $1 and kind = 'salary_revision' and reason_code = 'increment'", Ct, low));
        Assert.Equal(Iso(Today.AddDays(-5)), Iso(await _h.ScalarAsync<DateOnly>("select valid_from from hrm.compensation_assignments where employment_id = $1 and valid_to is null", Ct, low)));
        Assert.Equal(2, await _h.ScalarAsync<int>("select count(*)::int from hrm.outbox_messages where event_type = 'hrm.increment.applied' and (payload ->> 'cycleId')::uuid = $1", Ct, cycle));
        Assert.Equal(2, await _h.ScalarAsync<int>("select count(*)::int from hrm.outbox_messages where event_type = 'hrm.compensation.changed' and (payload ->> 'backdated')::boolean and payload ->> 'reasonCode' = 'increment' and (payload ->> 'employmentId')::uuid = any($1)", Ct, new[] { low, high })); // S1.39a works out the arrears from this
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/apply", null, Ct)).Status); // nothing is applied twice
    }

    [Fact]
    public async Task S197_FR_HRM_CMP_02_the_shipped_HR_administrator_is_offered_the_components_makes_a_cycle_and_corrects_it()
    {
        var rig = await RigAsync(secondPersonOnPay: false);
        var list = await _h.GetAsync(rig.Hr, $"{Cycles}?companyId={rig.Company}", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Hr, $"/api/hrm/pay-components?companyId={rig.Company}", Ct)).Status); // HR may not read the set-up of pay
        var basis = list.Json.GetProperty("basisComponents").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == rig.Basic);
        Assert.Equal(2, basis.EnumerateObject().Count()); // the id and the code, nothing of its rules
        var made = await _h.PostAsync(rig.Hr, Cycles, new { companyId = rig.Company, name = "First", effectiveDate = Iso(Today), basisComponentId = rig.Basic, budgetAmount = 100.5m, eligibilityRule = new { conditions = Array.Empty<object>() } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var path = $"{Cycles}/{made.Json.GetProperty("id").GetGuid()}";
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(rig.Hr, path, new { name = "Second", effectiveDate = Iso(Today.AddDays(5)), budgetAmount = 200.1234m }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, path + "/move", new { action = "open" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(rig.Hr, path, new { name = "Third" }, Ct)).Status); // once open: the name and the budget only
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(rig.Hr, path, new { effectiveDate = Iso(Today) }, Ct)).Status);
        var now = await _h.GetAsync(rig.Hr, path, Ct);
        Assert.Equal("Third", now.Json.GetProperty("name").GetString());
        Assert.Equal(Iso(Today.AddDays(5)), now.Json.GetProperty("effectiveDate").GetString());
        Assert.Equal(200.1234m, now.Json.GetProperty("budget").GetProperty("amount").GetDecimal());

        // The payroll manager reads and applies cycles but makes none: no choices for them.
        Assert.Empty((await _h.GetAsync(rig.Approver, $"{Cycles}?companyId={rig.Company}", Ct)).Json.GetProperty("basisComponents").EnumerateArray());
    }

    /// <summary>B41 (G8, CR-236, R-3318): the page can only send what the server names, so the shipped HR administrator is told the review cycles and the ratings their form can give.</summary>
    [Fact]
    public async Task G8_FR_HRM_CMP_02_FR_HRM_PRF_09_the_shipped_HR_administrator_names_who_takes_part_the_review_and_a_percentage_for_each_rating()
    {
        var rig = await RigAsync(secondPersonOnPay: false);
        var reviews = await Performance.ReviewRig.CreateAsync(_h, 0, 0, ["manager"]);
        var place = await _h.ScalarAsync<Guid>("select org_unit_id from hrm.employment_assignments a join hrm.employments e on e.id = a.employment_id where e.company_id = $1 limit 1", Ct, reviews.Company);
        var basic = await _h.PostAsync(rig.Officer, "/api/hrm/pay-components", new
        {
            companyId = reviews.Company, code = Code("B"), nameI18n = new { en = "Basic", ur = "بنیادی" }, kind = "earning", payslipOrder = 1, isRecurring = true,
            version = new { validFrom = Iso(Today.AddYears(-2)), method = "fixed", proRataRule = "none", statutoryFlags = new { } },
        }, Ct);
        Assert.True(basic.Status == HttpStatusCode.Created, basic.Body);

        var list = await _h.GetAsync(rig.Hr, $"{Cycles}?companyId={reviews.Company}", Ct);
        var choice = list.Json.GetProperty("reviewCycles").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == reviews.Cycle);
        Assert.Equal(["id", "name", "ratings"], choice.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)); // nothing of a person or of a review
        var ratings = choice.GetProperty("ratings").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Equal(["1", "2", "3", "4", "5"], ratings);

        var made = await _h.PostAsync(rig.Hr, Cycles, new
        {
            companyId = reviews.Company, name = "By rating", effectiveDate = Iso(Today), basisComponentId = basic.Json.GetProperty("id").GetGuid(), reviewCycleId = reviews.Cycle,
            eligibilityRule = new { conditions = new[] { new { attribute = "unit", @operator = "in", values = new[] { place } } } }, guidelines = new { ratings = ratings.Select((x, i) => new { rating = x, percent = i * 2.5m }) },
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var now = (await _h.GetAsync(rig.Hr, $"{Cycles}/{made.Json.GetProperty("id").GetGuid()}", Ct)).Json;
        Assert.Equal(reviews.Cycle, now.GetProperty("reviewCycleId").GetGuid());
        Assert.Equal(place.ToString(), now.GetProperty("eligibilityRule").GetProperty("conditions")[0].GetProperty("values")[0].GetString());
        Assert.Equal(10m, now.GetProperty("guidelines").GetProperty("ratings")[4].GetProperty("percent").GetDecimal());

        // The payroll manager applies rounds but makes none: no choices for them.
        Assert.Empty((await _h.GetAsync(rig.Approver, $"{Cycles}?companyId={reviews.Company}", Ct)).Json.GetProperty("reviewCycles").EnumerateArray());
    }

    /// <summary>
    /// B162 (G34, CR-262; R-3871, R-3872): after a calibration from 4 to 3 the person's page, the list of outcomes and a raise nobody has recommended yet work with the 3; the review's own rating stays, and so does a raise somebody decided on, whose
    /// line says that the rating is another one now.
    /// </summary>
    [Fact]
    public async Task G34_FR_HRM_PRF_05_FR_HRM_PRF_09_FR_HRM_CMP_02_a_calibration_reaches_the_person_the_outcomes_and_the_raises_that_wait()
    {
        var rig = await RigAsync(secondPersonOnPay: false);
        var reviews = await Performance.ReviewRig.CreateAsync(_h, 0, 0, ["self", "manager"]);
        await SettingAsync(rig.Admin, rig.Admin2, reviews.Company, "hrm.pay.change_approval", false);
        const string P = Performance.ReviewRig.P;
        var bands = new { rules = new object[] { new { minScore = 1, maxScore = 2.99, suggestion = "none" }, new { minScore = 3, maxScore = 5, suggestion = "increment" } } };
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(reviews.Hr, $"{P}/cycles/{reviews.Cycle}/outcome-rules", bands, Ct)).Status);
        var participant = await reviews.ParticipantOfAsync(reviews.Subject);
        await reviews.SignedOffAsync(participant); // the review's own rating is "4"

        var basic = await _h.PostAsync(rig.Officer, "/api/hrm/pay-components", new
        {
            companyId = reviews.Company, code = Code("B"), nameI18n = new { en = "Basic", ur = "بنیادی" }, kind = "earning", payslipOrder = 1, isRecurring = true,
            version = new { validFrom = Iso(Today.AddYears(-2)), method = "fixed", proRataRule = "none", statutoryFlags = new { } },
        }, Ct);
        var basicId = basic.Json.GetProperty("id").GetGuid();
        var structureId = (await _h.PostAsync(rig.Officer, "/api/hrm/salary-structures", new { companyId = reviews.Company, code = Code("S"), nameI18n = new { en = "Structure", ur = "ڈھانچہ" } }, Ct)).Json.GetProperty("id").GetGuid();
        var set = await _h.PutAsync(rig.Officer, "/api/hrm/salary-structures/" + structureId, new
        {
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.salary_structures where id = $1", Ct, structureId),
            components = new { validFrom = Iso(Today.AddYears(-1)), items = new[] { new { componentId = basicId, evaluationOrder = 1, defaultAmount = (decimal?)null, defaultPercent = (decimal?)null, isMandatory = true } } },
        }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var pay = await _h.PostAsync(rig.Officer, $"{Employments}/{reviews.Subject.Employment}/compensation", new { structureId, validFrom = Iso(Today.AddDays(-300)), reasonCode = "initial_pay", lines = new[] { new { componentId = basicId, amount = 50_000m } } }, Ct);
        Assert.True(pay.Status == HttpStatusCode.Created, pay.Body);

        async Task<(Guid Cycle, Guid Proposal)> RoundAsync(Guid? by = null)
        {
            var who = by ?? reviews.Hr;
            var made = await _h.PostAsync(who, Cycles, new
            {
                companyId = reviews.Company, name = Code("Round"), effectiveDate = Iso(Today.AddDays(-5)), basisComponentId = basicId, reviewCycleId = reviews.Cycle,
                eligibilityRule = new { conditions = Array.Empty<object>() }, guidelines = new { ratings = new[] { new { rating = "3", percent = 5 }, new { rating = "4", percent = 8 }, new { rating = "5", percent = 9 } } },
            }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            var id = made.Json.GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(who, $"{Cycles}/{id}/move", new { action = "open" }, Ct)).Status);
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(who, $"{Cycles}/{id}/generate", new { }, Ct)).Status);
            return (id, await ProposalOfAsync(id, reviews.Subject.Employment));
        }

        async Task<JsonElement> LineAsync((Guid Cycle, Guid Proposal) round) =>
            (await _h.GetAsync(reviews.Hr, $"{Cycles}/{round.Cycle}/proposals", Ct)).Json.GetProperty("proposals").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == round.Proposal);

        var (waiting, decided) = (await RoundAsync(), await RoundAsync());
        foreach (var round in new[] { waiting, decided })
        {
            var line = await LineAsync(round);
            Assert.Equal(("4", 8m), (line.GetProperty("rating").GetString(), line.GetProperty("suggestedPercent").GetDecimal()));
            Assert.Equal(JsonValueKind.Null, line.GetProperty("ratingInForce").ValueKind);
        }

        Assert.Equal(HttpStatusCode.OK, (await RecommendAsync(rig.Officer, decided.Proposal, 8m)).Status);

        var asked = await _h.PostAsync(reviews.Hr, $"{P}/cycles/{reviews.Cycle}/calibration/adjustments", new { participantId = participant, newRating = "3", reason = "Compared with the other units" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var before = (await _h.GetAsync(reviews.Subject.User, $"{P}/participants/{participant}/results", Ct)).Json.GetProperty("final");
        Assert.Equal("4", before.GetProperty("inForce").GetString()); // a waiting calibration counts for nothing
        var task = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending'", Ct, asked.Json.GetProperty("adjustmentId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(reviews.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct)).Status);

        // The person: both ratings, never why.
        var own = await _h.GetAsync(reviews.Subject.User, $"{P}/participants/{participant}/results", Ct);
        Assert.Equal(("4", "3"), (own.Json.GetProperty("final").GetProperty("rating").GetString(), own.Json.GetProperty("final").GetProperty("inForce").GetString()));
        Assert.DoesNotContain("Compared with", own.Body, StringComparison.Ordinal);
        Web.WebAnswers.Same("review-calibrated", own.Json, "status");

        // The list of outcomes: read at the rating in force; the review's own rating and score stand beside it.
        var outcomes = await _h.GetAsync(reviews.Hr, $"{P}/cycles/{reviews.Cycle}/outcomes", Ct);
        var outcome = outcomes.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("participantId").GetGuid() == participant);
        Assert.Equal(("4", "3", "increment"), (outcome.GetProperty("finalRating").GetString(), outcome.GetProperty("ratingInForce").GetString(), outcome.GetProperty("suggestion").GetString()));
        Web.WebAnswers.Same("review-outcomes", outcomes.Json, "suggestion");
        Assert.Equal("4", await _h.ScalarAsync<string>("select final_rating from hrm.review_participants where id = $1", Ct, participant));

        // The raises: the event reaches the one that waits; the one decided on keeps its rating and says that it is another one now.
        await using var jobs = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var provider = jobs.Provider(); // the rig disposes it
        var dispatcher = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Kernel.Infrastructure.Jobs.EventDispatcher>(provider);
        for (var i = 0; i < 30 && (await LineAsync(waiting)).GetProperty("rating").GetString() != "3"; i++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }

        var after = await LineAsync(waiting);
        Assert.Equal(("3", 5m), (after.GetProperty("rating").GetString(), after.GetProperty("suggestedPercent").GetDecimal()));
        Assert.Equal(JsonValueKind.Null, after.GetProperty("ratingInForce").ValueKind);
        var kept = await LineAsync(decided);
        Assert.Equal(("4", 8m, "3", 8m), (kept.GetProperty("rating").GetString(), kept.GetProperty("suggestedPercent").GetDecimal(), kept.GetProperty("ratingInForce").GetString(), kept.GetProperty("proposedPercent").GetDecimal()));

        // A round made afterwards starts from the rating in force.
        Assert.Equal("3", (await LineAsync(await RoundAsync())).GetProperty("rating").GetString());

        // R-3882: a round made by somebody who may not read what reviews gave has no ratings, neither in the list nor after the calibration; whoever may read them adds people again and it takes them.
        var maker = await _h.UserAsync(Ct);
        await _h.AssignAsync(maker, await _h.RoleAsync(Ct, [.. Permissions, "hrm.review_cycles.read"], [("*", "all")], [("*", "class:salary", "editable")]), null, Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(maker, $"{P}/cycles/{reviews.Cycle}/outcomes", Ct)).Status);
        var blind = await RoundAsync(maker);
        async Task NothingAsync()
        {
            foreach (var reader in new[] { maker, reviews.Hr })
            {
                var line = (await _h.GetAsync(reader, $"{Cycles}/{blind.Cycle}/proposals", Ct)).Json.GetProperty("proposals").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == blind.Proposal);
                Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null), (line.GetProperty("rating").ValueKind, line.GetProperty("ratingInForce").ValueKind, line.GetProperty("suggestedPercent").ValueKind));
            }
        }

        await NothingAsync();
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        var again = await _h.PostAsync(reviews.Hr, $"{P}/cycles/{reviews.Cycle}/calibration/adjustments", new { participantId = participant, newRating = "5", reason = "Compared once more" }, Ct);
        Assert.True(again.Status == HttpStatusCode.Accepted, again.Body);
        var next = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending'", Ct, again.Json.GetProperty("adjustmentId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(reviews.Approver, $"/api/wf/tasks/{next}/approve", new { comment = "ok" }, Ct)).Status);
        for (var i = 0; i < 30 && (await LineAsync(waiting)).GetProperty("rating").GetString() != "5"; i++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }

        Assert.Equal("5", (await LineAsync(waiting)).GetProperty("rating").GetString()); // the event was handled
        await NothingAsync();
        Assert.Equal(0, (await _h.PostAsync(maker, $"{Cycles}/{blind.Cycle}/generate", new { }, Ct)).Json.GetProperty("rated").GetInt32());
        await NothingAsync();
        Assert.Equal(1, (await _h.PostAsync(reviews.Hr, $"{Cycles}/{blind.Cycle}/generate", new { }, Ct)).Json.GetProperty("rated").GetInt32());
        var taken = await LineAsync(blind);
        Assert.Equal(("5", 9m, JsonValueKind.Null), (taken.GetProperty("rating").GetString(), taken.GetProperty("suggestedPercent").GetDecimal(), taken.GetProperty("ratingInForce").ValueKind));

        // Somebody who may not see the rating does not learn the one in force either.
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        var hidden = (await _h.GetAsync(auditor, $"{Cycles}/{decided.Cycle}/proposals", Ct)).Json.GetProperty("proposals").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == decided.Proposal);
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (hidden.GetProperty("rating").ValueKind, hidden.GetProperty("ratingInForce").ValueKind));
    }

    [Fact]
    public async Task FR_HRM_CMP_02_a_cycle_with_budget_100_and_raises_of_110_shows_the_overrun_and_blocks_approval_beyond_it_unless_an_exception_is_recorded()
    {
        var rig = await RigAsync(secondPersonOnPay: false);
        var first = await HireAsync(rig, 1_000m);
        var second = await HireAsync(rig, 1_000m);
        var cycle = await CycleAsync(rig, 100m);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/generate", new { }, Ct)).Status);
        var pFirst = await ProposalOfAsync(cycle, first);
        var pSecond = await ProposalOfAsync(cycle, second);
        Assert.Equal(HttpStatusCode.OK, (await RecommendAsync(rig.Officer, pFirst, 6m)).Status); // 60
        Assert.Equal(HttpStatusCode.OK, (await RecommendAsync(rig.Officer, pSecond, 5m)).Status); // 50
        var shown = (await _h.GetAsync(rig.Officer, $"{Cycles}/{cycle}", Ct)).Json.GetProperty("budget");
        Assert.Equal(110m, shown.GetProperty("recommended").GetDecimal());
        Assert.Equal(-10m, shown.GetProperty("left").GetDecimal());
        Assert.True(shown.GetProperty("over").GetBoolean());

        var one = await _h.PostAsync(rig.Hr, $"/api/hrm/comp/increment-proposals/{pFirst}/review", new { decision = "send" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, one.Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Approver, $"/api/wf/tasks/{await TaskOfAsync(one)}/approve", new { comment = "ok" }, Ct)).Status);
        var blocked = await _h.PostAsync(rig.Hr, $"/api/hrm/comp/increment-proposals/{pSecond}/review", new { decision = "send" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, blocked.Status);
        Assert.Equal("errors.hrm.comp.over_budget", blocked.Json.GetProperty("title").GetString());
        Assert.Equal("recommended", await StatusAsync(pSecond));

        // The exception is the approval of someone other than the maker of the cycle (FR-XM-32), with a reason.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(rig.Approver, $"{Cycles}/{cycle}/exception", new { }, Ct)).Status); // a reason is required
        var byMaker = await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/exception", new { reason = "market pressure" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, byMaker.Status); // the officer has no such permission and made the cycle
        var recorded = await _h.PostAsync(rig.Approver, $"{Cycles}/{cycle}/exception", new { reason = "market pressure" }, Ct);
        Assert.True(recorded.Status == HttpStatusCode.OK, recorded.Body);
        var sent = await _h.PostAsync(rig.Hr, $"/api/hrm/comp/increment-proposals/{pSecond}/review", new { decision = "send" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, sent.Status);
        Assert.True(sent.Json.GetProperty("overBudget").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Approver, $"/api/wf/tasks/{await TaskOfAsync(sent)}/approve", new { comment = "exception recorded" }, Ct)).Status);
        Assert.Equal("approved", await StatusAsync(pSecond));
    }

    [Fact]
    public async Task FR_HRM_CMP_02_while_pay_changes_wait_for_a_second_person_the_bulk_application_is_held_and_applies_when_that_person_agrees()
    {
        var rig = await RigAsync(secondPersonOnPay: false);
        var employment = await HireAsync(rig, 100_000m);
        await SettingAsync(rig.Admin, rig.Admin2, rig.Company, "hrm.pay.change_approval", true); // from now on every pay change waits for a second person
        var cycle = await CycleAsync(rig, null);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/generate", new { }, Ct)).Status);
        var proposal = await ProposalOfAsync(cycle, employment);
        Assert.Equal(HttpStatusCode.OK, (await ThroughApprovalAsync(rig, proposal, 10m)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/move", new { action = "review" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/move", new { action = "finalize" }, Ct)).Status);

        var held = await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/apply", null, Ct);
        Assert.True(held.Status == HttpStatusCode.OK, held.Body);
        Assert.Equal(1, held.Json.GetProperty("pending").GetInt32());
        Assert.Equal("approved", await StatusAsync(proposal)); // not applied until the second person agrees
        Assert.Equal(100_000m, await BasicOfAsync(employment));
        var requestId = held.Json.GetProperty("results").EnumerateArray().Single().GetProperty("requestId").GetGuid();

        // The one who applied cannot decide it; another payroll manager can.
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(rig.Officer, $"/api/iam/maker-checker-requests/{requestId}/approve", new { reason = "mine" }, Ct)).Status);
        var done = await _h.PostAsync(rig.Approver, $"/api/iam/maker-checker-requests/{requestId}/approve", new { reason = "agreed" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal("applied", await StatusAsync(proposal));
        Assert.Equal(110_000m, await BasicOfAsync(employment));
        Assert.Equal("applied", await _h.ScalarAsync<string>("select status from hrm.increment_cycles where id = $1", Ct, cycle));
    }

    [Fact]
    public async Task FR_HRM_CMP_02_a_raise_is_not_applied_blindly_when_the_pay_changed_after_the_proposal_was_made()
    {
        var rig = await RigAsync(secondPersonOnPay: false);
        var employment = await HireAsync(rig, 100_000m);
        var cycle = await CycleAsync(rig, null, Today.AddDays(-5));
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/generate", new { }, Ct)).Status);
        var proposal = await ProposalOfAsync(cycle, employment);
        Assert.Equal(HttpStatusCode.OK, (await ThroughApprovalAsync(rig, proposal, 10m)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/move", new { action = "review" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/move", new { action = "finalize" }, Ct)).Status);
        var other = await _h.PostAsync(rig.Officer, $"{Employments}/{employment}/compensation", new
        {
            structureId = rig.Structure, validFrom = Iso(Today.AddDays(-10)), reasonCode = "market_adjustment", lines = new[] { new { componentId = rig.Basic, amount = 120_000m } },
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, other.Status);
        var applied = await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/apply", null, Ct);
        Assert.Equal(1, applied.Json.GetProperty("failed").GetInt32());
        Assert.Equal("errors.hrm.comp.current_changed", applied.Json.GetProperty("results").EnumerateArray().Single().GetProperty("error").GetString());
        Assert.Equal("approved", await StatusAsync(proposal));
        Assert.Equal(120_000m, await BasicOfAsync(employment));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task FR_XM_32_nobody_recommends_reviews_or_approves_their_own_increment(bool elsewhere)
    {
        var rig = await RigAsync(secondPersonOnPay: false);
        var own = await HireAsync(rig, 100_000m);
        var hrOwn = await HireAsync(rig, 100_000m);
        await _h.LinkAsync(own, rig.Officer, elsewhere, Ct);
        await _h.LinkAsync(hrOwn, rig.Hr, elsewhere, Ct);
        var cycle = await CycleAsync(rig, null);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/generate", new { }, Ct)).Status);
        var mine = await ProposalOfAsync(cycle, own);
        var hrs = await ProposalOfAsync(cycle, hrOwn);

        var refused = await RecommendAsync(rig.Officer, mine, 10m);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal("proposed", await StatusAsync(mine));

        // Somebody else recommends it; the person it is about cannot send it to approval, nor can they approve it.
        Assert.Equal(HttpStatusCode.OK, (await RecommendAsync(rig.Hr, mine, 10m)).Status);
        Assert.Equal(HttpStatusCode.OK, (await RecommendAsync(rig.Officer, hrs, 10m)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Hr, $"/api/hrm/comp/increment-proposals/{hrs}/review", new { decision = "send" }, Ct)).Status);
        var sent = await _h.PostAsync(rig.Hr, $"/api/hrm/comp/increment-proposals/{mine}/review", new { decision = "send" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, sent.Status);
        var task = await TaskOfAsync(sent);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(rig.Officer, $"/api/wf/tasks/{task}/approve", new { comment = "my own raise" }, Ct)).Status); // the employee
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"/api/wf/tasks/{task}/approve", new { comment = "I reviewed it" }, Ct)).Status); // the reviewer
        Assert.Equal("hr_reviewed", await StatusAsync(mine));
    }

    /// <summary>R-614, R-2281 (S1.84a): the rating on a proposal is a copy of the review's final rating and as private: the line manager who wrote the review keeps it, the auditor does not see it, on the list and in the generated read.</summary>
    [Fact]
    public async Task R614_FR_HRM_PRF_FR_KRN_IAM_13_S184a_the_rating_on_a_proposal_follows_the_class_of_the_final_rating()
    {
        var rig = await RigAsync(secondPersonOnPay: false);
        var managerUser = await _h.UserAsync(Ct, null, "line_manager");
        var manager = await HireAsync(rig, 90_000m, managerUser);
        var employee = await HireAsync(rig, 50_000m);
        await _h.ExecAsync("update hrm.employment_assignments set manager_employment_id = $1 where employment_id = $2", Ct, manager, employee);
        var cycle = await CycleAsync(rig, null);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/generate", new { }, Ct)).Status);
        var proposal = await ProposalOfAsync(cycle, employee);
        await _h.ExecAsync("update hrm.increment_proposals set rating = 'Outstanding' where id = $1", Ct, proposal);

        async Task<string?> RatingAsync(Guid user)
        {
            var list = await _h.GetAsync(user, $"{Cycles}/{cycle}/proposals", Ct);
            Assert.True(list.Status == HttpStatusCode.OK, list.Body);
            return list.Json.GetProperty("proposals").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == proposal).GetProperty("rating").GetString();
        }

        var auditor = await _h.UserAsync(Ct, null, "auditor");
        Assert.Equal("Outstanding", await RatingAsync(rig.Hr));
        Assert.Null(await RatingAsync(auditor));
        var managers = await _h.GetAsync(managerUser, $"/api/hrm/increment-proposals/{proposal}", Ct); // the manager reads the team's proposals, not the cycle's list
        Assert.True(managers.Status == HttpStatusCode.OK, managers.Body);
        Assert.Equal("Outstanding", managers.Json.GetProperty("rating").GetString());
        var generated = await _h.GetAsync(auditor, $"/api/hrm/increment-proposals/{proposal}", Ct);
        Assert.True(generated.Status == HttpStatusCode.OK, generated.Body);
        Assert.False(generated.Json.TryGetProperty("rating", out _), generated.Body);
    }

    [Fact]
    public async Task GHR_06_without_the_salary_class_no_amount_is_shown_and_without_the_permission_nothing_is_reached()
    {
        var rig = await RigAsync(secondPersonOnPay: false);
        var employment = await HireAsync(rig, 100_000m);
        var cycle = await CycleAsync(rig, 10_000m);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/generate", new { }, Ct)).Status);

        var full = await _h.GetAsync(rig.Officer, $"{Cycles}/{cycle}/proposals", Ct);
        var fullRow = full.Json.GetProperty("proposals").EnumerateArray().Single(r => r.GetProperty("employmentId").GetGuid() == employment);
        Assert.Equal(100_000m, fullRow.GetProperty("currentAmount").GetDecimal());
        Assert.True((await _h.GetAsync(rig.Officer, $"{Cycles}/{cycle}", Ct)).Json.TryGetProperty("budget", out _));

        foreach (var reader in new[] { rig.Plain, await _h.MaskedAsync(rig.Plain, Ct) }) // S1.93 (R-2840): a masked amount is not shown either
        {
            var plain = await _h.GetAsync(reader, $"{Cycles}/{cycle}/proposals", Ct);
            Assert.Equal(HttpStatusCode.OK, plain.Status);
            var plainRow = plain.Json.GetProperty("proposals").EnumerateArray().Single(r => r.GetProperty("employmentId").GetGuid() == employment);
            Assert.False(plainRow.TryGetProperty("currentAmount", out _));
            Assert.False(plainRow.TryGetProperty("proposedAmount", out _));
            Assert.False(plain.Body.Contains("100000", StringComparison.Ordinal));
            Assert.False((await _h.GetAsync(reader, $"{Cycles}/{cycle}", Ct)).Json.TryGetProperty("budget", out _));
            var denied = await _h.PostAsync(reader, $"{Cycles}/{cycle}/generate", new { }, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, denied.Status); // a person who cannot edit salary data does not make the proposals
        }

        var nobody = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, $"{Cycles}?companyId={rig.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, $"{Cycles}/{cycle}/proposals", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(nobody, Cycles, new { companyId = rig.Company }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(nobody, $"{Cycles}/{cycle}/apply", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(nobody, $"/api/hrm/comp/increment-proposals/{Guid.NewGuid()}/recommend", new { proposedPercent = 1 }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_CMP_02_a_cycle_refuses_guidelines_that_are_not_percentages_by_rating_and_changes_only_while_it_is_still_a_draft()
    {
        var rig = await RigAsync(secondPersonOnPay: false);
        var bad = await _h.PostAsync(rig.Officer, Cycles, new
        {
            companyId = rig.Company, name = Code("Bad"), effectiveDate = Iso(Today), basisComponentId = rig.Basic,
            eligibilityRule = new { conditions = Array.Empty<object>() }, guidelines = new { ratings = new[] { new { rating = "A", percent = -3 } } },
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        var cycle = await CycleAsync(rig, 1_000m, open: false);
        var renamed = await _h.PutAsync(rig.Officer, $"{Cycles}/{cycle}", new { name = "Renamed", effectiveDate = Iso(Today.AddDays(-2)) }, Ct);
        Assert.True(renamed.Status == HttpStatusCode.OK, renamed.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/move", new { action = "open" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(rig.Officer, $"{Cycles}/{cycle}", new { effectiveDate = Iso(Today) }, Ct)).Status); // the date is what the proposals were made from
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(rig.Officer, $"{Cycles}/{cycle}", new { budgetAmount = 2_000m }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/move", new { action = "finalize" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/move", new { action = "close" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Officer, $"{Cycles}/{cycle}/generate", new { }, Ct)).Status);
    }
}
