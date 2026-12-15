#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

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

    private async Task<Guid> HireAsync(Guid user, Guid company, (Guid OrgUnit, Guid Branch) place, string title = "Officer", string? joining = null)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var made = await _h.PostAsync(user, Employments, EmploymentTestSupport.HireBody(company, place, person, joining: joining ?? Iso(Today.AddDays(-200)), title: title), Ct);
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

        // The rollback puts the old title back for the two it still applies to and lists the third.
        Assert.Equal("errors.hrm.bulk.rollback_before_effective", (await _h.PostAsync(hr, $"{Bulk}/{id}/rollback", new { reasonCode = "vacancy", effectiveDate = Iso(Today.AddDays(-20)) }, Ct)).Json.GetProperty("errors").GetProperty("effectiveDate")[0].GetString());
        var rolled = await _h.PostAsync(hr, $"{Bulk}/{id}/rollback", new { reasonCode = "vacancy", effectiveDate = Iso(Today.AddDays(-1)) }, Ct);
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
    public async Task FR_HRM_EMP_12_a_kind_that_needs_approval_per_person_is_refused_and_bad_requests_are_refused_with_the_field_they_concern()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var employee = await _h.UserAsync(Ct, null, "employee");
        var (company, place) = await CompanyAsync();
        var e1 = await HireAsync(hr, company, place);

        // By default every assignment kind waits for its own approval for each person, so none can be done in bulk (FR-XM-32: no bypass).
        var refused = await _h.PostAsync(hr, Bulk, Request(company, [e1]), Ct);
        Assert.Equal("errors.hrm.bulk.kind_needs_event_approval", refused.Json.GetProperty("errors").GetProperty("kind")[0].GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, Bulk, Request(company, [e1]), Ct)).Status);

        await NoPerPersonApprovalAsync(company);
        string? Err(Answer a, string field) => a.Json.GetProperty("errors").GetProperty(field)[0].GetString();
        Assert.Equal("errors.hrm.bulk.unknown_field", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], field: "payGroupId", value: Guid.NewGuid().ToString()), Ct), "field"));
        Assert.Equal("errors.hrm.bulk.unknown_field", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], field: "basicSalary", value: "100"), Ct), "field"));
        Assert.Equal("errors.hrm.bulk.value_required", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], value: null), Ct), "value"));
        Assert.Equal("errors.hrm.bulk.bad_value", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], field: "gradeId", value: "nope"), Ct), "value"));
        Assert.Equal("errors.hrm.bulk.not_clearable", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], clear: true, value: null), Ct), "clear")); // a title cannot be emptied
        Assert.Equal("errors.hrm.bulk.bad_kind", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], kind: "salary_revision"), Ct), "kind"));
        Assert.Equal("errors.hrm.field.unknown_code", Err(await _h.PostAsync(hr, Bulk, Request(company, [e1], reasonCode: "no_such_reason"), Ct), "reasonCode"));
        Assert.Equal("errors.hrm.bulk.too_many", Err(await _h.PostAsync(hr, Bulk, Request(company, Enumerable.Range(0, 5001).Select(_ => Guid.CreateVersion7())), Ct), "selection"));
        Assert.Equal("errors.hrm.bulk.none_selected", Err(await _h.PostAsync(hr, Bulk, new { companyId = company, field = "title", value = "x", kind = "promotion", reasonCode = "merit", effectiveDate = Iso(Today.AddDays(-5)), selection = new { mode = "filter", filter = new { } } }, Ct), "selection"));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.bulk_updates where company_id = $1", Ct, company)); // nothing was saved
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
}
