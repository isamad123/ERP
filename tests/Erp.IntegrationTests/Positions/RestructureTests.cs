#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Workflow;

namespace Erp.IntegrationTests.Positions;

/// <summary>
/// The restructure tool (slice S1.73a instalment 2; FR-HRM-POS-05, R-959, FR-XM-32) through the real API pipeline, the real access engine, the real approval engine and a real
/// PostgreSQL: a draft of steps with its impact, approval by a second person (never one it moves), and one atomic publish through the position and employment services.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class RestructureTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Restructures = "/api/hrm/restructures";
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    private sealed record Org(Guid Company, (Guid OrgUnit, Guid Branch) Place, Guid SecondUnit);

    /// <summary>A company on the position model whose transfers need no approval per person, with a second unit.</summary>
    private async Task<Org> OrgAsync(bool perPersonApproval = false)
    {
        var company = await _h.CompanyAsync(Ct);
        var place = await _h.PlaceAsync(company, Ct);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var second = await _h.UserAsync(Ct, null, "tenant_admin");
        var model = await _h.PutAsync(admin, "/api/cfg/settings/hrm.org.model", new { layer = "company", scopeId = company, value = "position", reason = "test" }, Ct);
        Assert.True(model.Status == HttpStatusCode.OK, model.Body);
        if (!perPersonApproval)
        {
            var held = await _h.PutAsync(admin, "/api/cfg/settings/hrm.employment_events.approval_kinds", new { layer = "company", scopeId = company, value = Array.Empty<string>(), reason = "test" }, Ct);
            Assert.Equal(HttpStatusCode.Accepted, held.Status);
            Assert.True((await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status == HttpStatusCode.OK);
        }

        var unit = (Guid)(await _h.RowAsync("org.org_units", company, null, Ct))["id"]!;
        return new Org(company, place, unit);
    }

    private async Task<Guid> PositionAsync(Guid user, Org o, string code, decimal fte, Guid? reportsTo = null)
    {
        var made = await _h.PostAsync(user, "/api/hrm/positions", new { companyId = o.Company, positionCode = code, title = "Title " + code, orgUnitId = o.Place.OrgUnit, budgetedFte = fte, reportsToPositionId = reportsTo, validFrom = Iso(Today.AddDays(-365)) }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<Guid> HireInAsync(Guid user, Org o, Guid position)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var made = await _h.PostAsync(user, "/api/hrm/employments", new
        {
            personId = person, companyId = o.Company, employeeType = "permanent", joiningDate = Iso(Today.AddDays(-100)),
            assignment = new { orgUnitId = o.Place.OrgUnit, branchId = o.Place.Branch, title = "Officer", positionId = position },
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<Guid> DraftAsync(Guid user, Org o, object[] steps, int daysAhead = 0)
    {
        var made = await _h.PostAsync(user, Restructures, new { companyId = o.Company, name = "Reorganisation " + Guid.NewGuid().ToString("N")[..6], effectiveDate = Iso(Today.AddDays(daysAhead)), reasonCode = "business_need", reason = "Test" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        var put = await _h.PutAsync(user, $"{Restructures}/{id}/steps", new { steps }, Ct);
        Assert.True(put.Status == HttpStatusCode.OK, put.Body);
        return id;
    }

    private static object Step(string kind, object plan) => new { kind, plan };

    private async Task<string> StatusAsync(Guid id) => await _h.ScalarAsync<string>("select status from hrm.restructures where id = $1", Ct, id);

    private async Task ApprovedAsync(Guid maker, Guid approver, Guid id, params Guid[] affectedUsers)
    {
        var submitted = await _h.PostAsync(maker, $"{Restructures}/{id}/submit", new { }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, submitted.Status);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, submitted.Json.GetProperty("instanceId").GetGuid());
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(maker, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status); // FR-XM-32
        foreach (var user in affectedUsers)
        {
            Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(user, $"/api/wf/tasks/{task}/approve", new { comment = "about me" }, Ct)).Status); // somebody it moves
        }

        var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("approved", await StatusAsync(id));
    }

    private Task<long> HoldersAsync(Guid company, string code) => _h.ScalarAsync<long>("""
        select count(*) from hrm.employment_assignments a join hrm.positions p on p.id = a.position_id
        where a.company_id = $1 and p.position_code_lower = lower($2) and a.valid_from <= $3 and (a.valid_to is null or a.valid_to > $3)
        """, Ct, company, code, Today);

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-03")]
    public async Task FR_ADM_USR_03_S199_a_reorganisation_that_was_sent_back_is_ended_by_a_cancel()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var o = await OrgAsync();
        await PositionAsync(hr, o, "SB-A", 1m);
        await PositionAsync(hr, o, "SB-B", 1m);
        var id = await DraftAsync(hr, o, [Step("merge", new { from = "SB-A", into = "SB-B", addBudget = true })]);
        var sent = await _h.PostAsync(hr, $"{Restructures}/{id}/submit", new { }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        await ReturnedRequestSupport.ReturnThenCancelAsync(_h, approver, sent.Json.GetProperty("instanceId").GetGuid(), Ct);
        Assert.Equal("cancelled", await StatusAsync(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task FR_HRM_POS_05_a_merge_with_a_move_shows_its_impact_is_approved_by_somebody_else_and_publishes_atomically(bool elsewhere)
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var moved = await _h.UserAsync(Ct, null, "hr_admin");
        var o = await OrgAsync();
        var a = await PositionAsync(hr, o, "RS-A", 2m);
        await PositionAsync(hr, o, "RS-B", 1m);
        await PositionAsync(hr, o, "RS-C", 1m, reportsTo: a);
        var e1 = await HireInAsync(hr, o, a);
        var e2 = await HireInAsync(hr, o, a);
        await _h.LinkAsync(e1, moved, elsewhere, Ct);

        // The merge alone leaves C reporting to a position that is closed: the impact lists it (information, it does not stop the publish).
        var id = await DraftAsync(hr, o, [Step("merge", new { from = "RS-A", into = "RS-B", addBudget = true })]);
        var impact = await _h.GetAsync(hr, $"{Restructures}/{id}/impact", Ct);
        Assert.True(impact.Status == HttpStatusCode.OK, impact.Body);
        var view = impact.Json.GetProperty("impact");
        Assert.Equal("RS-C", view.GetProperty("brokenLines")[0].GetProperty("position").GetString());
        var b = view.GetProperty("positions").EnumerateArray().First(p => p.GetProperty("code").GetString() == "RS-B");
        Assert.Equal((1m, 0m, 3m, 2m), (b.GetProperty("budgetBefore").GetDecimal(), b.GetProperty("filledBefore").GetDecimal(), b.GetProperty("budgetAfter").GetDecimal(), b.GetProperty("filledAfter").GetDecimal()));
        Assert.True(view.GetProperty("canPublish").GetBoolean());

        // Adding the move fixes the line; replacing the steps is allowed while it is a draft.
        var steps = new[] { Step("merge", new { from = "RS-A", into = "RS-B", addBudget = true }), Step("move", new { position = "RS-C", reportsToPosition = "RS-B" }) };
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(hr, $"{Restructures}/{id}/steps", new { steps }, Ct)).Status);
        Assert.Empty((await _h.GetAsync(hr, $"{Restructures}/{id}/impact", Ct)).Json.GetProperty("impact").GetProperty("brokenLines").EnumerateArray());
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.restructure_steps where restructure_id = $1", Ct, id));

        // Nothing is written before approval and publication; the requester and the person it moves cannot approve.
        Assert.Equal("errors.hrm.restructure.not_approved", (await _h.PostAsync(hr, $"{Restructures}/{id}/publish", new { }, Ct)).Text("title"));
        Assert.Equal(2L, await HoldersAsync(o.Company, "RS-A"));
        await ApprovedAsync(hr, approver, id, moved);

        // Once it has left draft the steps cannot be replaced, and the database never deletes it.
        Assert.Equal("errors.hrm.restructure.not_draft", (await _h.PutAsync(hr, $"{Restructures}/{id}/steps", new { steps }, Ct)).Text("title"));
        var stepEdit = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("delete from hrm.restructure_steps where restructure_id = $1", Ct, id));
        Assert.Equal("ck_restructures_fixed", stepEdit.ConstraintName);

        var published = await _h.PostAsync(hr, $"{Restructures}/{id}/publish", new { }, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        Assert.Equal("published", published.Text("status"));
        Assert.Equal(0L, await HoldersAsync(o.Company, "RS-A"));
        Assert.Equal(2L, await HoldersAsync(o.Company, "RS-B"));
        Assert.Equal("closed", await _h.ScalarAsync<string>("select status from hrm.positions where position_code_lower = 'rs-a' and company_id = $1 order by valid_from desc limit 1", Ct, o.Company));
        Assert.Equal(3m, await _h.ScalarAsync<decimal>("select budgeted_fte from hrm.positions where position_code_lower = 'rs-b' and company_id = $1 and valid_to is null", Ct, o.Company));
        Assert.True(await _h.ScalarAsync<bool>("select exists (select 1 from hrm.positions c join hrm.positions p on p.id = c.reports_to_position_id where c.company_id = $1 and c.position_code_lower = 'rs-c' and c.valid_to is null and p.position_code_lower = 'rs-b')", Ct, o.Company));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where notes = $1 and kind = 'transfer'", Ct, "restructure:" + id.ToString("N")));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.restructure.published' and aggregate_id = $1", Ct, id));
        Assert.Equal("errors.hrm.restructure.not_approved", (await _h.PostAsync(hr, $"{Restructures}/{id}/publish", new { }, Ct)).Text("title")); // once only
        _ = e2;
    }

    [Fact]
    public async Task FR_HRM_POS_05_a_split_makes_new_positions_with_the_named_people_and_a_reassignment_moves_people_between_positions()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var o = await OrgAsync();
        var s = await PositionAsync(hr, o, "SP-S", 3m);
        var s1 = await HireInAsync(hr, o, s);
        var s2 = await HireInAsync(hr, o, s);
        var s3 = await HireInAsync(hr, o, s);
        var r1 = await PositionAsync(hr, o, "SP-R1", 1m);
        await PositionAsync(hr, o, "SP-R2", 2m);
        var worker = await HireInAsync(hr, o, r1);

        var id = await DraftAsync(hr, o, [
            Step("split", new { from = "SP-S", remainingFte = 1, parts = new[] { new { code = "SP-N", title = "North desk", orgUnitId = o.SecondUnit, budgetedFte = 2, holders = new[] { s2, s3 } } } }),
            Step("reassign", new { to = "SP-R2", employmentIds = new[] { worker } }),
        ]);
        var impact = (await _h.GetAsync(hr, $"{Restructures}/{id}/impact", Ct)).Json.GetProperty("impact");
        Assert.True(impact.GetProperty("canPublish").GetBoolean(), impact.ToString());
        var north = impact.GetProperty("positions").EnumerateArray().First(p => p.GetProperty("code").GetString() == "SP-N");
        Assert.True(north.GetProperty("isNew").GetBoolean());
        Assert.Equal(2m, north.GetProperty("filledAfter").GetDecimal());

        await ApprovedAsync(hr, approver, id);
        var published = await _h.PostAsync(hr, $"{Restructures}/{id}/publish", new { }, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        Assert.Equal(2L, await HoldersAsync(o.Company, "SP-N"));
        Assert.Equal(1L, await HoldersAsync(o.Company, "SP-S"));
        Assert.Equal(1L, await HoldersAsync(o.Company, "SP-R2"));
        Assert.Equal(0L, await HoldersAsync(o.Company, "SP-R1"));
        Assert.Equal(1m, await _h.ScalarAsync<decimal>("select budgeted_fte from hrm.positions where position_code_lower = 'sp-s' and company_id = $1 and valid_to is null", Ct, o.Company));
        Assert.Equal("North desk", await _h.ScalarAsync<string>("select title from hrm.positions where position_code_lower = 'sp-n' and company_id = $1", Ct, o.Company));
        _ = s1;
    }

    /// <summary>R-2207: a restructure that moves a position with its holders to another unit takes the cost split made at their hire along; one HR entered stays.</summary>
    [Fact]
    public async Task FR_HRM_POS_05_FR_HRM_PAY_30_S183d_holders_moved_with_their_position_take_their_cost_split_along()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var o = await OrgAsync();
        var position = await PositionAsync(hr, o, "CS-A", 2m);
        var (follows, entered) = (await HireInAsync(hr, o, position), await HireInAsync(hr, o, position));
        var split = await _h.PostAsync(hr, $"/api/hrm/employments/{entered}/events", new
        {
            kind = "transfer", reasonCode = "business_need", effectiveDate = Iso(Today.AddDays(-50)), assignment = new { costAllocation = new[] { new { costCenterRef = "CC-1", percent = 100 } } },
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, entered),
        }, Ct);
        Assert.True(split.Status == HttpStatusCode.Created, split.Body);
        var id = await DraftAsync(hr, o, [Step("move", new { position = "CS-A", orgUnitId = o.SecondUnit, moveHolders = true })]);
        await ApprovedAsync(hr, approver, id);
        var published = await _h.PostAsync(hr, $"{Restructures}/{id}/publish", new { }, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);

        Task<string> NowAsync(Guid employment) => _h.ScalarAsync<string>(
            "select org_unit_id || '|' || coalesce(cost_allocation -> 0 ->> 'department', cost_allocation -> 0 ->> 'cost_center_ref') from hrm.employment_assignments where employment_id = $1 and valid_to is null", Ct, employment);
        Assert.Equal($"{o.SecondUnit}|{o.SecondUnit}", await NowAsync(follows));
        Assert.Equal($"{o.SecondUnit}|CC-1", await NowAsync(entered));
    }

    [Fact]
    public async Task FR_HRM_POS_05_a_step_that_cannot_run_at_publication_undoes_every_step_before_it()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var o = await OrgAsync();
        var other = await _h.CompanyAsync(Ct);
        var foreignUnit = (Guid)(await _h.RowAsync("org.org_units", other, null, Ct))["id"]!;
        await PositionAsync(hr, o, "AT-A", 1m);
        await PositionAsync(hr, o, "AT-B", 1m);
        await PositionAsync(hr, o, "AT-C", 1m);
        var person = await HireInAsync(hr, o, await _h.ScalarAsync<Guid>("select id from hrm.positions where position_code_lower = 'at-a' and company_id = $1", Ct, o.Company));

        // The first step is fine; the second moves a position into a unit of another company, which the position rules refuse only when it is written.
        var id = await DraftAsync(hr, o, [Step("merge", new { from = "AT-A", into = "AT-B", addBudget = true }), Step("move", new { position = "AT-C", orgUnitId = foreignUnit })]);
        await ApprovedAsync(hr, approver, id);
        var failed = await _h.PostAsync(hr, $"{Restructures}/{id}/publish", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, failed.Status);
        Assert.Equal("errors.hrm.restructure.step_failed", failed.Text("title"));
        Assert.Equal(2, failed.Json.GetProperty("step").GetInt32());
        Assert.Equal("approved", await StatusAsync(id)); // still approved: nothing was published

        // Nothing of the merge is left: the person is where they were, the source is not closed, the target keeps its budget.
        Assert.Equal(1L, await HoldersAsync(o.Company, "AT-A"));
        Assert.Equal(0L, await HoldersAsync(o.Company, "AT-B"));
        Assert.Equal("open", await _h.ScalarAsync<string>("select status from hrm.positions where position_code_lower = 'at-a' and company_id = $1 and valid_to is null", Ct, o.Company));
        Assert.Equal(1m, await _h.ScalarAsync<decimal>("select budgeted_fte from hrm.positions where position_code_lower = 'at-b' and company_id = $1 and valid_to is null", Ct, o.Company));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where employment_id = $1 and notes = $2", Ct, person, "restructure:" + id.ToString("N")));
    }

    [Fact]
    public async Task FR_HRM_POS_05_the_draft_is_checked_the_date_cannot_be_past_and_moving_people_is_submitted_under_the_restructures_own_approval()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var employee = await _h.UserAsync(Ct, null, "employee");
        var o = await OrgAsync(perPersonApproval: true);
        string? Err(Answer a, string field) => a.Json.GetProperty("errors").GetProperty(field)[0].GetString();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, Restructures, new { companyId = o.Company, name = "x", effectiveDate = Iso(Today), reasonCode = "business_need" }, Ct)).Status);
        Assert.Equal("errors.hrm.restructure.date_in_past", Err(await _h.PostAsync(hr, Restructures, new { companyId = o.Company, name = "x", effectiveDate = Iso(Today.AddDays(-1)), reasonCode = "business_need" }, Ct), "effectiveDate"));
        Assert.Equal("errors.hrm.field.unknown_code", Err(await _h.PostAsync(hr, Restructures, new { companyId = o.Company, name = "x", effectiveDate = Iso(Today), reasonCode = "no_such" }, Ct), "reasonCode"));

        var a = await PositionAsync(hr, o, "PA-A", 2m);
        await PositionAsync(hr, o, "PA-B", 2m);
        await HireInAsync(hr, o, a);
        var made = await _h.PostAsync(hr, Restructures, new { companyId = o.Company, name = "Reorganisation", effectiveDate = Iso(Today), reasonCode = "business_need" }, Ct);
        var id = made.Json.GetProperty("id").GetGuid();

        // A plan that is not valid, and a position that does not exist, are named by step.
        var bad = await _h.PutAsync(hr, $"{Restructures}/{id}/steps", new { steps = new object[] { new { kind = "merge", plan = new { from = "PA-A" } }, new { kind = "salary", plan = new { } } } }, Ct);
        Assert.Equal("errors.hrm.restructure.bad_plan", Err(bad, "steps[0]"));
        Assert.Equal("errors.hrm.restructure.bad_kind", Err(bad, "steps[1]"));
        Assert.Equal("errors.hrm.restructure.no_steps", (await _h.PostAsync(hr, $"{Restructures}/{id}/submit", new { }, Ct)).Text("title"));
        await _h.PutAsync(hr, $"{Restructures}/{id}/steps", new { steps = new[] { Step("merge", new { from = "PA-A", into = "PA-Z" }) } }, Ct);
        var blocked = await _h.PostAsync(hr, $"{Restructures}/{id}/submit", new { }, Ct);
        Assert.Equal("errors.hrm.restructure.blocked", blocked.Text("title"));
        Assert.Equal("errors.hrm.restructure.unknown_position", blocked.Json.GetProperty("impact").GetProperty("problems")[0].GetProperty("error").GetString());

        // A merge moves people by transfer; by default every transfer waits for its own approval per person, and the restructure's approval, which fixes the people it moves,
        // counts as theirs (review S1.73a M1, product owner ruling 2026-12-15, R-1350): it is submitted, not refused.
        await _h.PutAsync(hr, $"{Restructures}/{id}/steps", new { steps = new[] { Step("merge", new { from = "PA-A", into = "PA-B", addBudget = true }) } }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(hr, $"{Restructures}/{id}/submit", new { }, Ct)).Status);
        Assert.Equal(1, await _h.ScalarAsync<int>("select jsonb_array_length(approved_people) from hrm.restructures where id = $1", Ct, id));

        // A draft can be cancelled.
        var second = (await _h.PostAsync(hr, Restructures, new { companyId = o.Company, name = "Another", effectiveDate = Iso(Today), reasonCode = "business_need" }, Ct)).Json.GetProperty("id").GetGuid();
        Assert.Equal("cancelled", (await _h.PostAsync(hr, $"{Restructures}/{second}/cancel", new { }, Ct)).Text("status"));
        Assert.Equal("errors.hrm.restructure.not_draft", (await _h.PostAsync(hr, $"{Restructures}/{second}/submit", new { }, Ct)).Text("title"));
    }

    [Fact]
    public async Task S173a_M1_M4_FR_HRM_POS_05_the_approval_fixes_who_is_moved_a_person_placed_after_it_refuses_the_publication_and_the_people_approved_are_moved_without_a_hold()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var reader = await _h.UserAsync(Ct, null, "recruiter"); // reads positions, not restructures
        var o = await OrgAsync(perPersonApproval: true); // the default: every transfer waits for approval per person
        var from = await PositionAsync(hr, o, "M4-A", 6m);
        await PositionAsync(hr, o, "M4-B", 1m);
        var first = new[] { await HireInAsync(hr, o, from), await HireInAsync(hr, o, from) };
        var id = await DraftAsync(hr, o, [Step("merge", new { from = "M4-A", into = "M4-B", addBudget = true })]);
        await ApprovedAsync(hr, approver, id);

        // A person placed in the merged position after the approval was never shown to the approver: publication refuses and names them.
        var late = await HireInAsync(hr, o, from);
        var refused = await _h.PostAsync(hr, $"{Restructures}/{id}/publish", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("errors.hrm.restructure.changed_since_approval", refused.Text("title"));
        Assert.Contains(late.ToString(), refused.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3L, await HoldersAsync(o.Company, "M4-A")); // nothing was written
        Assert.Equal("approved", await StatusAsync(id));

        // A fresh restructure of the same merge is approved with the three, then published: each transfer is recorded at once under its approval, none held per person.
        await _h.PostAsync(hr, $"{Restructures}/{id}/cancel", new { }, Ct);
        var again = await DraftAsync(hr, o, [Step("merge", new { from = "M4-A", into = "M4-B", addBudget = true })]);
        await ApprovedAsync(hr, approver, again);
        var published = await _h.PostAsync(hr, $"{Restructures}/{again}/publish", new { }, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        Assert.Equal(3L, await HoldersAsync(o.Company, "M4-B"));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where notes = $1 and status = 'pending_approval'", Ct, "restructure:" + again.ToString("N")));
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where notes = $1 and kind = 'transfer'", Ct, "restructure:" + again.ToString("N")));
        Assert.Contains(first[0], await _h.ScalarAsync<Guid[]>("select array(select (jsonb_array_elements_text(approved_people))::uuid) from hrm.restructures where id = $1", Ct, again));

        // The approved people are fixed in the database once it left draft; a draft's impact needs the restructure read permission as well (review S1.73a L2).
        var edit = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.restructures set approved_people = '[]'::jsonb where id = $1", Ct, again));
        Assert.Equal("ck_restructures_fixed", edit.ConstraintName);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(reader, $"/api/hrm/positions?companyId={o.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(reader, $"{Restructures}/{again}/impact", Ct)).Status);
    }
}
