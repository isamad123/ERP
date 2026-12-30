#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Checklists;

/// <summary>
/// S1.73b (CR-165, R-1274 to R-1279): the pre-boarding page and the actions of onboarding items (FR-HRM-ONB-02), the buddy of a new hire and the plan, check-in and survey items (FR-HRM-ONB-10),
/// through the real API and a real PostgreSQL. <b>Every code and text here is FICTIONAL and for tests only.</b>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class OnboardingExtrasTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Templates = "/api/hrm/checklist-setup/templates";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    /// <summary>The company's business date (default time zone Asia/Karachi), as the onboarding services count days to joining: never the UTC date, which differs for part of every day.</summary>
    private DateOnly CompanyToday => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private sealed record Rig(Guid Company, Guid Hr, Guid HireUser, Guid Hire, Guid ColleagueUser, Guid Colleague, Guid OtherCompanyEmployment);

    private async Task<Guid> HireAsync(Guid hr, Guid company, (Guid OrgUnit, Guid Branch) place, Guid? user, string joining)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var answer = await _h.PostAsync(hr, "/api/hrm/employments", new
        {
            personId = person, companyId = company, employeeType = "permanent", joiningDate = joining,
            assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer" },
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        var id = answer.Json.GetProperty("id").GetGuid();
        if (user is { } u)
        {
            await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, id, u);
        }

        return id;
    }

    /// <summary>A company with HR, a colleague (working) and a new hire (joining in ten days: pre-joining) with a user of their own, and a person of another company.</summary>
    private async Task<Rig> RigAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        var place = await _h.PlaceAsync(company, Ct);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var hireUser = await _h.UserAsync(Ct, null, "employee");
        var colleagueUser = await _h.UserAsync(Ct, null, "employee");
        var colleague = await HireAsync(hr, company, place, colleagueUser, "2024-01-01");
        var hire = await HireAsync(hr, company, place, hireUser, CompanyToday.AddDays(10).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        var other = await _h.CompanyAsync(Ct);
        var otherPlace = await _h.PlaceAsync(other, Ct);
        var otherEmployment = await HireAsync(hr, other, otherPlace, null, "2024-01-01");
        return new Rig(company, hr, hireUser, hire, colleagueUser, colleague, otherEmployment);
    }

    private static object Item(string title, string kind, int offset, string? action = null, string? reference = null, Guid? role = null) =>
        new { id = (Guid?)null, title = new { en = title, ur = "کام" }, ownerKind = kind, ownerRoleId = role, dueOffsetDays = offset, isClearance = false, actionKind = action, actionRef = reference };

    private async Task<Guid> TemplateAsync(Rig r, object[] items)
    {
        var made = await _h.PostAsync(r.Hr, Templates, new
        {
            companyId = r.Company, code = Code("T"), kind = "onboarding", name = new { en = "Plan", ur = "منصوبہ" }, appliesRule = new { conditions = Array.Empty<object>() }, seq = 1, items,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<Guid> StartAsync(Rig r, Guid template)
    {
        var started = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Hire}/checklists", new { kind = "onboarding", templateId = template }, Ct);
        Assert.True(started.Status == HttpStatusCode.Created, started.Body);
        return started.Json.GetProperty("id").GetGuid();
    }

    private async Task<JsonElement[]> PageItemsAsync(Rig r)
    {
        var page = await _h.GetAsync(r.HireUser, "/api/hrm/me/preboarding", Ct);
        Assert.True(page.Status == HttpStatusCode.OK, page.Body);
        return [.. page.Json.GetProperty("employments").EnumerateArray().Single().GetProperty("items").EnumerateArray()];
    }

    [Fact]
    public async Task FR_HRM_ONB_02_FR_HRM_ONB_10_an_item_names_an_action_the_hire_sees_it_before_day_one_and_closes_it_only_when_the_record_it_asks_for_exists()
    {
        var r = await RigAsync();

        // The action kinds are checked: a kind that names nothing it needs, and a kind that is unknown, are refused.
        var bad = await _h.PostAsync(r.Hr, Templates, new
        {
            companyId = r.Company, code = Code("T"), kind = "onboarding", name = new { en = "Bad", ur = "برا" }, appliesRule = new { conditions = Array.Empty<object>() }, seq = 2,
            items = new[] { Item("Hand in a paper", "employee", -3, "document", null), Item("Unknown", "employee", 1, "teleport", "x") },
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Contains("errors.hrm.checklists.action_ref_required", bad.Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.checklists.action_kind_invalid", bad.Body, StringComparison.Ordinal);

        var paper = Code("DOC").ToLowerInvariant();
        var template = await TemplateAsync(r,
        [
            Item("Hand in your degree", "employee", -3, "document", paper),
            Item("Give your bank details", "employee", -2, "bank_details"),
            Item("Coffee with your buddy", "employee", 7, "check_in"),
            Item("Sign in at the gate", "employee", 0),
        ]);
        var checklist = await StartAsync(r, template);

        // The action is copied to the checklist's items (a later template change does not touch them).
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.checklist_items where checklist_id = $1 and action_kind is not null", Ct, checklist));
        Assert.Equal(paper, await _h.ScalarAsync<string>("select action_ref from hrm.checklist_items where checklist_id = $1 and action_kind = 'document'", Ct, checklist));

        // The pre-boarding page: pre-joining, days to joining, the person's own items with whether each action is done.
        var page = await _h.GetAsync(r.HireUser, "/api/hrm/me/preboarding", Ct);
        var employment = page.Json.GetProperty("employments").EnumerateArray().Single();
        Assert.Equal(("pre_joining", 10), (employment.GetProperty("status").GetString(), employment.GetProperty("daysToJoining").GetInt32()));
        Assert.Equal(JsonValueKind.Null, employment.GetProperty("buddy").ValueKind);
        var items = await PageItemsAsync(r);
        Assert.Equal(4, items.Length);
        var document = items.Single(i => i.GetProperty("actionKind").GetString() == "document");
        Assert.False(document.GetProperty("actionDone").GetBoolean());
        Assert.Equal(JsonValueKind.Null, items.Single(i => i.GetProperty("actionKind").GetString() == "check_in").GetProperty("actionDone").ValueKind); // held between people: never checked
        Assert.Equal(JsonValueKind.Null, items.Single(i => i.GetProperty("actionKind").ValueKind == JsonValueKind.Null).GetProperty("actionDone").ValueKind);

        // The person cannot close an item whose paper is not there; nobody else sees this page for them.
        var item = document.GetProperty("id").GetGuid();
        var refused = await _h.PostAsync(r.HireUser, $"/api/hrm/checklist-tasks/{item}/done", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.checklists.action_not_done", refused.Body, StringComparison.Ordinal);
        Assert.Empty((await _h.GetAsync(r.ColleagueUser, "/api/hrm/me/preboarding", Ct)).Json.GetProperty("employments").EnumerateArray());

        // The paper is handed in (the real record is what counts): the page shows it done and the item can be closed.
        await _h.ExecAsync(
            "insert into hrm.employee_documents (id, company_id, employment_id, document_type, status, submitted_at, created_at, created_by, updated_at, updated_by, row_version) values (gen_random_uuid(), $1, $2, $3, 'submitted', now(), now(), $4, now(), $4, 1)",
            Ct, r.Company, r.Hire, paper, r.HireUser);
        Assert.True((await PageItemsAsync(r)).Single(i => i.GetProperty("id").GetGuid() == item).GetProperty("actionDone").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.HireUser, $"/api/hrm/checklist-tasks/{item}/done", new { }, Ct)).Status);

        // The bank details are still missing: HR may waive the item with a reason, the person may not close it.
        var bank = (await PageItemsAsync(r)).Single(i => i.GetProperty("actionKind").GetString() == "bank_details").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.HireUser, $"/api/hrm/checklist-tasks/{bank}/done", new { }, Ct)).Status);

        // G4 (R-3625): the person's own request counts once it waits, as a paper counts once it is handed in; taken back, the details are missing again.
        var asked = await _h.PostAsync(r.HireUser, "/api/hrm/me/bank-accounts/requests", new { changes = new[] { new { action = "add", paymentMode = "cash", splitKind = "remainder" } } }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        async Task<bool> DoneAsync() => (await PageItemsAsync(r)).Single(i => i.GetProperty("id").GetGuid() == bank).GetProperty("actionDone").GetBoolean();
        Assert.True(await DoneAsync());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.HireUser, $"/api/hrm/me/bank-accounts/requests/{asked.Json.GetProperty("requestId").GetGuid()}/withdraw", new { }, Ct)).Status);
        Assert.False(await DoneAsync());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Hr, $"/api/hrm/checklist-tasks/{bank}/waive", new { note = "TEST: paid in cash" }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_ONB_10_a_survey_item_starts_the_form_once_and_is_closed_when_the_response_is_submitted()
    {
        var r = await RigAsync();
        var form = await _h.PostAsync(r.Hr, "/api/hrm/forms", new { companyId = r.Company, code = Code("SV"), nameI18n = new { en = "Settling in", ur = "ابتدائی ہفتہ" }, purpose = "custom" }, Ct);
        Assert.True(form.Status == HttpStatusCode.Created, form.Body);
        var formId = form.Json.GetProperty("id").GetGuid();
        var formCode = await _h.ScalarAsync<string>("select code from hrm.form_definitions where id = $1", Ct, formId);
        var detail = await _h.GetAsync(r.Hr, $"/api/hrm/forms/{formId}/detail", Ct);
        var draft = detail.Json.GetProperty("versions").EnumerateArray().Single(v => v.GetProperty("status").GetString() == "draft");
        var version = draft.GetProperty("id").GetGuid();
        var schema = new
        {
            blocks = new object[]
            {
                new { id = "s_self", kind = "section", label = new { en = "About you", ur = "آپ کے بارے میں" }, access = new[] { "employee" } },
                new { id = "liked", kind = "long_text", label = new { en = "What went well?", ur = "کیا اچھا رہا؟" }, mandatory = true },
            },
        };
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(r.Hr, $"/api/hrm/form-versions/{version}/schema", new { schema, rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Hr, $"/api/hrm/form-versions/{version}/publish", null, Ct)).Status);

        await StartAsync(r, await TemplateAsync(r, [Item("Tell us how the first week went", "employee", 7, "survey", formCode)]));
        var item = (await PageItemsAsync(r)).Single().GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.HireUser, $"/api/hrm/checklist-tasks/{item}/done", new { }, Ct)).Status);

        // Starting is idempotent: the same response comes back, made for this item.
        var first = await _h.PostAsync(r.HireUser, $"/api/hrm/checklist-tasks/{item}/start-form", null, Ct);
        Assert.True(first.Status == HttpStatusCode.OK, first.Body);
        var response = first.Json.GetProperty("responseId").GetGuid();
        Assert.True(first.Json.GetProperty("started").GetBoolean());
        var second = await _h.PostAsync(r.HireUser, $"/api/hrm/checklist-tasks/{item}/start-form", null, Ct);
        Assert.Equal((response, false), (second.Json.GetProperty("responseId").GetGuid(), second.Json.GetProperty("started").GetBoolean()));
        Assert.Equal("onboarding", await _h.ScalarAsync<string>("select context_type from hrm.form_responses where id = $1", Ct, response));
        // Another person cannot start it.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.ColleagueUser, $"/api/hrm/checklist-tasks/{item}/start-form", null, Ct)).Status);

        var row = await _h.ScalarAsync<long>("select row_version from hrm.form_responses where id = $1", Ct, response);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(r.HireUser, $"/api/hrm/form-responses/{response}/answers", new { answers = new { liked = "TEST: the buddy" }, rowVersion = row }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.HireUser, $"/api/hrm/form-responses/{response}/submit", null, Ct)).Status);
        Assert.True((await PageItemsAsync(r)).Single().GetProperty("actionDone").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.HireUser, $"/api/hrm/checklist-tasks/{item}/done", new { }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_ONB_10_a_buddy_is_named_one_at_a_time_told_and_seen_by_the_hire_and_the_buddy_with_counts_only_and_the_rules_hold()
    {
        var r = await RigAsync();
        await StartAsync(r, await TemplateAsync(r, [Item("Day 30 review", "employee", 30), Item("Day 60 review", "employee", 60), Item("Day 90 review", "employee", 90)]));

        // Rules: not oneself, not another company's person; an employee cannot name buddies; HR can.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Hire}/buddies", new { buddyEmploymentId = r.Hire }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.ColleagueUser, $"/api/hrm/employments/{r.Hire}/buddies", new { buddyEmploymentId = r.Colleague }, Ct)).Status);
        var wrongCompany = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Hire}/buddies", new { buddyEmploymentId = r.OtherCompanyEmployment }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, wrongCompany.Status);
        Assert.Contains("errors.hrm.onboarding.buddy_company", wrongCompany.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Hire}/buddies", new { }, Ct)).Status);

        var named = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Hire}/buddies", new { buddyEmploymentId = r.Colleague }, Ct);
        Assert.True(named.Status == HttpStatusCode.OK, named.Body);
        Assert.Equal("assigned", named.Json.GetProperty("status").GetString());
        Assert.Equal("unchanged", (await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Hire}/buddies", new { buddyEmploymentId = r.Colleague }, Ct)).Json.GetProperty("status").GetString());

        // The buddy and the hire are told (one event, the two users in it, no task text).
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.onboarding.buddy_assigned' and payload->>'buddy_user_id' = $1 and payload->>'employee_user_id' = $2", Ct, r.ColleagueUser.ToString(), r.HireUser.ToString()));

        // The hire sees the buddy; the buddy sees the hire with counts and dates, never the tasks.
        var page = await _h.GetAsync(r.HireUser, "/api/hrm/me/preboarding", Ct);
        Assert.NotEqual(JsonValueKind.Null, page.Json.GetProperty("employments")[0].GetProperty("buddy").ValueKind);
        var mine = await _h.GetAsync(r.ColleagueUser, "/api/hrm/my/buddy-of", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        var seen = Assert.Single(mine.Json.GetProperty("items").EnumerateArray());
        Assert.Equal((r.Hire, 3), (seen.GetProperty("employmentId").GetGuid(), seen.GetProperty("openItems").GetInt32()));
        Assert.DoesNotContain("Day 30 review", mine.Body, StringComparison.Ordinal);
        Assert.Empty((await _h.GetAsync(r.HireUser, "/api/hrm/my/buddy-of", Ct)).Json.GetProperty("items").EnumerateArray()); // the hire is nobody's buddy

        // Naming another person ends the first in the same transaction: one active buddy, the history kept; the row is never deleted.
        var second = await HireAsync(r.Hr, r.Company, await _h.PlaceAsync(r.Company, Ct), null, "2024-01-01");
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Hire}/buddies", new { buddyEmploymentId = second }, Ct)).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.onboarding_buddies where employment_id = $1 and status = 'active'", Ct, r.Hire));
        Assert.Equal("replaced", await _h.ScalarAsync<string>("select end_reason from hrm.onboarding_buddies where employment_id = $1 and buddy_employment_id = $2", Ct, r.Hire, r.Colleague));
        Assert.Empty((await _h.GetAsync(r.ColleagueUser, "/api/hrm/my/buddy-of", Ct)).Json.GetProperty("items").EnumerateArray());
        var history = await _h.GetAsync(r.Hr, $"/api/hrm/employments/{r.Hire}/buddies", Ct);
        Assert.Equal(2, history.Json.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Hire}/buddies/end", new { reason = "TEST left" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Hire}/buddies/end", new { }, Ct)).Status);
        Assert.NotNull(await Assert.ThrowsAnyAsync<Exception>(() => _h.ExecAsync("delete from hrm.onboarding_buddies where employment_id = $1", Ct, r.Hire)));
    }
}
