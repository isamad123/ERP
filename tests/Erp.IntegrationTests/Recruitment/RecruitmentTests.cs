#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Workflow;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// Requisitions and postings through the real API, workflow engine and PostgreSQL (slice S1.66a; FR-HRM-REC-01, REC-02, FR-XM-05, FR-XM-06, FR-XM-28 to -30, FR-XM-32):
/// a request without vacancy or budget goes only with an exception and the budget owner's step, nobody named on it approves it, it is numbered when approved; a
/// posting takes its template, its text is sanitised, a knockout never rejects, publishing opens the requisition, and staff read candidates within their scope.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class RecruitmentTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = "/api/hrm/recruitment";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Org(Guid Company, Guid Unit, Guid Recruiter, Guid Approver);

    private async Task<Org> OrgAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        var (unit, _) = await _h.PlaceAsync(company, Ct);
        await _h.ExecAsync("update org.org_units set is_active = true where id = $1", Ct, unit); // the generic row may be inactive; a request names an active unit
        return new Org(company, unit, await _h.UserAsync(Ct, null, "recruiter"), await _h.UserAsync(Ct, null, "hr_admin", "finance_approver")); // the budget step goes to the finance approvers when the customer has any (other tests make them), else to HR
    }

    private async Task<JsonElement> DraftAsync(Org o, object? extra = null)
    {
        var made = await _h.PostAsync(o.Recruiter, Root + "/requisitions", extra ?? new { companyId = o.Company, orgUnitId = o.Unit, jobTitle = "Accounts officer", headcount = 1, recruiterUserId = o.Recruiter }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json;
    }

    /// <summary>Approves every open step of the request as <paramref name="approver"/>; returns the step keys decided.</summary>
    private async Task<List<string>> ApproveAllAsync(Guid instance, Guid approver)
    {
        var steps = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            var open = await _h.ScalarAsync<long>("select count(*) from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance);
            if (open == 0)
            {
                break;
            }

            var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by (assignee_user_id = $2) desc nulls last, created_at limit 1", Ct, instance, approver);
            steps.Add(await _h.ScalarAsync<string>("select step_key from wf.workflow_tasks where id = $1", Ct, task));
            var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }

        return steps;
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-03")]
    public async Task FR_ADM_USR_03_S199_a_requisition_whose_returned_request_was_cancelled_is_a_draft_that_can_be_sent_anew()
    {
        var o = await OrgAsync();
        var id = (await DraftAsync(o)).GetProperty("id").GetGuid();
        async Task<Guid> SendAsync()
        {
            var sent = await _h.PostAsync(o.Recruiter, $"{Root}/requisitions/{id}/submit",
                new { rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.requisitions where id = $1", Ct, id), exceptionReason = "New client contract" }, Ct);
            Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
            return sent.Json.GetProperty("workflowInstanceId").GetGuid();
        }

        var first = await SendAsync();
        await ReturnedRequestSupport.ReturnThenCancelAsync(_h, o.Approver, first, Ct);
        Assert.Equal("draft", await _h.ScalarAsync<string>("select status from hrm.requisitions where id = $1", Ct, id));
        Assert.NotEqual(first, await SendAsync());
    }

    [Fact]
    public async Task FR_HRM_REC_01_FR_XM_32_a_request_without_budget_needs_an_exception_takes_the_budget_owners_step_and_is_numbered_when_approved()
    {
        var o = await OrgAsync();
        var draft = await DraftAsync(o);
        var id = draft.GetProperty("id").GetGuid();
        Assert.Equal(string.Empty, draft.GetProperty("requisitionNo").GetString());

        var check = await _h.GetAsync(o.Recruiter, $"{Root}/requisitions/{id}/check", Ct);
        Assert.True(check.Status == HttpStatusCode.OK, check.Body);
        Assert.Equal("no_budget", check.Json.GetProperty("result").GetString());
        Assert.True(check.Json.GetProperty("exceptionNeeded").GetBoolean());

        var refused = await _h.PostAsync(o.Recruiter, $"{Root}/requisitions/{id}/submit", new { rowVersion = 1 }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.requisition.no_budget", refused.Body, StringComparison.Ordinal);

        var sent = await _h.PostAsync(o.Recruiter, $"{Root}/requisitions/{id}/submit", new { rowVersion = 1, exceptionReason = "New client contract starts next month" }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        Assert.Equal("pending", sent.Json.GetProperty("status").GetString());
        var instance = sent.Json.GetProperty("workflowInstanceId").GetGuid();

        // FR-XM-32: the requester and recruiter (a subject) can never decide it.
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' limit 1", Ct, instance);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(o.Recruiter, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);

        // A pending request keeps what was asked (database rule).
        var change = await _h.PutAsync(o.Recruiter, $"{Root}/requisitions/{id}", new { jobTitle = "Changed", rowVersion = sent.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, change.Status);

        var steps = await ApproveAllAsync(instance, o.Approver);
        Assert.Contains("budget", steps);
        Assert.Contains("hr", steps);
        var approved = await _h.GetAsync(o.Recruiter, $"{Root}/requisitions/{id}", Ct);
        Assert.Equal("approved", approved.Json.GetProperty("status").GetString());
        var number = approved.Json.GetProperty("requisitionNo").GetString()!;
        Assert.StartsWith("REQ-", number, StringComparison.Ordinal);
        Assert.Equal("New client contract starts next month", approved.Json.GetProperty("exceptionReason").GetString());

        // FR-XM-06: the number never changes (database rule refuses it).
        await using var c = await _h.OwnerAsync(ct: Ct);
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.requisitions set requisition_no = 'REQ-X' where id = $1", Ct, id));
        Assert.Equal("ck_requisitions_rules", error.ConstraintName);
    }

    [Fact]
    public async Task FR_HRM_REC_01_with_a_free_place_in_the_budget_no_exception_is_asked_and_the_route_has_no_budget_step()
    {
        var o = await OrgAsync();
        await _h.ExecAsync("""
            insert into hrm.headcount_budgets (id, company_id, org_unit_id, grade_id, sanctioned_count, valid_from, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, null, 2, date '2020-01-01', now(), $4, now(), $4, 1)
            """, Ct, Guid.CreateVersion7(), o.Company, o.Unit, Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        var id = (await DraftAsync(o)).GetProperty("id").GetGuid();
        var check = await _h.GetAsync(o.Recruiter, $"{Root}/requisitions/{id}/check", Ct);
        Assert.Equal("ok", check.Json.GetProperty("result").GetString());
        Assert.False(check.Json.GetProperty("exceptionNeeded").GetBoolean());
        var needless = await _h.PostAsync(o.Recruiter, $"{Root}/requisitions/{id}/submit", new { rowVersion = 1, exceptionReason = "not needed" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, needless.Status);
        var sent = await _h.PostAsync(o.Recruiter, $"{Root}/requisitions/{id}/submit", new { rowVersion = 1 }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var steps = await ApproveAllAsync(sent.Json.GetProperty("workflowInstanceId").GetGuid(), o.Approver);
        Assert.DoesNotContain("budget", steps);

        // Two places, one taken by this request and two more asked: the second request is over the budget.
        var second = (await DraftAsync(o, new { companyId = o.Company, orgUnitId = o.Unit, jobTitle = "Second", headcount = 2 })).GetProperty("id").GetGuid();
        var over = await _h.GetAsync(o.Recruiter, $"{Root}/requisitions/{second}/check", Ct);
        Assert.Equal("no_vacancy", over.Json.GetProperty("result").GetString());
        Assert.Equal(1m, over.Json.GetProperty("reserved").GetDecimal());
    }

    [Fact]
    public async Task FR_HRM_REC_02_a_posting_starts_from_its_template_is_sanitised_has_checked_questions_and_publishing_opens_the_requisition()
    {
        var o = await OrgAsync();
        await using var c = await _h.OwnerAsync(ct: Ct);
        var requisition = (await DraftAsync(o)).GetProperty("id").GetGuid();
        await AccessHarness.ExecAsync(c, "update hrm.requisitions set status = 'pending' where id = $1", Ct, requisition);
        await AccessHarness.ExecAsync(c, "update hrm.requisitions set status = 'approved', requisition_no = 'REQ-T1-' || left(md5($1::text), 6) where id = $1", Ct, requisition);

        var fromTemplate = await _h.PostAsync(o.Recruiter, Root + "/postings", new { requisitionId = requisition, templateCode = "standard" }, Ct);
        Assert.True(fromTemplate.Status == HttpStatusCode.Created, fromTemplate.Body);
        Assert.Contains("<h3>About the role</h3>", fromTemplate.Json.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Equal("Accounts officer", fromTemplate.Json.GetProperty("title").GetString());
        Assert.Matches("^[0-9a-f]{32}$", fromTemplate.Json.GetProperty("publicId").GetString()!);

        var made = await _h.PostAsync(o.Recruiter, Root + "/postings", new
        {
            requisitionId = requisition, title = "Accounts officer (Lahore)", description = "<p onclick=\"steal()\">Join us</p><script>alert(document.cookie)</script><a href=\"javascript:x()\">apply</a>",
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Equal("<p>Join us</p><a>apply</a>", made.Json.GetProperty("description").GetString());
        var id = made.Json.GetProperty("id").GetGuid();

        var bad = await _h.PutAsync(o.Recruiter, $"{Root}/postings/{id}/questions", new
        {
            rowVersion = made.Json.GetProperty("rowVersion").GetInt64(),
            questions = new object[] { new { kind = "text", required = true, text = new { en = "Why?" }, knockout = new { op = "eq", value = "x" } } },
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        var questions = await _h.PutAsync(o.Recruiter, $"{Root}/postings/{id}/questions", new
        {
            rowVersion = made.Json.GetProperty("rowVersion").GetInt64(),
            questions = new object[]
            {
                new { kind = "yes_no", required = true, text = new { en = "Do you hold a degree in accounting?", ur = "کیا آپ کے پاس اکاؤنٹنگ کی ڈگری ہے؟" }, knockout = new { op = "eq", value = false } },
                new { kind = "choice", required = false, text = new { en = "Notice period" }, options = new[] { new { code = "now", label = new Dictionary<string, string> { ["en"] = "Immediately" } }, new { code = "month", label = new Dictionary<string, string> { ["en"] = "One month" } } } },
            },
        }, Ct);
        Assert.True(questions.Status == HttpStatusCode.OK, questions.Body);
        Assert.Equal(2, questions.Json.GetProperty("questions").GetArrayLength());

        var published = await _h.PostAsync(o.Recruiter, $"{Root}/postings/{id}/publish", new { rowVersion = questions.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        Assert.Equal("published", published.Json.GetProperty("status").GetString());
        Assert.Equal("open", await _h.ScalarAsync<string>("select status from hrm.requisitions where id = $1", Ct, requisition));

        // Once published only the closing date moves; the text people applied to stays as it was.
        var retitle = await _h.PutAsync(o.Recruiter, $"{Root}/postings/{id}", new { title = "Other", rowVersion = published.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, retitle.Status);
        var extend = await _h.PutAsync(o.Recruiter, $"{Root}/postings/{id}", new { closesAt = _h.Clock.UtcNow.AddDays(30), rowVersion = published.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(extend.Status == HttpStatusCode.OK, extend.Body);

        // Back to draft while nobody applied; closed for good.
        var back = await _h.PostAsync(o.Recruiter, $"{Root}/postings/{id}/unpublish", new { rowVersion = extend.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(back.Status == HttpStatusCode.OK, back.Body);
        var closed = await _h.PostAsync(o.Recruiter, $"{Root}/postings/{id}/close", new { rowVersion = back.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.job_postings set status = 'published' where id = $1", Ct, id));
        Assert.Equal("ck_job_postings_rules", error.ConstraintName);
    }

    [Fact]
    public async Task FR_HRM_REC_02_a_posting_needs_an_approved_request_and_a_draft_request_cannot_be_posted()
    {
        var o = await OrgAsync();
        var requisition = (await DraftAsync(o)).GetProperty("id").GetGuid();
        var refused = await _h.PostAsync(o.Recruiter, Root + "/postings", new { requisitionId = requisition, title = "x", description = "<p>x</p>" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.posting.requisition_not_approved", refused.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_REC_01_the_hiring_managers_role_sees_only_the_requests_naming_them_and_masked_roles_get_no_candidates()
    {
        var o = await OrgAsync();
        var manager = await _h.UserAsync(Ct, null, "line_manager");
        var other = await DraftAsync(o);
        var list = await _h.GetAsync(manager, $"{Root}/requisitions?companyId={o.Company}", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        Assert.DoesNotContain(other.GetProperty("id").GetGuid().ToString(), list.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(manager, $"{Root}/candidates?companyId={o.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct, null, "payroll_approver"), $"{Root}/applications?companyId={o.Company}", Ct)).Status);
    }
}
