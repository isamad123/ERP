#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Workflow;

namespace Erp.IntegrationTests.Employments;

/// <summary>
/// Bulk update of employees' job details (slice S1.73a instalment 2; FR-HRM-EMP-12, R-955, FR-XM-32) through the real API pipeline, the real access engine, the real approval
/// engine and a real PostgreSQL: previewed as it is made, held for a second person (never one the batch changes), applied in chunks as employment events, rolled back by
/// corrective events with the people changed again since left alone and listed.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class BulkUpdateTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Employments = "/api/hrm/employments";
    private const string Bulk = "/api/hrm/bulk-updates";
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

    private async Task<(Guid Company, (Guid OrgUnit, Guid Branch) Place)> CompanyAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        return (company, await _h.PlaceAsync(company, Ct));
    }

    /// <summary>The kinds of change that wait for approval per person are emptied for the company (the setting asks a second administrator itself).</summary>
    private async Task NoPerPersonApprovalAsync(Guid company)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var second = await _h.UserAsync(Ct, null, "tenant_admin");
        var held = await _h.PutAsync(admin, "/api/cfg/settings/hrm.employment_events.approval_kinds", new { layer = "company", scopeId = company, value = Array.Empty<string>(), reason = "test" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, held.Status);
        var approved = await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    private async Task<Guid> HireAsync(Guid user, Guid company, (Guid OrgUnit, Guid Branch) place, string title = "Officer", string? joining = null, Guid? payGroup = null)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var made = await _h.PostAsync(user, Employments, EmploymentTestSupport.HireBody(company, place, person, joining: joining ?? Iso(Today.AddDays(-200)), title: title, payGroup: payGroup), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private Task<string> TitleAsync(Guid employment) => _h.ScalarAsync<string>("select title from hrm.employment_assignments where employment_id = $1 and valid_from <= $2 and (valid_to is null or valid_to > $2) order by valid_from desc limit 1", Ct, employment, Today);

    private Task<string> StatusAsync(Guid batch) => _h.ScalarAsync<string>("select status from hrm.bulk_updates where id = $1", Ct, batch);

    private object Request(Guid company, IEnumerable<Guid> ids, string field = "title", string? value = "Senior officer", bool? clear = null, string kind = "promotion", string reasonCode = "merit", int daysAgo = 10) => new
    {
        companyId = company,
        field,
        value,
        clear,
        kind,
        reasonCode,
        effectiveDate = Iso(Today.AddDays(-daysAgo)),
        reason = "Regrading of the officers",
        selection = new { mode = "list", ids },
    };

    private async Task<Guid> ApprovedAsync(Guid maker, Guid approver, Guid batch, Guid? alsoTry = null)
    {
        var submitted = await _h.PostAsync(maker, $"{Bulk}/{batch}/submit", new { }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, submitted.Status);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, submitted.Json.GetProperty("instanceId").GetGuid());
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(maker, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status); // FR-XM-32
        if (alsoTry is { } affected)
        {
            Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(affected, $"/api/wf/tasks/{task}/approve", new { comment = "about me" }, Ct)).Status); // somebody the batch changes
            Assert.Equal("pending_approval", await StatusAsync(batch));
        }

        var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("approved", await StatusAsync(batch));
        return task;
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-EMP-13")]
    public async Task FR_XM_32_FR_HRM_EMP_12_X4_a_bulk_update_of_one_employment_and_its_way_back_are_never_decided_by_the_person_through_another()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (approver, person) = (await _h.UserAsync(Ct, null, "hr_admin"), await _h.UserAsync(Ct, null, "hr_admin"));
        var (company, place) = await CompanyAsync();
        await NoPerPersonApprovalAsync(company);
        var employment = await HireAsync(hr, company, place);
        await _h.LinkAsync(employment, person, elsewhere: true, Ct);
        var made = await _h.PostAsync(hr, Bulk, Request(company, [employment]), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var batch = made.Json.GetProperty("id").GetGuid();
        await ApprovedAsync(hr, approver, batch, alsoTry: person);
        Assert.Equal("applied", (await _h.PostAsync(hr, $"{Bulk}/{batch}/apply", new { }, Ct)).Text("status"));
        var back = await _h.PostAsync(hr, $"{Bulk}/{batch}/rollback", new { reasonCode = "vacancy", effectiveDate = Iso(Today.AddDays(-1)) }, Ct);
        Assert.True(back.Status == HttpStatusCode.Accepted, back.Body);
        await _h.NotTheirsToDecideAsync(person, back.Json.GetProperty("instanceId").GetGuid(), Ct);
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-03")]
    public async Task FR_ADM_USR_03_S199_a_bulk_update_and_its_way_back_that_were_sent_back_are_ended_by_a_cancel()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync();
        await NoPerPersonApprovalAsync(company);
        var person = await HireAsync(hr, company, place);
        async Task<Guid> BatchAsync()
        {
            var made = await _h.PostAsync(hr, Bulk, Request(company, [person]), Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }

        var first = await BatchAsync();
        var sent = await _h.PostAsync(hr, $"{Bulk}/{first}/submit", new { }, Ct);
        await ReturnedRequestSupport.ReturnThenCancelAsync(_h, approver, sent.Json.GetProperty("instanceId").GetGuid(), Ct);
        Assert.Equal("cancelled", await StatusAsync(first));

        var second = await BatchAsync();
        await ApprovedAsync(hr, approver, second);
        Assert.Equal("applied", (await _h.PostAsync(hr, $"{Bulk}/{second}/apply", new { }, Ct)).Text("status"));
        var back = await _h.PostAsync(hr, $"{Bulk}/{second}/rollback", new { reasonCode = "vacancy", effectiveDate = Iso(Today.AddDays(-1)) }, Ct);
        Assert.True(back.Status == HttpStatusCode.Accepted, back.Body);
        await ReturnedRequestSupport.ReturnThenCancelAsync(_h, approver, back.Json.GetProperty("instanceId").GetGuid(), Ct);
        Assert.Equal("applied", await StatusAsync(second)); // what was applied stands
    }

    [Fact]
    public async Task FR_HRM_EMP_12_a_bulk_update_is_previewed_approved_by_somebody_else_applied_in_chunks_and_rolled_back_leaving_the_changed_since_alone()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var affected = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync();
        await NoPerPersonApprovalAsync(company);
        var e1 = await HireAsync(hr, company, place);
        var e2 = await HireAsync(hr, company, place);
        var e3 = await HireAsync(hr, company, place);
        var already = await HireAsync(hr, company, place, "Senior officer");
        var later = await HireAsync(hr, company, place, joining: Iso(Today.AddDays(10)));
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, affected, e2);

        // The preview: three will change, one already has the title, one joins after the day.
        var made = await _h.PostAsync(hr, Bulk, Request(company, [e1, e2, e3, already, later, Guid.CreateVersion7()]), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Equal("draft", made.Text("status"));
        Assert.Equal((3, 1, 1), (made.Json.GetProperty("planned").GetInt32(), made.Json.GetProperty("unchanged").GetInt32(), made.Json.GetProperty("blocked").GetInt32()));
        Assert.Equal("errors.hrm.bulk.item_before_joining", made.Json.GetProperty("blockedItems")[0].GetProperty("message").GetString());
        var items = await _h.GetAsync(hr, $"/api/hrm/bulk-update-items?bulkUpdateId={id}&limit=50", Ct);
        Assert.Equal(5, items.Json.GetProperty("items").GetArrayLength()); // the unknown id is not a person of the company
        Assert.Equal("Officer", items.Json.GetProperty("items").EnumerateArray().First(i => i.GetProperty("employmentId").GetGuid() == e1).GetProperty("oldValue").GetString());

        // Nothing changes before approval and application.
        Assert.Equal("errors.hrm.bulk.not_approved", (await _h.PostAsync(hr, $"{Bulk}/{id}/apply", new { }, Ct)).Text("title"));
        Assert.Equal("Officer", await TitleAsync(e1));
        await ApprovedAsync(hr, approver, id, alsoTry: affected);

        // Applied in chunks: each person gets an employment event; the batch is applied when nothing remains.
        var first = await _h.PostAsync(hr, $"{Bulk}/{id}/apply", new { limit = 2 }, Ct);
        Assert.True(first.Status == HttpStatusCode.OK, first.Body);
        Assert.Equal(1, first.Json.GetProperty("remaining").GetInt32());
        Assert.Equal("applying", first.Text("status"));
        var second = await _h.PostAsync(hr, $"{Bulk}/{id}/apply", new { limit = 2 }, Ct);
        Assert.Equal("applied", second.Text("status"));
        Assert.Equal(3, second.Json.GetProperty("applied").GetInt32());
        Assert.All(new[] { e1, e2, e3 }, async e => Assert.Equal("Senior officer", await TitleAsync(e)));
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where notes = $1 and kind = 'promotion'", Ct, "bulk:" + id.ToString("N")));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where employment_id = $1 and notes like 'bulk:%'", Ct, later)); // blocked: untouched
        Assert.Equal("errors.hrm.bulk.not_approved", (await _h.PostAsync(hr, $"{Bulk}/{id}/apply", new { }, Ct)).Text("title")); // nothing is applied twice
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.bulk_update.applied' and aggregate_id = $1", Ct, id));

        // One of the three is changed again by hand.
        var version = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, e3);
        var again = await _h.PostAsync(hr, $"{Employments}/{e3}/events", new { kind = "promotion", reasonCode = "merit", effectiveDate = Iso(Today.AddDays(-3)), assignment = new { title = "Lead officer" }, rowVersion = version }, Ct);
        Assert.True(again.Status == HttpStatusCode.Created, again.Body);

        // The rollback waits for a second person (review S1.73a M2), then puts the old title back for the two it still applies to and lists the third.
        Assert.Equal("errors.hrm.bulk.rollback_before_effective", (await _h.PostAsync(hr, $"{Bulk}/{id}/rollback", new { reasonCode = "vacancy", effectiveDate = Iso(Today.AddDays(-20)) }, Ct)).Json.GetProperty("errors").GetProperty("effectiveDate")[0].GetString());
        await RollbackApprovedAsync(hr, approver, id, Iso(Today.AddDays(-1)));
        Assert.Equal("Senior officer", await TitleAsync(e1)); // nothing changed before the rollback runs
        var rolled = await _h.PostAsync(hr, $"{Bulk}/{id}/rollback", new { }, Ct);
        Assert.True(rolled.Status == HttpStatusCode.OK, rolled.Body);
        Assert.Equal("rolled_back", rolled.Text("status"));
        Assert.Equal(2, rolled.Json.GetProperty("rolledBack").GetInt32());
        Assert.Equal(1, rolled.Json.GetProperty("changedSince").GetInt32());
        Assert.Equal("Officer", await TitleAsync(e1));
        Assert.Equal("Officer", await TitleAsync(e2));
        Assert.Equal("Lead officer", await TitleAsync(e3));
        Assert.Equal("changed_since", await _h.ScalarAsync<string>("select status from hrm.bulk_update_items where bulk_update_id = $1 and employment_id = $2", Ct, id, e3));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.bulk_update.rolled_back' and aggregate_id = $1", Ct, id));
    }

    [Fact]
    public async Task S173a_M1_FR_HRM_EMP_12_with_the_default_settings_a_kind_needing_approval_per_person_is_accepted_in_bulk_and_bad_requests_are_refused_with_the_field_they_concern()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var employee = await _h.UserAsync(Ct, null, "employee");
        var (company, place) = await CompanyAsync();
        var e1 = await HireAsync(hr, company, place);

        // With the default settings every assignment kind waits for its own approval per person; a batch of such a kind is accepted, because the batch's own approval by a
        // second person counts as each person's (product owner ruling 2026-12-15, R-1350; FR-XM-32 holds through the batch).
        var accepted = await _h.PostAsync(hr, Bulk, Request(company, [e1]), Ct);
        Assert.True(accepted.Status == HttpStatusCode.Created, accepted.Body);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, Bulk, Request(company, [e1]), Ct)).Status);

        string? Err(Answer a, string field) => a.Json.GetProperty("errors").GetProperty(field)[0].GetString();
        Assert.Equal("errors.hrm.bulk.unknown_field", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], field: "costAllocation", value: "[]"), Ct), "field"));
        Assert.Equal("errors.hrm.bulk.unknown_field", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], field: "basicSalary", value: "100"), Ct), "field"));
        Assert.Equal("errors.hrm.bulk.value_required", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], value: null), Ct), "value"));
        Assert.Equal("errors.hrm.bulk.bad_value", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], field: "gradeId", value: "nope"), Ct), "value"));
        Assert.Equal("errors.hrm.bulk.not_clearable", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], clear: true, value: null), Ct), "clear")); // a title cannot be emptied
        Assert.Equal("errors.hrm.bulk.bad_kind", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], kind: "salary_revision"), Ct), "kind"));
        Assert.Equal("errors.hrm.field.unknown_code", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], reasonCode: "no_such_reason"), Ct), "reasonCode"));
        Assert.Equal("errors.hrm.bulk.too_many", Err(await _h.PostAsync(hr, Bulk, Request(company, Enumerable.Range(0, 5001).Select(_ => Guid.CreateVersion7())), Ct), "selection"));
        Assert.Equal("errors.hrm.bulk.none_selected", Err(await _h.PostAsync(hr, Bulk, new { companyId = company, field = "title", value = "x", kind = "promotion", reasonCode = "merit", effectiveDate = Iso(Today.AddDays(-5)), selection = new { mode = "filter", filter = new { } } }, Ct), "selection"));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.bulk_updates where company_id = $1", Ct, company)); // nothing but the accepted batch was saved
    }

    /// <summary>Asks for the rollback, checks that the requester and the batch's maker cannot approve it, and approves it as <paramref name="approver"/>.</summary>
    private async Task RollbackApprovedAsync(Guid requester, Guid approver, Guid batch, string effectiveDate, Guid? maker = null)
    {
        var asked = await _h.PostAsync(requester, $"{Bulk}/{batch}/rollback", new { reasonCode = "vacancy", effectiveDate }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal("rollback_pending", await StatusAsync(batch));
        Assert.Equal("errors.hrm.bulk.rollback_waiting", (await _h.PostAsync(requester, $"{Bulk}/{batch}/rollback", new { }, Ct)).Text("title"));
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, asked.Json.GetProperty("instanceId").GetGuid());
        foreach (var never in new[] { requester, maker ?? requester })
        {
            Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(never, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status); // FR-XM-32
        }

        var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("rollback_approved", await StatusAsync(batch));
    }

    [Fact]
    public async Task S173a_M1_M2_FR_XM_32_a_batch_approved_by_a_second_person_applies_each_change_without_a_hold_but_leaves_whoever_was_changed_since_the_draft_and_its_rollback_restores_the_value_replaced()
    {
        var maker = await _h.UserAsync(Ct, null, "hr_admin");
        var submitter = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync(); // the default settings: promotions wait for approval per person
        var bilal = await HireAsync(maker, company, place);
        var other = await HireAsync(maker, company, place);

        // 1 March: the draft says "Senior officer"; Bilal is an "Officer".
        var id = (await _h.PostAsync(maker, Bulk, Request(company, [bilal, other], daysAgo: 1), Ct)).Json.GetProperty("id").GetGuid();
        Assert.Equal("Officer", await _h.ScalarAsync<string>("select old_value from hrm.bulk_update_items where bulk_update_id = $1 and employment_id = $2", Ct, id, bilal));

        // 3 March: Bilal is promoted by hand to "Team lead"; a single promotion still waits for its own approval and is approved.
        var version = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, bilal);
        var single = await _h.PostAsync(maker, $"{Employments}/{bilal}/events", new { kind = "promotion", reasonCode = "merit", effectiveDate = Iso(Today.AddDays(-2)), assignment = new { title = "Team lead" }, rowVersion = version }, Ct);
        Assert.True(single.Status == HttpStatusCode.Accepted, single.Body);
        var singleTask = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, single.Json.GetProperty("instanceId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{singleTask}/approve", new { comment = "agreed" }, Ct)).Status);
        Assert.Equal("Team lead", await TitleAsync(bilal));

        // Another HR administrator submits the batch: neither the submitter nor the maker may approve it (review S1.73a L8); a second person does.
        var submitted = await _h.PostAsync(submitter, $"{Bulk}/{id}/submit", new { }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, submitted.Status);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, submitted.Json.GetProperty("instanceId").GetGuid());
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(maker, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(submitter, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);

        // Applied: each change is recorded at once under the batch's approval, never held again per person.
        var applied = await _h.PostAsync(submitter, $"{Bulk}/{id}/apply", new { }, Ct);
        Assert.Equal("applied", applied.Text("status"));
        Assert.Equal((1, 1), (applied.Json.GetProperty("applied").GetInt32(), applied.Json.GetProperty("failed").GetInt32()));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where notes = $1 and status = 'pending_approval'", Ct, "bulk:" + id.ToString("N")));
        Assert.Equal("Senior officer", await TitleAsync(other));
        Assert.Equal("Officer", await _h.ScalarAsync<string>("select replaced_value from hrm.bulk_update_items where bulk_update_id = $1 and employment_id = $2", Ct, id, other));

        // The approver saw "Officer" becoming "Senior officer" for Bilal, not "Team lead" (R-2630, R-1350): Bilal is left alone and listed, with the value of now.
        Assert.Equal("Team lead", await TitleAsync(bilal));
        Assert.Equal("failed|errors.hrm.bulk.changed_since_draft|Team lead", await _h.ScalarAsync<string>("select status || '|' || message || '|' || replaced_value from hrm.bulk_update_items where bulk_update_id = $1 and employment_id = $2", Ct, id, bilal));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where employment_id = $1 and notes like 'bulk:%'", Ct, bilal));

        // The rollback waits for its own approval and puts back the value the batch replaced; whoever the batch did not change is not touched.
        await RollbackApprovedAsync(submitter, approver, id, Iso(Today), maker);
        var rolled = await _h.PostAsync(submitter, $"{Bulk}/{id}/rollback", new { }, Ct);
        Assert.Equal("rolled_back", rolled.Text("status"));
        Assert.Equal("Team lead", await TitleAsync(bilal));
        Assert.Equal("Officer", await TitleAsync(other));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where notes = $1 and status = 'pending_approval'", Ct, "bulk-rollback:" + id.ToString("N")));

        // The database moves a batch and its items forward only (review S1.73a L9), and the replaced value is written once.
        var back = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.bulk_updates set status = 'approved' where id = $1", Ct, id));
        Assert.Equal("ck_bulk_updates_fixed", back.ConstraintName);
        var itemBack = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.bulk_update_items set status = 'planned' where bulk_update_id = $1", Ct, id));
        Assert.Equal("ck_bulk_updates_fixed", itemBack.ConstraintName);
        var rewrite = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.bulk_update_items set replaced_value = 'x' where bulk_update_id = $1", Ct, id));
        Assert.Equal("ck_bulk_updates_fixed", rewrite.ConstraintName);
    }

    /// <summary>R-2207: people moved in bulk are charged to the new unit from that day.</summary>
    [Fact]
    public async Task FR_HRM_EMP_12_FR_HRM_PAY_30_S183d_people_moved_in_bulk_take_their_cost_split_along()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync();
        var person = await HireAsync(hr, company, place);
        var unit = (Guid)(await _h.RowAsync("org.org_units", company, null, Ct))["id"]!;
        var made = await _h.PostAsync(hr, Bulk, Request(company, [person], "orgUnitId", unit.ToString(), kind: "transfer", reasonCode: "business_need"), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        await ApprovedAsync(hr, approver, id);
        var applied = await _h.PostAsync(hr, $"{Bulk}/{id}/apply", new { }, Ct);
        Assert.True(applied.Status == HttpStatusCode.OK, applied.Body);
        Assert.Equal([place.OrgUnit.ToString(), unit.ToString()], await _h.ScalarAsync<string[]>(
            "select array_agg(cost_allocation -> 0 ->> 'department' order by valid_from) from hrm.employment_assignments where employment_id = $1 and jsonb_array_length(cost_allocation) = 1", Ct, person));
    }

    [Fact]
    public async Task S173a_L1_FR_HRM_EMP_12_simultaneous_applies_of_one_batch_answer_one_success_and_409s_never_a_500()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync();
        var people = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            people.Add(await HireAsync(hr, company, place));
        }

        var id = (await _h.PostAsync(hr, Bulk, Request(company, people), Ct)).Json.GetProperty("id").GetGuid();
        await ApprovedAsync(hr, approver, id);
        var answers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => _h.PostAsync(hr, $"{Bulk}/{id}/apply", new { }, Ct)));
        Assert.All(answers, a => Assert.True(a.Status is HttpStatusCode.OK or HttpStatusCode.Conflict, a.Body));
        Assert.Contains(answers, a => a.Status == HttpStatusCode.OK);
        Assert.All(answers.Where(a => a.Status == HttpStatusCode.Conflict), a => Assert.True(a.Text("title") is "errors.data.concurrency" or "errors.hrm.bulk.not_approved", a.Body));
        Assert.Equal("applied", await StatusAsync(id));
        Assert.Equal(6L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where notes = $1", Ct, "bulk:" + id.ToString("N")));
    }

    [Fact]
    public async Task FR_HRM_EMP_12_a_filter_selects_current_employees_by_the_assignment_in_force_and_a_rejected_or_cancelled_batch_is_never_applied()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync();
        await NoPerPersonApprovalAsync(company);
        var a = await HireAsync(hr, company, place, "Clerk");
        var b = await HireAsync(hr, company, place, "Clerk");
        await HireAsync(hr, company, place, "Clerk"); // in the unit too

        var grade = (await _h.PostAsync(hr, "/api/hrm/grades", new { companyId = company, code = "G" + Guid.NewGuid().ToString("N")[..6], nameI18n = new { en = "Grade" }, rank = 1, defaults = new { } }, Ct)).Json.GetProperty("id").GetGuid();
        var made = await _h.PostAsync(hr, Bulk, new
        {
            companyId = company, field = "gradeId", value = grade.ToString(), kind = "grade_change", reasonCode = "regrading", effectiveDate = Iso(Today.AddDays(-5)),
            selection = new { mode = "filter", filter = new { orgUnitId = place.OrgUnit, employeeType = "permanent" } },
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(3, made.Json.GetProperty("planned").GetInt32());
        Assert.True(await _h.ScalarAsync<long>("select count(*) from hrm.bulk_update_items where bulk_update_id = $1 and employment_id = any($2)", Ct, id, new[] { a, b }) == 2);

        // A rejected batch is never applied.
        var submitted = await _h.PostAsync(hr, $"{Bulk}/{id}/submit", new { }, Ct);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, submitted.Json.GetProperty("instanceId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/reject", new { comment = "no" }, Ct)).Status);
        Assert.Equal("rejected", await StatusAsync(id));
        Assert.Equal("errors.hrm.bulk.not_approved", (await _h.PostAsync(hr, $"{Bulk}/{id}/apply", new { }, Ct)).Text("title"));

        // A draft can be cancelled; after that nothing more can be done with it, and the database never deletes it.
        var draft = (await _h.PostAsync(hr, Bulk, Request(company, [a]), Ct)).Json.GetProperty("id").GetGuid();
        Assert.Equal("cancelled", (await _h.PostAsync(hr, $"{Bulk}/{draft}/cancel", new { }, Ct)).Text("status"));
        Assert.Equal("errors.hrm.bulk.not_draft", (await _h.PostAsync(hr, $"{Bulk}/{draft}/submit", new { }, Ct)).Text("title"));
        var delete = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("delete from hrm.bulk_updates where id = $1", Ct, draft));
        Assert.Equal("ck_bulk_updates_fixed", delete.ConstraintName);
        var edit = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.bulk_updates set new_value = 'x' where id = $1", Ct, id));
        Assert.Equal("ck_bulk_updates_fixed", edit.ConstraintName); // fixed once it has left draft
    }

    // ------------------------------------------------------------------ the pay group of many people at once (S1.87b, R-2590 to R-2593)

    private async Task<Guid> PayGroupAsync(Guid company)
    {
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var made = await _h.PostAsync(maker, "/api/hrm/pay-groups", new { companyId = company, code = "PG" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), nameI18n = new { en = "Monthly" }, frequency = "monthly", taxYearStartMonth = 7 }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private object PayGroupRequest(Guid company, Guid group, object selection, int daysAgo = 10) => new
    {
        companyId = company, field = "payGroupId", value = group.ToString(), kind = "transfer", reasonCode = "business_need", effectiveDate = Iso(Today.AddDays(-daysAgo)), selection,
    };

    private static readonly object WithoutPayGroup = new { mode = "filter", filter = new { withoutPayGroup = true } };

    private Task<string> GroupAsync(Guid employment) => _h.ScalarAsync<string>("select coalesce(pay_group_id::text, 'none') from hrm.employment_assignments where employment_id = $1 and valid_from <= $2 and (valid_to is null or valid_to > $2) order by valid_from desc limit 1", Ct, employment, Today);

    [Fact]
    public async Task S187b_FR_HRM_EMP_12_FR_HRM_PAY_01_FR_XM_32_everybody_without_a_pay_group_is_put_into_one_after_a_second_person_approved_and_the_rollback_puts_them_back()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync(); // the shipped settings: each such change alone would wait for its own approval
        var (elsewhere, _) = await CompanyAsync();
        var (first, second, foreign) = (await PayGroupAsync(company), await PayGroupAsync(company), await PayGroupAsync(elsewhere));
        var people = new[] { await HireAsync(hr, company, place), await HireAsync(hr, company, place) };
        var later = await HireAsync(hr, company, place, joining: Iso(Today.AddDays(10)));
        var paid = await HireAsync(hr, company, place, payGroup: second);

        // Another company's group is refused before anybody approves; no request takes a pay group away.
        var wrong = await _h.PostAsync(hr, Bulk, PayGroupRequest(company, foreign, WithoutPayGroup), Ct);
        Assert.Equal("errors.hrm.pay.group_not_found", wrong.Json.GetProperty("errors").GetProperty("value")[0].GetString());
        var clear = await _h.PostAsync(hr, Bulk, Request(company, people, field: "payGroupId", value: null, clear: true), Ct);
        Assert.Equal("errors.hrm.bulk.not_clearable", clear.Json.GetProperty("errors").GetProperty("clear")[0].GetString());

        // The preview: the two without a group change; who has one is not touched; who joins later is named, not left out.
        var made = await _h.PostAsync(hr, Bulk, PayGroupRequest(company, first, WithoutPayGroup), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Equal((2, 0, 1), (made.Json.GetProperty("planned").GetInt32(), made.Json.GetProperty("unchanged").GetInt32(), made.Json.GetProperty("blocked").GetInt32()));
        var blocked = made.Json.GetProperty("blockedItems")[0];
        Assert.Equal((later, "errors.hrm.bulk.item_before_joining"), (blocked.GetProperty("employmentId").GetGuid(), blocked.GetProperty("message").GetString()));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.bulk_update_items where bulk_update_id = $1 and employment_id = $2", Ct, id, paid));

        await ApprovedAsync(hr, approver, id);
        var applied = await _h.PostAsync(hr, $"{Bulk}/{id}/apply", new { }, Ct);
        Assert.Equal(("applied", 2, 0), (applied.Text("status"), applied.Json.GetProperty("applied").GetInt32(), applied.Json.GetProperty("failed").GetInt32()));
        foreach (var e in people)
        {
            Assert.Equal(first.ToString(), await GroupAsync(e));
        }

        Assert.Equal(second.ToString(), await GroupAsync(paid));

        // One person's own change cannot empty it; the approved rollback does, because there was none before.
        var version = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, people[0]);
        var alone = await _h.PostAsync(hr, $"{Employments}/{people[0]}/events", new { kind = "transfer", reasonCode = "business_need", effectiveDate = Iso(Today), assignment = new { clear = new[] { "payGroupId" } }, rowVersion = version }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, alone.Status);
        var asked = await _h.PostAsync(hr, $"{Bulk}/{id}/rollback", new { reasonCode = "business_need", effectiveDate = Iso(Today) }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, asked.Json.GetProperty("instanceId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
        var rolled = await _h.PostAsync(hr, $"{Bulk}/{id}/rollback", new { }, Ct);
        Assert.Equal(("rolled_back", 2), (rolled.Text("status"), rolled.Json.GetProperty("rolledBack").GetInt32()));
        foreach (var e in people)
        {
            Assert.Equal("none", await GroupAsync(e));
        }
    }

    [Fact]
    public async Task S187b_FR_HRM_EMP_12_FR_HRM_PAY_01_nobody_leaves_a_pay_group_whose_payroll_is_not_finished_and_the_batch_says_who()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync();
        var (first, second) = (await PayGroupAsync(company), await PayGroupAsync(company));
        var person = await HireAsync(hr, company, place);
        var into = (await _h.PostAsync(hr, Bulk, PayGroupRequest(company, first, new { mode = "list", ids = new[] { person } }), Ct)).Json.GetProperty("id").GetGuid();
        await ApprovedAsync(hr, approver, into);
        Assert.Equal("applied", (await _h.PostAsync(hr, $"{Bulk}/{into}/apply", new { }, Ct)).Text("status"));

        var payroll = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(payroll, $"/api/hrm/pay-groups/{first}/periods/generate", new { taxYear = Today.Month >= 7 ? Today.Year : Today.Year - 1 }, Ct)).Status);
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 order by start_date limit 1", Ct, first);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(payroll, "/api/hrm/pay-runs", new { payGroupId = first, payPeriodId = period }, Ct)).Status);

        var away = (await _h.PostAsync(hr, Bulk, PayGroupRequest(company, second, new { mode = "filter", filter = new { orgUnitId = place.OrgUnit } }, daysAgo: 0), Ct)).Json.GetProperty("id").GetGuid();
        await ApprovedAsync(hr, approver, away);
        var refused = await _h.PostAsync(hr, $"{Bulk}/{away}/apply", new { }, Ct);
        Assert.Equal((0, 1), (refused.Json.GetProperty("applied").GetInt32(), refused.Json.GetProperty("failed").GetInt32()));
        Assert.Equal("errors.hrm.pay.group_open_run", await _h.ScalarAsync<string>("select message from hrm.bulk_update_items where bulk_update_id = $1", Ct, away));
        Assert.Equal(first.ToString(), await GroupAsync(person));
    }

    /// <summary>One person's change of pay group, asked by one administrator and approved by another (the shipped settings).</summary>
    private async Task GroupChangeAsync(Guid hr, Guid approver, Guid employment, Guid group, DateOnly from)
    {
        var version = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment);
        var sent = await _h.PostAsync(hr, $"{Employments}/{employment}/events", new { kind = "transfer", reasonCode = "business_need", effectiveDate = Iso(from), assignment = new { payGroupId = group }, rowVersion = version }, Ct);
        await ApproveSentAsync(approver, sent);
    }

    private async Task ApproveSentAsync(Guid approver, Answer sent)
    {
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, sent.Json.GetProperty("instanceId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
    }

    private Task<string> ItemAsync(Guid batch, Guid employment) => _h.ScalarAsync<string>("select status || '|' || coalesce(message, '') from hrm.bulk_update_items where bulk_update_id = $1 and employment_id = $2", Ct, batch, employment);

    [Fact]
    public async Task S187b_R_2630_FR_HRM_EMP_12_FR_XM_32_an_approval_covers_only_the_change_the_approver_saw_also_on_the_way_back()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync();
        var (first, second) = (await PayGroupAsync(company), await PayGroupAsync(company));
        var (same, moved, there, between) = (await HireAsync(hr, company, place), await HireAsync(hr, company, place), await HireAsync(hr, company, place), await HireAsync(hr, company, place));
        var id = (await _h.PostAsync(hr, Bulk, PayGroupRequest(company, first, WithoutPayGroup), Ct)).Json.GetProperty("id").GetGuid();
        await ApprovedAsync(hr, approver, id);

        // After the approval one person got another group and one the batch's own.
        await GroupChangeAsync(hr, approver, moved, second, Today.AddDays(-12));
        await GroupChangeAsync(hr, approver, there, first, Today.AddDays(-12));
        var applied = await _h.PostAsync(hr, $"{Bulk}/{id}/apply", new { }, Ct);
        Assert.Equal(("applied", 2, 1), (applied.Text("status"), applied.Json.GetProperty("applied").GetInt32(), applied.Json.GetProperty("failed").GetInt32()));
        Assert.Equal((second.ToString(), "failed|errors.hrm.bulk.changed_since_draft"), (await GroupAsync(moved), await ItemAsync(id, moved)));
        Assert.Equal((first.ToString(), "unchanged|"), (await GroupAsync(there), await ItemAsync(id, there)));

        // The way back starts on a day on which one person was in another group, although today they are in the batch's again: left alone too.
        await GroupChangeAsync(hr, approver, between, second, Today.AddDays(-6));
        await GroupChangeAsync(hr, approver, between, first, Today.AddDays(-2));
        await ApproveSentAsync(approver, await _h.PostAsync(hr, $"{Bulk}/{id}/rollback", new { reasonCode = "business_need", effectiveDate = Iso(Today.AddDays(-4)) }, Ct));
        var rolled = await _h.PostAsync(hr, $"{Bulk}/{id}/rollback", new { }, Ct);
        Assert.Equal(("rolled_back", 1, 1), (rolled.Text("status"), rolled.Json.GetProperty("rolledBack").GetInt32(), rolled.Json.GetProperty("changedSince").GetInt32()));
        Assert.Equal(("none", first.ToString(), second.ToString(), first.ToString()), (await GroupAsync(same), await GroupAsync(between), await GroupAsync(moved), await GroupAsync(there)));
    }

    [Fact]
    public async Task S187b_R_2631_FR_HRM_EMP_12_whoever_cannot_be_changed_back_yet_stays_open_for_another_try_and_the_batch_ends_when_nobody_is_left()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync();
        var group = await PayGroupAsync(company);
        var people = new[] { await HireAsync(hr, company, place), await HireAsync(hr, company, place) };
        var id = (await _h.PostAsync(hr, Bulk, PayGroupRequest(company, group, WithoutPayGroup), Ct)).Json.GetProperty("id").GetGuid();
        await ApprovedAsync(hr, approver, id);
        Assert.Equal("applied", (await _h.PostAsync(hr, $"{Bulk}/{id}/apply", new { }, Ct)).Text("status"));
        await ApproveSentAsync(approver, await _h.PostAsync(hr, $"{Bulk}/{id}/rollback", new { reasonCode = "business_need", effectiveDate = Iso(Today) }, Ct));

        // A payroll of the group has begun meanwhile: nobody goes back, both stay open with the reason; two calls of one person each try both.
        var payroll = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(payroll, $"/api/hrm/pay-groups/{group}/periods/generate", new { taxYear = Today.Month >= 7 ? Today.Year : Today.Year - 1 }, Ct)).Status);
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 order by start_date limit 1", Ct, group);
        var run = (await _h.PostAsync(payroll, "/api/hrm/pay-runs", new { payGroupId = group, payPeriodId = period }, Ct)).Json.GetProperty("id").GetGuid();
        for (var call = 0; call < 2; call++)
        {
            var tried = await _h.PostAsync(hr, $"{Bulk}/{id}/rollback", new { limit = 1 }, Ct);
            Assert.Equal(("rolling_back", 2, 0), (tried.Text("status"), tried.Json.GetProperty("remaining").GetInt32(), tried.Json.GetProperty("rolledBack").GetInt32()));
        }

        foreach (var e in people)
        {
            Assert.Equal((group.ToString(), "applied|errors.hrm.pay.group_open_run"), (await GroupAsync(e), await ItemAsync(id, e)));
        }

        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.bulk_update.rolled_back' and aggregate_id = $1", Ct, id));

        // The payroll is cancelled: the same approved way back goes on to its end.
        await _h.ExecAsync("update hrm.pay_runs set status = 'cancelled' where id = $1", Ct, run);
        var rolled = await _h.PostAsync(hr, $"{Bulk}/{id}/rollback", new { }, Ct);
        Assert.Equal(("rolled_back", 2), (rolled.Text("status"), rolled.Json.GetProperty("rolledBack").GetInt32()));
        foreach (var e in people)
        {
            Assert.Equal(("none", "rolled_back|"), (await GroupAsync(e), await ItemAsync(id, e)));
        }
    }

    [Fact]
    public async Task S187b_R_2633_FR_HRM_EMP_12_whoever_joins_after_the_day_is_named_by_the_job_details_of_the_joining_day_for_a_unit_too()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync();
        var (first, second) = (await PayGroupAsync(company), await PayGroupAsync(company));
        await HireAsync(hr, company, place);
        var joining = await HireAsync(hr, company, place, joining: Iso(Today.AddDays(10)));
        await GroupChangeAsync(hr, approver, joining, second, Today.AddDays(30)); // without a group on the joining day, in one a month later
        var ready = await HireAsync(hr, company, place, joining: Iso(Today.AddDays(10)), payGroup: second);

        async Task<string[]> NamedAsync(object filter)
        {
            var made = await _h.PostAsync(hr, Bulk, PayGroupRequest(company, first, new { mode = "filter", filter }), Ct);
            Assert.Equal(1, made.Json.GetProperty("planned").GetInt32());
            return [.. made.Json.GetProperty("blockedItems").EnumerateArray().Select(i => i.GetProperty("employmentId").GetString() + "|" + i.GetProperty("message").GetString()).Order()];
        }

        const string Later = "|errors.hrm.bulk.item_before_joining";
        Assert.Equal([joining + Later], await NamedAsync(new { withoutPayGroup = true }));
        Assert.Equal(new[] { joining + Later, ready + Later }.Order(), await NamedAsync(new { orgUnitId = place.OrgUnit }));
    }

    [Fact]
    public async Task S187b_R_2593_FR_HRM_EMP_12_a_filter_finds_the_people_behind_the_first_five_thousand_employee_numbers()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (company, place) = await CompanyAsync();
        var wanted = await HireAsync(hr, company, place);
        await using (var c = await _h.OwnerAsync(null, Ct))
        await using (var admin = new Npgsql.NpgsqlConnection(new Npgsql.NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = c.Database }.ConnectionString))
        {
            // 5,001 people whose numbers sort first, in another unit (copies of the one hired; only the search reads them).
            await admin.OpenAsync(Ct);
            var other = await _h.PlaceAsync(company, Ct);
            await using var copies = new Npgsql.NpgsqlCommand("""
                set session_replication_role = replica;
                create temporary table copies as select gen_random_uuid() as id, '!' || lpad(g::text, 5, '0') as no from generate_series(1, 5001) g;
                insert into hrm.employments select (jsonb_populate_record(e, jsonb_build_object('id', x.id, 'employee_no', x.no, 'person_id', gen_random_uuid(), 'user_ref', null))).* from hrm.employments e, copies x where e.id = $1;
                """.Replace("$1", $"'{wanted}'", StringComparison.Ordinal) + $"""
                insert into hrm.employment_assignments select (jsonb_populate_record(a, jsonb_build_object('id', gen_random_uuid(), 'employment_id', x.id, 'org_unit_id', '{other.OrgUnit}'))).* from hrm.employment_assignments a, copies x where a.employment_id = '{wanted}';
                """, admin);
            await copies.ExecuteNonQueryAsync(Ct);
        }

        var made = await _h.PostAsync(hr, Bulk, new
        {
            companyId = company, field = "title", value = "Clerk", kind = "promotion", reasonCode = "merit", effectiveDate = Iso(Today.AddDays(-5)), selection = new { mode = "filter", filter = new { orgUnitId = place.OrgUnit } },
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Equal(1, made.Json.GetProperty("planned").GetInt32());

        // More than the limit is refused in words, never cut.
        var many = await _h.PostAsync(hr, Bulk, PayGroupRequest(company, await PayGroupAsync(company), WithoutPayGroup), Ct);
        Assert.Equal("errors.hrm.bulk.too_many", many.Json.GetProperty("errors").GetProperty("selection")[0].GetString());
    }
}
