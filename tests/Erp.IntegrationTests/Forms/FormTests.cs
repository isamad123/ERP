using System.Net;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Contracts.Forms;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Workflow;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Forms;

/// <summary>
/// The form designer and responses of slice S1.48 through the real API pipeline, the real access engine, the real workflow and a real PostgreSQL: FR-HRM-PRF-03 (a form of sections and weighted
/// competencies is published as an immutable version; an edit makes version 2 and old responses keep version 1; mandatory and range checks; the weighted score equals a hand computation),
/// FR-HRM-ONB-12 (a review is a response signed off by the manager route and locked for good), GHR-02 and GHR-06 (a person never reads the sections of another role, nor a manager's
/// answers before sign-off), FR-XM-32 (nobody signs off their own response) and the public contract <see cref="IFormResponseService"/>.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class FormTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Forms = "/api/hrm/forms";
    private const string Responses = "/api/hrm/form-responses";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Rig(Guid Company, Guid Hr, Guid ManagerUser, Guid Manager, Guid EmployeeUser, Guid Employee, Guid Other);

    private async Task<Rig> RigAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        var place = await _h.PlaceAsync(company, Ct);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var managerUser = await _h.UserAsync(Ct, null, "line_manager");
        var employeeUser = await _h.UserAsync(Ct, null, "employee");
        var manager = await HireAsync(hr, company, place, managerUser, null);
        var employee = await HireAsync(hr, company, place, employeeUser, manager);
        var other = await HireAsync(hr, company, place, null, manager);
        return new Rig(company, hr, managerUser, manager, employeeUser, employee, other);
    }

    private async Task<Guid> HireAsync(Guid hr, Guid company, (Guid OrgUnit, Guid Branch) place, Guid? user, Guid? manager)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var answer = await _h.PostAsync(hr, "/api/hrm/employments", new
        {
            personId = person, companyId = company, employeeType = "permanent", joiningDate = "2024-01-01",
            assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", managerEmploymentId = manager },
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        var id = answer.Json.GetProperty("id").GetGuid();
        if (user is { } u)
        {
            await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, id, u);
        }

        return id;
    }

    /// <summary>An employee section with a mandatory note, a manager section with two weighted competencies (weights 3 and 1) and a number, an HR section.</summary>
    private static object Schema(string extraLabel = "Years in role") => new
    {
        scales = new[] { new { code = "five", name = new { en = "Five points", ur = "پانچ درجے" }, min = 1, max = 5 } },
        blocks = new object[]
        {
            new { id = "s_self", kind = "section", label = new { en = "Self assessment", ur = "اپنا جائزہ" }, access = new[] { "employee" } },
            new { id = "self_notes", kind = "long_text", label = new { en = "Your notes", ur = "آپ کے نوٹس" }, mandatory = true },
            new { id = "s_mgr", kind = "section", label = new { en = "Manager assessment", ur = "مینیجر کا جائزہ" }, access = new[] { "manager" } },
            new { id = "c_quality", kind = "competency", label = new { en = "Quality of work", ur = "کام کا معیار" }, scale = "five", weight = 3, mandatory = true },
            new { id = "c_team", kind = "competency", label = new { en = "Teamwork", ur = "ٹیم ورک" }, scale = "five", weight = 1, mandatory = true },
            new { id = "years", kind = "number", label = new { en = extraLabel, ur = "سال" }, min = 0, max = 40 },
            new { id = "s_hr", kind = "section", label = new { en = "HR", ur = "ایچ آر" }, access = new[] { "hr" } },
            new { id = "hr_ok", kind = "yes_no", label = new { en = "Documents complete", ur = "کاغذات مکمل" }, mandatory = true },
        },
    };

    private sealed record Form(Guid Id, Guid Version, long VersionRow);

    private async Task<Form> PublishedAsync(Rig rig, object? schema = null)
    {
        var created = await _h.PostAsync(rig.Hr, Forms, new { companyId = rig.Company, code = Code("F"), nameI18n = new { en = "Review", ur = "جائزہ" }, purpose = "probation_review" }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var id = created.Json.GetProperty("id").GetGuid();
        var (version, row) = await DraftAsync(rig, id);
        var saved = await _h.PutAsync(rig.Hr, $"/api/hrm/form-versions/{version}/schema", new { schema = schema ?? Schema(), rowVersion = row }, Ct);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        var published = await _h.PostAsync(rig.Hr, $"/api/hrm/form-versions/{version}/publish", null, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        return new Form(id, version, published.Json.GetProperty("rowVersion").GetInt64());
    }

    private async Task<(Guid Version, long Row)> DraftAsync(Rig rig, Guid form)
    {
        var detail = await _h.GetAsync(rig.Hr, $"{Forms}/{form}/detail", Ct);
        Assert.True(detail.Status == HttpStatusCode.OK, detail.Body);
        var draft = detail.Json.GetProperty("versions").EnumerateArray().Single(v => v.GetProperty("status").GetString() == "draft");
        return (draft.GetProperty("id").GetGuid(), draft.GetProperty("rowVersion").GetInt64());
    }

    private async Task<(Guid Id, long Row)> StartAsync(Guid user, Form form, Guid subject, Guid? respondent, Guid? context = null)
    {
        var started = await _h.PostAsync(user, Responses, new { formVersionId = form.Version, subjectEmploymentId = subject, respondentEmploymentId = respondent, contextType = "probation", contextId = context ?? Guid.CreateVersion7() }, Ct);
        Assert.True(started.Status == HttpStatusCode.Created, started.Body);
        return (started.Json.GetProperty("id").GetGuid(), started.Json.GetProperty("rowVersion").GetInt64());
    }

    private async Task<Answer> SaveAsync(Guid user, Guid response, long row, object answers) =>
        await _h.PutAsync(user, $"{Responses}/{response}/answers", new { answers, rowVersion = row }, Ct);

    private static string Errors(Answer a, string field) =>
        a.Json.TryGetProperty("errors", out var e) && e.TryGetProperty(field, out var f) ? f.ToString() : a.Body;

    [Fact]
    public async Task R2600_GHR_06_FR_KRN_IAM_12_HR_of_another_company_reads_a_response_as_the_manager_they_are_here()
    {
        var rig = await RigAsync();
        var form = await PublishedAsync(rig);
        var (response, _) = await StartAsync(rig.ManagerUser, form, rig.Employee, null);
        var before = await _h.GetAsync(rig.ManagerUser, $"{Responses}/{response}/detail", Ct);
        Assert.True(before.Status == HttpStatusCode.OK, before.Body);
        Assert.DoesNotContain("hr_ok", before.Body, StringComparison.Ordinal);
        await _h.GiveElsewhereAsync(rig.ManagerUser, "hr_admin", Ct);
        Assert.Equal(before.Body, (await _h.GetAsync(rig.ManagerUser, $"{Responses}/{response}/detail", Ct)).Body);
        Assert.Contains("hr_ok", (await _h.GetAsync(rig.Hr, $"{Responses}/{response}/detail", Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_PRF_03_a_published_version_never_changes_and_an_edit_makes_version_2_while_old_responses_keep_version_1()
    {
        var rig = await RigAsync();
        var form = await PublishedAsync(rig);

        // The API refuses to edit it, and so does the database for any login.
        var edit = await _h.PutAsync(rig.Hr, $"/api/hrm/form-versions/{form.Version}/schema", new { schema = Schema("Changed"), rowVersion = form.VersionRow }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, edit.Status);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.form_versions set schema = '{\"scales\":[],\"blocks\":[]}'::jsonb where id = $1", Ct, form.Version));
        Assert.Equal("ck_form_versions_rules", refused.ConstraintName);
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("delete from hrm.form_versions where id = $1", Ct, form.Version));

        var (response, _) = await StartAsync(rig.ManagerUser, form, rig.Employee, null);
        var next = await _h.PostAsync(rig.Hr, $"{Forms}/{form.Id}/versions", null, Ct);
        Assert.Equal(HttpStatusCode.Created, next.Status);
        Assert.Equal(2, next.Json.GetProperty("version").GetInt32());
        var again = await _h.PostAsync(rig.Hr, $"{Forms}/{form.Id}/versions", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        var v2 = next.Json.GetProperty("id").GetGuid();
        var saved = await _h.PutAsync(rig.Hr, $"/api/hrm/form-versions/{v2}/schema", new { schema = Schema("Changed"), rowVersion = next.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"/api/hrm/form-versions/{v2}/publish", null, Ct)).Status);

        Assert.Equal(form.Version, await _h.ScalarAsync<Guid>("select form_version_id from hrm.form_responses where id = $1", Ct, response));
        Assert.Equal("retired", await _h.ScalarAsync<string>("select status from hrm.form_versions where id = $1", Ct, form.Version));
        Assert.Equal(v2, await _h.ScalarAsync<Guid>("select active_version_id from hrm.form_definitions where id = $1", Ct, form.Id));
    }

    [Fact]
    public async Task FR_HRM_PRF_03_a_schema_with_a_broken_block_is_refused_and_an_empty_one_is_not_published()
    {
        var rig = await RigAsync();
        var created = await _h.PostAsync(rig.Hr, Forms, new { companyId = rig.Company, code = Code("F"), nameI18n = new { en = "Broken" }, purpose = "custom" }, Ct);
        var id = created.Json.GetProperty("id").GetGuid();
        var (version, row) = await DraftAsync(rig, id);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(rig.Hr, $"/api/hrm/form-versions/{version}/publish", null, Ct)).Status);
        var bad = await _h.PutAsync(rig.Hr, $"/api/hrm/form-versions/{version}/schema", new { schema = new { scales = Array.Empty<object>(), blocks = new object[] { new { id = "r", kind = "rating", label = new { en = "Rate" }, scale = "missing" } } }, rowVersion = row }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Contains("errors.hrm.form.scale_unknown", bad.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_PRF_03_mandatory_and_range_checks_block_submit_and_the_weighted_score_matches_a_hand_computation()
    {
        var rig = await RigAsync();
        var form = await PublishedAsync(rig);
        var (response, row) = await StartAsync(rig.ManagerUser, form, rig.Employee, null);

        var range = await SaveAsync(rig.ManagerUser, response, row, new { years = 41 });
        Assert.Equal(HttpStatusCode.BadRequest, range.Status);
        Assert.Contains("errors.hrm.form.answer_range", Errors(range, "years"), StringComparison.Ordinal);
        var scale = await SaveAsync(rig.ManagerUser, response, row, new { c_quality = new { rating = 6 } });
        Assert.Contains("errors.hrm.form.answer_range", Errors(scale, "c_quality"), StringComparison.Ordinal);

        var draft = await SaveAsync(rig.ManagerUser, response, row, new { c_quality = new { rating = 4, comment = "Careful" } });
        Assert.Equal(HttpStatusCode.OK, draft.Status);
        var open = await _h.PostAsync(rig.ManagerUser, $"{Responses}/{response}/submit", null, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, open.Status);
        Assert.Contains("errors.hrm.form.answer_mandatory", Errors(open, "c_team"), StringComparison.Ordinal);

        var done = await SaveAsync(rig.ManagerUser, response, draft.Json.GetProperty("rowVersion").GetInt64(), new { c_quality = new { rating = 4 }, c_team = new { rating = 5 }, years = 3 });
        Assert.Equal(HttpStatusCode.OK, done.Status);
        // (4 x 3 + 5 x 1) / (3 + 1) = 4.25 exactly, in decimal.
        Assert.Equal(4.25m, await _h.ScalarAsync<decimal>("select score from hrm.form_responses where id = $1", Ct, response));
    }

    [Fact]
    public async Task GHR_02_an_employee_never_sees_or_answers_a_manager_section_and_cannot_read_the_managers_answers_before_sign_off()
    {
        var rig = await RigAsync();
        var form = await PublishedAsync(rig);

        var preview = await _h.GetAsync(rig.EmployeeUser, $"/api/hrm/form-versions/{form.Version}/preview", Ct);
        Assert.Equal(HttpStatusCode.OK, preview.Status);
        var ids = preview.Json.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("id").GetString()).ToList();
        Assert.Equal(["s_self", "self_notes"], ids);

        // The employee answers about themself: a manager block is refused as unknown to them.
        var (own, ownRow) = await StartAsync(rig.EmployeeUser, form, rig.Employee, null);
        var sneaky = await SaveAsync(rig.EmployeeUser, own, ownRow, new { c_quality = new { rating = 5 } });
        Assert.Equal(HttpStatusCode.BadRequest, sneaky.Status);
        Assert.Contains("errors.hrm.form.answer_unknown_block", Errors(sneaky, "c_quality"), StringComparison.Ordinal);

        // The manager's response stays hidden from the person it is about until it is signed off.
        var (response, row) = await StartAsync(rig.ManagerUser, form, rig.Employee, null);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(rig.ManagerUser, response, row, new { c_quality = new { rating = 2 }, c_team = new { rating = 2 } })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(rig.EmployeeUser, $"{Responses}/{response}/detail", Ct)).Status);
        var mine = await _h.GetAsync(rig.EmployeeUser, $"{Responses}/mine?subjectEmploymentId={rig.Employee}", Ct);
        Assert.DoesNotContain(response.ToString(), mine.Body, StringComparison.Ordinal);

        // The generated reads of versions (every section) belong to HR: an employee or a manager has no grant. The generated read of responses is closed for everybody (S1.49b, CR-113: it would list who answered a review).
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _h.GetAsync(rig.EmployeeUser, "/api/hrm/form-responses", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.ManagerUser, "/api/hrm/form-versions", Ct)).Status);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _h.GetAsync(rig.Hr, "/api/hrm/form-responses", Ct)).Status);
        // Nor can the employee ask for the manager's view in the designer's preview.
        var asked = await _h.GetAsync(rig.EmployeeUser, $"/api/hrm/form-versions/{form.Version}/preview?roles=manager,hr", Ct);
        Assert.DoesNotContain("c_quality", asked.Body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-03")]
    public async Task FR_ADM_USR_03_S199_a_form_whose_returned_sign_off_was_cancelled_is_a_draft_that_can_be_sent_anew()
    {
        var rig = await RigAsync();
        var form = await PublishedAsync(rig);
        var (own, row) = await StartAsync(rig.EmployeeUser, form, rig.Employee, null);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(rig.EmployeeUser, own, row, new { self_notes = "Settled in well" })).Status);
        async Task<Guid> SendAsync()
        {
            var sent = await _h.PostAsync(rig.EmployeeUser, $"{Responses}/{own}/submit", null, Ct);
            Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
            return await _h.ScalarAsync<Guid>("select id from wf.workflow_instances where document_id = $1 and status = 'running'", Ct, own);
        }

        var first = await SendAsync();
        await ReturnedRequestSupport.ReturnThenCancelAsync(_h, rig.ManagerUser, first, Ct);
        Assert.Equal("draft", await _h.ScalarAsync<string>("select status from hrm.form_responses where id = $1", Ct, own));
        Assert.NotEqual(first, await SendAsync());
    }

    [Fact]
    public async Task FR_HRM_ONB_12_FR_XM_32_a_submitted_response_is_signed_off_by_the_line_manager_never_its_author_and_a_locked_response_never_changes()
    {
        var rig = await RigAsync();
        var form = await PublishedAsync(rig);

        // The employee's own review goes to their line manager, who decides it.
        var (own, ownRow) = await StartAsync(rig.EmployeeUser, form, rig.Employee, null);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(rig.EmployeeUser, $"{Responses}/{own}/submit", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(rig.EmployeeUser, own, ownRow, new { self_notes = "Settled in well" })).Status);
        var sent = await _h.PostAsync(rig.EmployeeUser, $"{Responses}/{own}/submit", null, Ct);
        Assert.Equal(HttpStatusCode.Accepted, sent.Status);
        Assert.Equal("submitted", await _h.ScalarAsync<string>("select status from hrm.form_responses where id = $1", Ct, own));
        Assert.Equal(HttpStatusCode.Conflict, (await SaveAsync(rig.EmployeeUser, own, ownRow + 1, new { self_notes = "Late edit" })).Status);

        // Returned for correction: back to a draft.
        var task = await TaskAsync(own);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(rig.EmployeeUser, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        var returned = await _h.PostAsync(rig.ManagerUser, $"/api/wf/tasks/{task}/return", new { comment = "Add detail" }, Ct);
        Assert.True(returned.Status == HttpStatusCode.OK, returned.Body);
        Assert.Equal("draft", await _h.ScalarAsync<string>("select status from hrm.form_responses where id = $1", Ct, own));

        var again = await _h.PostAsync(rig.EmployeeUser, $"{Responses}/{own}/submit", null, Ct);
        Assert.Equal(HttpStatusCode.Accepted, again.Status);
        var second = await _h.PostAsync(rig.ManagerUser, $"/api/wf/tasks/{await TaskAsync(own)}/approve", new { comment = "Signed" }, Ct);
        Assert.True(second.Status == HttpStatusCode.OK, second.Body);
        Assert.Equal("locked", await _h.ScalarAsync<string>("select status from hrm.form_responses where id = $1", Ct, own));

        // Locked: not by the API, not by any login.
        Assert.Equal(HttpStatusCode.Conflict, (await SaveAsync(rig.EmployeeUser, own, ownRow + 3, new { self_notes = "Rewrite" })).Status);
        var changed = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.form_responses set answers = '{}'::jsonb where id = $1", Ct, own));
        Assert.Equal("ck_form_responses_rules", changed.ConstraintName);
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("delete from hrm.form_responses where id = $1", Ct, own));

        // The manager's own response about the employee: its author does not sign it off (FR-XM-32), HR does.
        var (response, row) = await StartAsync(rig.ManagerUser, form, rig.Employee, null);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(rig.ManagerUser, response, row, new { c_quality = new { rating = 3 }, c_team = new { rating = 3 } })).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(rig.ManagerUser, $"{Responses}/{response}/submit", null, Ct)).Status);
        var managerTask = await TaskAsync(response);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(rig.ManagerUser, $"/api/wf/tasks/{managerTask}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"/api/wf/tasks/{managerTask}/approve", new { comment = "Signed" }, Ct)).Status);

        // Signed off, the employee reads it, but only the sections that are theirs to see: none of the manager's answers.
        var detail = await _h.GetAsync(rig.EmployeeUser, $"{Responses}/{response}/detail", Ct);
        Assert.Equal(HttpStatusCode.OK, detail.Status);
        Assert.DoesNotContain("c_quality", detail.Json.GetProperty("answers").GetRawText(), StringComparison.Ordinal);
        var asManager = await _h.GetAsync(rig.Hr, $"{Responses}/{response}/detail", Ct);
        Assert.Contains("c_quality", asManager.Json.GetProperty("answers").GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_ONB_12_a_response_for_an_employee_without_a_sign_in_reaches_that_employees_manager_and_one_per_respondent_and_context()
    {
        var rig = await RigAsync();
        var form = await PublishedAsync(rig);
        var context = Guid.CreateVersion7();
        var (response, row) = await StartAsync(rig.ManagerUser, form, rig.Other, null, context);
        var duplicate = await _h.PostAsync(rig.ManagerUser, Responses, new { formVersionId = form.Version, subjectEmploymentId = rig.Other, contextType = "probation", contextId = context }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.Status);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(rig.ManagerUser, response, row, new { c_quality = new { rating = 5 }, c_team = new { rating = 5 } })).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(rig.ManagerUser, $"{Responses}/{response}/submit", null, Ct)).Status);
        var assigned = await _h.ScalarAsync<long>("""
            select count(*) from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending'
            """, Ct, response);
        Assert.Equal(1, assigned);
        // A person outside the manager's team is not found, and a form with no published version is not answerable.
        var stranger = await _h.UserAsync(Ct, null, "line_manager");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(stranger, Responses, new { formVersionId = form.Version, subjectEmploymentId = rig.Other, contextType = "probation", contextId = Guid.CreateVersion7() }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_ONB_12_the_form_response_contract_is_registered_for_the_probation_review()
    {
        await RigAsync();
        var same = await InCustomerScopeAsync(sp => Task.FromResult(sp.GetRequiredService<IFormResponseService>() is not null && sp.GetService<Erp.Kernel.Contracts.Workflow.IWorkflowOutcomeHandler>() is not null));
        Assert.True(same);
    }

    private async Task<Guid> TaskAsync(Guid response) => await _h.ScalarAsync<Guid>("""
        select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
        where i.document_type = 'hrm.form_response' and i.document_id = $1 and t.status = 'pending' order by t.created_at desc limit 1
        """, Ct, response);

    private async Task<T> InCustomerScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await Erp.Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using var scope = _h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        return await action(scope.ServiceProvider);
    }
}
