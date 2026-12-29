#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Separations;

/// <summary>
/// The probation review with a form (G30, CR-254; FR-HRM-ONB-12, FR-HRM-PRF-03, GHR-02, GHR-06, FR-XM-05, FR-XM-32) through the real API, with the shipped roles <c>line_manager</c>,
/// <c>hr_admin</c> and <c>employee</c>. <b>Every question, mark and text here is FICTIONAL and for tests only.</b>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class ProbationFormTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string ManagerWord = "TEST-MANAGER-WORD";
    private const string HrWord = "TEST-HR-WORD";
    private const string Prefix = "errors.hrm.separations.";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A company whose probation policy names a form; <paramref name="Hr"/> and <paramref name="SecondHr"/> hold the shipped role hr_admin.</summary>
    private sealed record Rig(ReportOrg Org, Guid Hr, Guid SecondHr, Guid Manager, Guid ManagerEmployment, Guid Person, Guid Employment, Guid Record, string Form)
    {
        public string Address => $"/api/hrm/probations/{Record}/review-form";

        public string Proposal => $"/api/hrm/probations/{Record}/proposal";
    }

    private async Task<string> FormAsync(Guid hr, Guid company, string purpose = "probation_review", bool publish = true)
    {
        var code = "PR" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var form = await _h.PostAsync(hr, "/api/hrm/forms", new { companyId = company, code, nameI18n = new { en = "Probation form", ur = "آزمائشی مدت کا فارم" }, purpose }, Ct);
        Assert.True(form.Status == HttpStatusCode.Created, form.Body);
        var draft = (await _h.GetAsync(hr, $"/api/hrm/forms/{form.Json.GetProperty("id").GetGuid()}/detail", Ct)).Json.GetProperty("versions").EnumerateArray().Single();
        var version = draft.GetProperty("id").GetGuid();
        var schema = new
        {
            scales = new[] { new { code = "five", name = new { en = "Five points", ur = "پانچ درجے" }, min = 1, max = 5 } },
            blocks = new object[]
            {
                new { id = "s_work", kind = "section", label = new { en = "The work", ur = "کام" }, access = new[] { "employee", "manager" } },
                new { id = "quality", kind = "competency", label = new { en = "Quality of work", ur = "کام کا معیار" }, scale = "five", weight = 3, mandatory = true },
                new { id = "team", kind = "competency", label = new { en = "Teamwork", ur = "ٹیم ورک" }, scale = "five", weight = 1, mandatory = true },
                new { id = "s_mgr", kind = "section", label = new { en = "Manager only", ur = "صرف مینیجر" }, access = new[] { "manager" } },
                new { id = "note", kind = "long_text", label = new { en = "Your recommendation", ur = "آپ کی سفارش" }, mandatory = false },
                new { id = "s_hr", kind = "section", label = new { en = "HR", ur = "ایچ آر" }, access = new[] { "hr" } },
                new { id = "papers", kind = "yes_no", label = new { en = "Papers complete", ur = "کاغذات مکمل" }, mandatory = true },
                new { id = "hr_mark", kind = "competency", label = new { en = "Conduct", ur = "رویہ" }, scale = "five", weight = 10, mandatory = false },
                new { id = "hr_note", kind = "text", label = new { en = "Note of HR", ur = "ایچ آر کا نوٹ" }, mandatory = false },
            },
        };
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(hr, $"/api/hrm/form-versions/{version}/schema", new { schema, rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        if (publish)
        {
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"/api/hrm/form-versions/{version}/publish", null, Ct)).Status);
        }

        return code;
    }

    private async Task<Rig> RigAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var form = await FormAsync(o.Approver, o.Company);
        await _h.ProbationAsync(o.Approver, o.Company, Ct, extra: new { months = 3, extensionMonthsMax = 3, reviewForm = form });
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (employment, person) = await o.HireAsync("employee", managerEmployment);
        return new Rig(o, o.Approver, await _h.UserAsync(Ct, null, "hr_admin"), manager, managerEmployment, person, employment, await RecordAsync(employment), form);
    }

    private Task<Guid> RecordAsync(Guid employment) => _h.ScalarAsync<Guid>("select id from hrm.probation_records where employment_id = $1 and status in ('in_progress', 'extended')", Ct, employment);

    private async Task<Guid> StartAsync(Guid user, string address)
    {
        var started = await _h.PostAsync(user, address, null, Ct);
        Assert.True(started.Status == HttpStatusCode.Created, started.Body);
        return started.Json.GetProperty("responseId").GetGuid();
    }

    private async Task<JsonElement> DetailAsync(Guid user, Guid response)
    {
        var got = await _h.GetAsync(user, $"/api/hrm/form-responses/{response}/detail", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return got.Json;
    }

    private async Task<Answer> SaveAsync(Guid user, Guid response, object answers) => await _h.PutAsync(user, $"/api/hrm/form-responses/{response}/answers",
        new { answers, rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.form_responses where id = $1", Ct, response) }, Ct);

    /// <summary>Quality 4 (weight 3) and teamwork 2 (weight 1): 14 / 4 = 3.5, worked out by hand.</summary>
    private static readonly object Filled = new { quality = new { rating = 4, comment = "steady" }, team = new { rating = 2 }, note = ManagerWord };

    private async Task<Guid> ProposedAsync(Rig r, string outcome = "confirm", string? comments = "fine", DateOnly? extendTo = null)
    {
        var response = await StartAsync(r.Manager, r.Address);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Manager, response, Filled)).Status);
        await ProposeAsync(r, outcome, comments, extendTo);
        return response;
    }

    private async Task ProposeAsync(Rig r, string outcome = "confirm", string? comments = "fine", DateOnly? extendTo = null, Guid? by = null)
    {
        var sent = await _h.PostAsync(by ?? r.Manager, r.Proposal, new { outcome, comments, extendTo = extendTo is { } d ? Iso(d) : null, formRowVersion = await FormVersionAsync(r) }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
    }

    /// <summary>The version of the form as the list gives it to whoever proposes; null without a form.</summary>
    private async Task<long?> FormVersionAsync(Rig r) =>
        await _h.ScalarAsync<long>("select coalesce(f.row_version, 0) from hrm.probation_records p left join hrm.form_responses f on f.id = p.review_form_response_id where p.id = $1", Ct, r.Record) is var version and > 0 ? version : null;

    private async Task<Answer> DecideAsync(Rig r, Guid user, string verb)
    {
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join hrm.probation_records p on p.workflow_instance_id = t.instance_id
            where p.id = $1 and t.status = 'pending' order by t.created_at desc limit 1
            """, Ct, r.Record);
        return await _h.PostAsync(user, $"/api/wf/tasks/{task}/{verb}", new { comment = "looked at" }, Ct);
    }

    private Task<string> StatusAsync(Guid response) => _h.ScalarAsync<string>("select status from hrm.form_responses where id = $1", Ct, response);

    [Fact]
    public async Task G30_FR_HRM_ONB_12_the_manager_and_HR_sign_the_form_of_a_probation_review_with_the_proposal_and_the_approval()
    {
        var r = await RigAsync();

        // The list says that a form is needed; without it, and with a required question open, nothing is proposed.
        async Task<JsonElement> RowAsync(Guid user) =>
            (await _h.GetAsync(user, "/api/hrm/probations?pageSize=200", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == r.Record).Clone();
        var before = (await RowAsync(r.Manager)).GetProperty("reviewForm");
        Assert.Equal((true, "not_started"), (before.GetProperty("required").GetBoolean(), before.GetProperty("status").GetString()));
        Assert.Equal("Probation form", before.GetProperty("name").GetProperty("en").GetString());
        var none = await _h.PostAsync(r.Manager, r.Proposal, new { outcome = "confirm" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, Prefix + "review_form_first"), (none.Status, none.Text("title")));

        var response = await StartAsync(r.Manager, r.Address);
        var again = await _h.PostAsync(r.Manager, r.Address, null, Ct);
        Assert.Equal((HttpStatusCode.OK, response), (again.Status, again.Json.GetProperty("responseId").GetGuid()));
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Manager, response, new { quality = new { rating = 4 } })).Status);
        var open = await _h.PostAsync(r.Manager, r.Proposal, new { outcome = "confirm", formRowVersion = await FormVersionAsync(r) }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, Prefix + "review_form_incomplete"), (open.Status, open.Text("title")));

        // It is not sent by itself: the signature is the proposal.
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Manager, response, Filled)).Status);
        var alone = await _h.PostAsync(r.Manager, $"/api/hrm/form-responses/{response}/submit", null, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.form.response.with_proposal"), (alone.Status, alone.Text("title")));
        await ProposeAsync(r);
        Assert.Equal("submitted", await StatusAsync(response));
        Assert.Equal(3.5m, await _h.ScalarAsync<decimal>("select score from hrm.form_responses where id = $1", Ct, response));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from wf.workflow_instances i join hrm.probation_records p on p.workflow_instance_id = i.id where p.id = $1", Ct, r.Record));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from wf.workflow_instances where document_id = $1", Ct, response)); // no second route beside the proposal's
        Assert.Equal(HttpStatusCode.Conflict, (await SaveAsync(r.Manager, response, Filled)).Status);

        // HR reads what the manager wrote, and cannot approve before HR's own required question has an answer.
        var hrView = await DetailAsync(r.Hr, response);
        Assert.Contains(ManagerWord, hrView.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(["papers", "hr_mark", "hr_note"], hrView.GetProperty("hrQuestions").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal((r.Record, false, false), (hrView.GetProperty("probationId").GetGuid(), hrView.GetProperty("canEdit").GetBoolean(), hrView.GetProperty("mayBeginAnew").GetBoolean()));
        Assert.True((await RowAsync(r.Hr)).GetProperty("reviewForm").GetProperty("hrOpen").GetBoolean());
        Web.WebAnswers.Same("probation-form", hrView, "status", "contextType", "kind", "hrQuestions");
        Web.WebAnswers.Same("probation-reviews", (await _h.GetAsync(r.Manager, "/api/hrm/probations", Ct)).Json, "status", "proposedOutcome");
        var early = await DecideAsync(r, r.Hr, "approve");
        Assert.True(early.Body.Contains(Prefix + "review_form_hr_open", StringComparison.Ordinal), early.Body);
        Assert.Equal("submitted", await StatusAsync(response));

        // HR answers HR's questions and nothing else; the marks of HR never change the score the manager may see.
        var foreign = await SaveAsync(r.Hr, response, new { quality = new { rating = 1 } });
        Assert.Equal(HttpStatusCode.BadRequest, foreign.Status);
        var saved = await SaveAsync(r.Hr, response, new { papers = true, hr_mark = new { rating = 1 }, hr_note = HrWord });
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        var managers = (await DetailAsync(r.Manager, response)).GetRawText();
        Assert.Contains(ManagerWord, managers, StringComparison.Ordinal);
        Assert.DoesNotContain(HrWord, managers, StringComparison.Ordinal);
        Assert.DoesNotContain("hr_mark", managers, StringComparison.Ordinal);
        Assert.Equal(3.5m, await _h.ScalarAsync<decimal>("select score from hrm.form_responses where id = $1", Ct, response));

        var signed = await DecideAsync(r, r.Hr, "approve");
        Assert.True(signed.Status == HttpStatusCode.OK, signed.Body);
        Assert.Equal("locked", await StatusAsync(response));
        foreach (var reader in new[] { r.Manager, r.Hr, r.Person })
        {
            Assert.Contains(response.ToString(), (await _h.GetAsync(reader, "/api/hrm/form-responses/mine", Ct)).Body, StringComparison.Ordinal);
        }

        Assert.Equal("confirmed", await _h.ScalarAsync<string>("select status from hrm.probation_records where id = $1", Ct, r.Record));
        Assert.Equal(HttpStatusCode.Conflict, (await SaveAsync(r.Hr, response, new { papers = false })).Status);

        // The person reads the signed review in the sections open to the employee, and nothing of the manager's own or HR's.
        var own = (await DetailAsync(r.Person, response)).GetRawText();
        Assert.Contains("steady", own, StringComparison.Ordinal);
        Assert.DoesNotContain(ManagerWord, own, StringComparison.Ordinal);
        Assert.DoesNotContain(HrWord, own, StringComparison.Ordinal);
        Assert.DoesNotContain(r.Record.ToString(), JsonSerializer.Serialize((await DetailAsync(r.Person, response)).GetProperty("probationId")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task G30_FR_HRM_ONB_12_a_proposal_refused_or_sent_back_opens_the_form_again_and_can_be_made_anew()
    {
        var r = await RigAsync();
        var response = await ProposedAsync(r);

        // Refused: a draft again, and a new proposal takes the same form.
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "reject")).Status);
        Assert.Equal("draft", await StatusAsync(response));
        await ProposeAsync(r);

        // Sent back: what was proposed stays for the correction; only the proposer sends it again, on the same request.
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.probation_records where id = $1", Ct, r.Record);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "return")).Status);
        Assert.Equal("draft", await StatusAsync(response));
        var row = (await _h.GetAsync(r.Manager, "/api/hrm/probations?pageSize=200", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == r.Record);
        Assert.Equal((false, true, "confirm"), (row.GetProperty("waiting").GetBoolean(), row.GetProperty("sentBack").GetBoolean(), row.GetProperty("proposedOutcome").GetString()));
        var other = await _h.PostAsync(r.SecondHr, r.Proposal, new { outcome = "confirm" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, other.Status);
        Assert.Equal("draft", await StatusAsync(response));
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Manager, response, new { quality = new { rating = 5 }, team = new { rating = 5 } })).Status);
        await ProposeAsync(r);
        Assert.Equal(instance, await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.probation_records where id = $1", Ct, r.Record));
        Assert.Equal(5m, await _h.ScalarAsync<decimal>("select score from hrm.form_responses where id = $1", Ct, response));

        // Sent back once more and then withdrawn: the request ends (R-3123) and the next proposal is a new one.
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "return")).Status);
        var withdrawn = await _h.PostAsync(r.Manager, $"/api/wf/instances/{instance}/withdraw", new { reason = "later" }, Ct);
        Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        Assert.True(await _h.ScalarAsync<bool>("select proposed_outcome is null and workflow_instance_id is null from hrm.probation_records where id = $1", Ct, r.Record));
        await ProposeAsync(r);
        Assert.NotEqual(instance, await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.probation_records where id = $1", Ct, r.Record));
    }

    [Fact]
    public async Task G30_FR_HRM_ONB_12_after_an_extension_the_next_review_has_a_form_of_its_own_and_the_first_stays_signed()
    {
        var r = await RigAsync();
        var end = await _h.ScalarAsync<DateOnly>("select end_date from hrm.probation_records where id = $1", Ct, r.Record);
        var first = await ProposedAsync(r, "extend", "more time", end.AddMonths(1));
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Hr, first, new { papers = true })).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "approve")).Status);

        var form = (await _h.GetAsync(r.Manager, r.Address, Ct)).Json.GetProperty("reviewForm");
        Assert.Equal("not_started", form.GetProperty("status").GetString());
        var early = await _h.PostAsync(r.Manager, r.Proposal, new { outcome = "confirm" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, Prefix + "review_form_first"), (early.Status, early.Text("title")));
        var second = await StartAsync(r.Manager, r.Address);
        Assert.NotEqual(first, second);
        Assert.Equal(("locked", "draft"), (await StatusAsync(first), await StatusAsync(second)));
        Assert.Contains(ManagerWord, (await DetailAsync(r.Hr, first)).GetRawText(), StringComparison.Ordinal);

        // The approved extension is done: it waits for nobody, and the second review is proposed and signed like the first.
        Assert.DoesNotContain(r.Record.ToString(), (await _h.GetAsync(r.Hr, "/api/hrm/probations?waiting=true&pageSize=200", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Manager, second, Filled)).Status);
        await ProposeAsync(r);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Hr, second, new { papers = true })).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "approve")).Status);
        Assert.Equal(("locked", "confirmed"), (await StatusAsync(second), await _h.ScalarAsync<string>("select status from hrm.probation_records where id = $1", Ct, r.Record)));
    }

    [Fact]
    public async Task G30_R_1748_FR_HRM_ONB_12_the_person_finds_no_trace_of_the_form_before_an_exit_it_leads_to_is_accepted()
    {
        var r = await RigAsync();
        var response = await ProposedAsync(r, "not_confirm", "not enough");
        string[] pages =
        [
            $"/api/hrm/form-responses/{response}/detail", "/api/hrm/form-responses/mine", $"/api/hrm/form-responses/mine?contextType=probation&contextId={r.Record}", r.Address, "/api/hrm/probations",
            $"/api/aud/history/hrm.probation_records/{r.Record}", $"/api/aud/history/hrm.form_responses/{response}",
        ];
        async Task NothingAsync(Guid who)
        {
            foreach (var page in pages)
            {
                var got = await _h.GetAsync(who, page, Ct);
                Assert.True(!got.Body.Contains(response.ToString(), StringComparison.Ordinal) && !got.Body.Contains("not_confirm", StringComparison.Ordinal) && !got.Body.Contains("steady", StringComparison.Ordinal), page + ": " + got.Body);
            }
        }

        // The person also holds the shipped role of HR: they are never HR for themself.
        await _h.AssignAsync(r.Person, await _h.ScalarAsync<Guid>("select id from iam.roles where code = 'hr_admin' and source = 'module'", Ct), null, _h.Today.AddDays(-1), null, Ct);
        await NothingAsync(r.Person);
        Assert.Equal(HttpStatusCode.NotFound, (await SaveAsync(r.Person, response, new { papers = true })).Status);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Hr, response, new { papers = true })).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "approve")).Status);
        Assert.Equal("locked", await StatusAsync(response));
        await NothingAsync(r.Person);
        Assert.DoesNotContain(r.Record.ToString(), (await _h.GetAsync(r.Person, "/api/hrm/probation-records?limit=200", Ct)).Body, StringComparison.Ordinal);

        var exit = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join hrm.separations s on s.workflow_instance_id = t.instance_id where s.source_probation_id = $1 and t.status = 'pending'", Ct, r.Record);
        var accepted = await _h.PostAsync(r.SecondHr, $"/api/wf/tasks/{exit}/approve", new { comment = "agreed" }, Ct);
        Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
        Assert.Contains("steady", (await DetailAsync(r.Person, response)).GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task G30_FR_HRM_ONB_12_FR_XM_32_who_writes_the_form_and_no_way_round_it()
    {
        var r = await RigAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.Person, r.Address, null, Ct)).Status); // no right to propose
        var (_, stranger) = await r.Org.HireAsync("line_manager");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(stranger, r.Address, null, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(stranger, r.Address, Ct)).Status);

        // HR begins it: the manager does not take it over; HR writes both parts.
        var hrs = await StartAsync(r.Hr, r.Address);
        var taken = await _h.PostAsync(r.Manager, r.Address, null, Ct);
        Assert.Equal((HttpStatusCode.Conflict, Prefix + "review_form_other"), (taken.Status, taken.Text("title")));
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Hr, hrs, new { quality = new { rating = 3 }, team = new { rating = 3 }, papers = true })).Status);
        var notHis = await _h.PostAsync(r.Manager, r.Proposal, new { outcome = "confirm" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, Prefix + "review_form_other"), (notHis.Status, notHis.Text("title")));

        // Nobody ends the review past the form: not by the direct actions, not by a confirmation entered as a job change.
        var direct = $"/api/hrm/employments/{r.Employment}/probation";
        var version = await _h.ScalarAsync<long>("select row_version from hrm.probation_records where id = $1", Ct, r.Record);
        var employment = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, r.Employment);
        foreach (var (path, body) in new (string, object)[]
        {
            (direct + "/extend", new { extendedTo = Iso(r.Org.Today.AddYears(1)), rowVersion = version }), (direct + "/not-confirm", new { rowVersion = version }), (direct + "/confirm", new { rowVersion = employment }),
        })
        {
            var refused = await _h.PostAsync(r.Hr, path, body, Ct);
            Assert.Equal((HttpStatusCode.Conflict, Prefix + "review_form_decides"), (refused.Status, refused.Text("title")));
        }

        var change = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Employment}/events", new { kind = "confirmation", reasonCode = "probation_completed", effectiveDate = Iso(r.Org.Today), rowVersion = employment }, Ct);
        Assert.True(change.Status == HttpStatusCode.BadRequest && change.Body.Contains("review_form_decides", StringComparison.Ordinal), change.Body);
        Assert.Equal("in_progress", await _h.ScalarAsync<string>("select status from hrm.probation_records where id = $1", Ct, r.Record));

        // A second person of HR signs what the first proposed; nobody signs their own proposal.
        var sent = await _h.PostAsync(r.Hr, r.Proposal, new { outcome = "confirm", formRowVersion = await FormVersionAsync(r) }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        Assert.NotEqual(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "approve")).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.SecondHr, "approve")).Status);
        Assert.Equal("locked", await StatusAsync(hrs));
    }

    [Fact]
    public async Task G30_FR_HRM_ONB_12_a_new_line_manager_begins_the_form_anew()
    {
        var r = await RigAsync();
        var old = await StartAsync(r.Manager, r.Address);
        var (nextEmployment, next) = await r.Org.HireAsync("line_manager");
        await _h.ExecAsync("update hrm.employment_assignments set manager_employment_id = $2 where employment_id = $1", Ct, r.Employment, nextEmployment);
        var response = await StartAsync(next, r.Address);
        Assert.NotEqual(old, response);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.form_responses where id = $1", Ct, old));
        Assert.Equal(nextEmployment, await _h.ScalarAsync<Guid>("select respondent_employment_id from hrm.form_responses where id = $1", Ct, response));
    }

    [Fact]
    public async Task G30_FR_HRM_ONB_12_the_policy_names_only_a_published_probation_form_of_its_company_and_without_one_a_review_is_as_before()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var elsewhere = await ReportOrg.CreateAsync(_h, withPolicy: false);
        foreach (var code in new[] { "NO_SUCH", await FormAsync(o.Approver, o.Company, "custom"), await FormAsync(o.Approver, o.Company, publish: false), await FormAsync(o.Approver, elsewhere.Company) })
        {
            var refused = await _h.PostAsync(o.Approver, "/api/hrm/policies", new
            {
                companyId = o.Company, policyType = "probation", code = "P" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), name = new { en = "Probation" }, parameters = new { months = 3, reviewForm = code },
            }, Ct);
            Assert.True(refused.Status == HttpStatusCode.BadRequest && refused.Body.Contains("errors.hrm.policy.review_form_unknown", StringComparison.Ordinal), refused.Body);
        }

        await _h.ProbationAsync(o.Approver, o.Company, Ct);
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (employment, _) = await o.HireAsync("employee", managerEmployment);
        var record = await RecordAsync(employment);
        var start = await _h.PostAsync(manager, $"/api/hrm/probations/{record}/review-form", null, Ct);
        Assert.Equal((HttpStatusCode.Conflict, Prefix + "review_form_none"), (start.Status, start.Text("title")));
        Assert.Equal(JsonValueKind.Null, (await _h.GetAsync(manager, $"/api/hrm/probations/{record}/review-form", Ct)).Json.GetProperty("reviewForm").ValueKind);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(manager, $"/api/hrm/probations/{record}/proposal", new { outcome = "confirm" }, Ct)).Status);
    }
}
