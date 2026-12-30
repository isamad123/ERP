using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Workflow;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice S1.36b through the real API, the payroll job and PostgreSQL: tax declarations with proof verified line by line by somebody else (FR-HRM-PAY-19, FR-XM-32),
/// previous-employer income (FR-HRM-PAY-22, maker-checker), the read-only preview of a new table version on twenty sample employees and the plain-language figures of a
/// result (GHR-08, spec 06a section 17 AC, PAY-32), and the customer's new table version (PAY-21, held for a second person).
/// <para><b>Every table, rule, credit kind and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>, <c>test_*</c>); none stands for any law (AS-4, R-002,
/// R-235). The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaxDeclarationTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly object[] TestCredit = [new { kind = "test_credit", effect = "reduce_tax" }];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> UploadAsync(Guid user, string ownerType, Guid owner)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent(ownerType), "OwnerType" }, { new StringContent(owner.ToString()), "OwnerId" }, { new StringContent("true"), "IsSensitive" } };
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.7\nTEST proof " + Guid.NewGuid() + "\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", "proof.pdf");
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    private Task<Guid> TaskOfAsync(Guid declaration) => _h.ScalarAsync<Guid>("""
        select t.id from wf.workflow_tasks t join hrm.tax_declarations d on d.workflow_instance_id = t.instance_id where d.id = $1 and t.status = 'pending' order by t.created_at desc limit 1
        """, Ct, declaration);

    /// <summary>The first pay period of the current tax year (it started on or before today, so its run is never of a future period).</summary>
    private async Task<(Guid Id, int TaxYear)> CurrentYearFirstPeriodAsync(PayRunRig rig)
    {
        var year = rig.Today.Month >= 7 ? rig.Today.Year : rig.Today.Year - 1;
        return (await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and tax_year = $2 and period_no = 1", Ct, rig.Group, year), year);
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-03")]
    public async Task FR_ADM_USR_03_S199_a_declaration_whose_returned_request_was_cancelled_is_a_draft_that_can_be_sent_anew()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var (_, year) = await CurrentYearFirstPeriodAsync(rig);
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, new DateOnly(year, 7, 1));
        await TaxTestSupport.RuleAsync(_h, rig, slab, credits: TestCredit);
        var employment = await rig.HireAsync(new DateOnly(year, 7, 1).AddDays(-30));
        var employee = await _h.UserAsync(Ct, null, "employee");
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, employee, employment);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var path = $"/api/hrm/me/tax-declarations/{year}";
        var declaration = (await _h.PutAsync(employee, path, new { lines = Array.Empty<object>() }, Ct)).Json.GetProperty("id").GetGuid();
        var proof = await UploadAsync(employee, "hrm.tax_declarations", declaration);
        await _h.PutAsync(employee, path, new { lines = new[] { new { kind = "test_credit", declaredAmount = 6_000m, fileIds = new[] { proof } } } }, Ct);
        async Task<Guid> SendAsync()
        {
            var sent = await _h.PostAsync(employee, path + "/submit", new { }, Ct);
            Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
            return sent.Json.GetProperty("instanceId").GetGuid();
        }

        var first = await SendAsync();
        await ReturnedRequestSupport.ReturnThenCancelAsync(_h, officer, first, Ct);
        Assert.Equal("draft", await _h.ScalarAsync<string>("select status from hrm.tax_declarations where id = $1", Ct, declaration));
        Assert.NotEqual(first, await SendAsync());
    }

    [Fact]
    public async Task FR_HRM_PAY_19_FR_XM_32_an_unverified_declaration_changes_nothing_a_verified_line_lowers_the_next_calculation_and_nobody_verifies_their_own()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var (period, year) = await CurrentYearFirstPeriodAsync(rig);
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, new DateOnly(year, 7, 1));
        await TaxTestSupport.RuleAsync(_h, rig, slab, credits: TestCredit);
        var hired = new DateOnly(year, 7, 1).AddDays(-30);
        var employment = await rig.HireAsync(hired);
        await rig.PayAsync(employment, t.Structure, hired, (t.Basic, 100_000m));
        var employee = await _h.UserAsync(Ct, null, "employee");
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, employee, employment);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");

        // TEST ONLY: 100,000 x 12 = 1,200,000: 30,000; 2,500 in the first period.
        var run = await rig.RunAsync(period);
        await rig.AskAsync(run);
        await rig.RunJobsAsync();
        Assert.Equal(2_500m, await TaxTestSupport.TaxOfAsync(_h, t, run, employment));

        // The employee's page: the current tax year and the credit kinds of their rule; a kind the rule does not allow is refused; a line needs proof to be sent.
        var mine = await _h.GetAsync(employee, "/api/hrm/me/tax-declarations", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        Assert.Equal(year, mine.Json.GetProperty("currentTaxYear").GetInt32());
        Assert.Equal("test_credit", mine.Json.GetProperty("creditKinds")[0].GetString());
        var path = $"/api/hrm/me/tax-declarations/{year}";
        var created = await _h.PutAsync(employee, path, new { lines = Array.Empty<object>() }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var declaration = created.Json.GetProperty("id").GetGuid();
        Assert.Equal("errors.hrm.tax.kind_not_allowed", (await _h.PutAsync(employee, path, new { lines = new[] { new { kind = "test_other", declaredAmount = 1m, fileIds = Array.Empty<Guid>() } } }, Ct)).Json.GetProperty("errors").GetProperty("lines[0].kind")[0].GetString());
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(employee, path, new { lines = new[] { new { kind = "test_credit", declaredAmount = 6_000m, fileIds = Array.Empty<Guid>() } } }, Ct)).Status);
        Assert.Equal("errors.hrm.tax.proof_required", (await _h.PostAsync(employee, path + "/submit", new { }, Ct)).Json.GetProperty("title").GetString());
        Assert.Equal("errors.hrm.tax.not_current_year", (await _h.PutAsync(employee, $"/api/hrm/me/tax-declarations/{year - 1}", new { lines = Array.Empty<object>() }, Ct)).Json.GetProperty("title").GetString());
        var proof = await UploadAsync(employee, "hrm.tax_declarations", declaration);
        var line = (await _h.PutAsync(employee, path, new { lines = new[] { new { kind = "test_credit", declaredAmount = 6_000m, fileIds = new[] { proof } } } }, Ct)).Json.GetProperty("lines")[0].GetProperty("id").GetGuid();
        var submitted = await _h.PostAsync(employee, path + "/submit", new { }, Ct);
        Assert.True(submitted.Status == HttpStatusCode.Accepted, submitted.Body);

        // Unverified: a fresh calculation changes nothing.
        await rig.AskAsync(run, "recalculate", new { freshSnapshot = true });
        await rig.RunJobsAsync();
        Assert.Equal(2_500m, await TaxTestSupport.TaxOfAsync(_h, t, run, employment));

        // Nobody verifies their own: the employee cannot decide the line or the task; approving before every line is decided is refused.
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(employee, $"/api/hrm/tax-declarations/{declaration}/lines/{line}/decide", new { decision = "verify", verifiedAmount = 6_000m }, Ct)).Status);
        var task = await TaskOfAsync(declaration);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(employee, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        var early = await _h.PostAsync(officer, $"/api/wf/tasks/{task}/approve", new { comment = "early" }, Ct);
        Assert.NotEqual(HttpStatusCode.OK, early.Status);
        Assert.True(early.Body.Contains(TaxDeclarationRules.LinesPending, StringComparison.Ordinal), early.Body);

        // The verifier takes 5,000 of the 6,000 (a reason is needed for less) and approves.
        var noReason = await _h.PostAsync(officer, $"/api/hrm/tax-declarations/{declaration}/lines/{line}/decide", new { decision = "verify", verifiedAmount = 5_000m }, Ct);
        Assert.True(noReason.Body.Contains("errors.hrm.tax.reason_required", StringComparison.Ordinal), noReason.Body);
        Assert.Equal("errors.hrm.tax.verified_above_declared", (await _h.PostAsync(officer, $"/api/hrm/tax-declarations/{declaration}/lines/{line}/decide", new { decision = "verify", verifiedAmount = 6_000.01m, reason = "x" }, Ct)).Json.GetProperty("errors").GetProperty("verifiedAmount")[0].GetString());
        var decided = await _h.PostAsync(officer, $"/api/hrm/tax-declarations/{declaration}/lines/{line}/decide", new { decision = "verify", verifiedAmount = 5_000m, reason = "TEST receipt covers 5,000" }, Ct);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal("verified", decided.Json.GetProperty("lines")[0].GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(officer, $"/api/hrm/tax-declarations/{declaration}/lines/{line}/decide", new { decision = "reject", reason = "again" }, Ct)).Status);
        var approved = await _h.PostAsync(officer, $"/api/wf/tasks/{task}/approve", new { comment = "verified" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("verified", await _h.ScalarAsync<string>("select status from hrm.tax_declarations where id = $1", Ct, declaration));

        // The proof of a verified line is on legal hold: the declarant can no longer delete it (review finding 3, CR-109 S1.36b detail n).
        Assert.True(await _h.ScalarAsync<bool>("select legal_hold from doc.files where id = $1", Ct, proof));
        var deleted = await _h.DeleteAsync(employee, $"/api/doc/attachments/{proof}", Ct);
        Assert.Equal(HttpStatusCode.Conflict, deleted.Status);
        Assert.Equal("errors.document.legal_hold", deleted.Text("title"));

        // A decided line never changes, for any login (database rule).
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.tax_declaration_lines set verified_amount = 6000 where id = $1", Ct, line));

        // Verified: the next calculation takes the credit. By hand (TEST rule: reduce_tax, no cap): 30,000 - 5,000 = 25,000; / 12 = 2,083.33 to 2,083 (unit 1).
        await rig.AskAsync(run, "recalculate", new { freshSnapshot = true });
        await rig.RunJobsAsync();
        Assert.Equal(2_083m, await TaxTestSupport.TaxOfAsync(_h, t, run, employment));

        // The verifier's queue lists it; the employee's page shows the decision.
        var queue = await _h.GetAsync(officer, $"/api/hrm/tax-declaration-queue?status=verified&taxYear={year}", Ct);
        Assert.Contains(declaration.ToString(), queue.Body, StringComparison.Ordinal);
        Assert.Contains("TEST receipt covers 5,000", (await _h.GetAsync(employee, "/api/hrm/me/tax-declarations", Ct)).Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task FR_HRM_PAY_19_a_payroll_person_cannot_verify_their_own_declaration_and_a_rejection_rejects_the_pending_lines(bool elsewhere)
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var (_, year) = await CurrentYearFirstPeriodAsync(rig);
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, new DateOnly(year, 7, 1));
        await TaxTestSupport.RuleAsync(_h, rig, slab, credits: TestCredit);
        var employment = await rig.HireAsync(new DateOnly(year, 7, 1).AddDays(-30));
        var officer = await _h.UserAsync(Ct, null, "payroll_officer", "employee");
        var other = await _h.UserAsync(Ct, null, "payroll_officer");
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, officer, employment);
        var path = $"/api/hrm/me/tax-declarations/{year}";
        var declaration = (await _h.PutAsync(officer, path, new { lines = Array.Empty<object>() }, Ct)).Json.GetProperty("id").GetGuid();
        var proof = await UploadAsync(officer, "hrm.tax_declarations", declaration);
        var line = (await _h.PutAsync(officer, path, new { lines = new[] { new { kind = "test_credit", declaredAmount = 1_000m, fileIds = new[] { proof } } } }, Ct)).Json.GetProperty("lines")[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, path + "/submit", new { }, Ct)).Status);

        await _h.LinkAsync(employment, officer, elsewhere, Ct); // sent; what decides is whose it is
        var own = await _h.PostAsync(officer, $"/api/hrm/tax-declarations/{declaration}/lines/{line}/decide", new { decision = "verify", verifiedAmount = 1_000m }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, own.Status);
        Assert.Equal(TaxDeclarationRules.OwnDeclaration, own.Json.GetProperty("title").GetString());
        Assert.False((await _h.GetAsync(officer, $"/api/hrm/tax-declaration-views/{declaration}", Ct)).Json.GetProperty("canDecide").GetBoolean());

        var rejected = await _h.PostAsync(other, $"/api/wf/tasks/{await TaskOfAsync(declaration)}/reject", new { comment = "TEST no receipt" }, Ct);
        Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
        Assert.Equal("rejected", await _h.ScalarAsync<string>("select status from hrm.tax_declaration_lines where id = $1", Ct, line));
        Assert.Equal("rejected", await _h.ScalarAsync<string>("select status from hrm.tax_declarations where id = $1", Ct, declaration));

        // A rejected declaration takes a new line and goes back to draft; the rejected line stays as it was.
        await _h.ExecAsync("update hrm.employments set user_ref = null where user_ref = $1", Ct, officer);
        await _h.LinkAsync(employment, officer, elsewhere: false, Ct); // they write it on their own page
        var again = await _h.PutAsync(officer, path, new { lines = new[] { new { kind = "test_credit", declaredAmount = 900m, fileIds = new[] { proof } } } }, Ct);
        Assert.True(again.Status == HttpStatusCode.OK, again.Body);
        Assert.Equal("draft", again.Json.GetProperty("status").GetString());
        Assert.Equal(2, again.Json.GetProperty("lines").GetArrayLength());
    }

    [Fact]
    public async Task FR_HRM_PAY_22_previous_employer_income_reduces_this_employers_withholding_and_waits_for_a_second_person_when_asked()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, t.Periods[0].Start);
        await TaxTestSupport.RuleAsync(_h, rig, slab);
        var joiner = await rig.HireAsync(t.Periods[3].Start);
        var plain = await rig.HireAsync(t.Periods[3].Start);
        foreach (var e in new[] { joiner, plain })
        {
            await rig.PayAsync(e, t.Structure, t.Periods[3].Start, (t.Basic, 100_000m));
        }

        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var url = $"/api/hrm/employments/{joiner}/previous-employer-income";
        var certificate = await UploadAsync(officer, "hrm.previous_employer_income", joiner);
        var added = await _h.PostAsync(officer, url, new { action = "add", taxYear = t.TaxYear, employerName = "TEST Earlier Employer", taxableIncome = 300_000m, taxDeducted = 7_500m, fileId = certificate }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        Assert.True(await _h.ScalarAsync<bool>("select legal_hold from doc.files where id = $1", Ct, certificate)); // the certificate of an applied row stays (review finding 3)
        Assert.Equal("errors.hrm.tax.previous_duplicate", (await _h.PostAsync(officer, url, new { action = "add", taxYear = t.TaxYear, employerName = "TEST Earlier Employer", taxableIncome = 1m, taxDeducted = 0m }, Ct)).Json.GetProperty("title").GetString());

        // By hand (TEST ONLY), joining in period 4: 300,000 earlier elsewhere + 100,000 + 100,000 x 8 = 1,200,000: 30,000; less 7,500 deducted elsewhere: 22,500 / 9 = 2,500.
        // Without it: 900,000: 15,000 / 9 = 1,666.67 to 1,667.
        var run = await TaxTestSupport.CalculateAsync(t, t.Periods[3]);
        Assert.Equal(2_500m, await TaxTestSupport.TaxOfAsync(_h, t, run, joiner));
        Assert.Equal(1_667m, await TaxTestSupport.TaxOfAsync(_h, t, run, plain));

        // While hrm.pay.change_approval is on, a change waits for a second person; the asker cannot approve it.
        await rig.SettingAsync("hrm.pay.change_approval", true);
        var held = await _h.PostAsync(officer, $"/api/hrm/employments/{plain}/previous-employer-income", new { action = "add", taxYear = t.TaxYear, employerName = "TEST Other", taxableIncome = 300_000m, taxDeducted = 7_500m }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var request = held.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.previous_employer_income where employment_id = $1", Ct, plain));
        Assert.Equal(1, (await _h.GetAsync(officer, $"/api/hrm/employments/{plain}/previous-employer-income", Ct)).Json.GetProperty("pending").GetArrayLength());
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(officer, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);

        // S1.92 (R-2656): an approver whose right to amounts reaches their own only sees and approves nobody else's; whoever may see them leaves an entry in the access log.
        Task<long> Logged(Guid user) => _h.ScalarAsync<long>(
            "select count(*) from aud.access_log where entity_type = 'hrm.previous_employer_income' and entity_id = $2 and actor_user_id = $1 and fields @> array['taxable_income', 'tax_deducted']", Ct, user, plain);
        async Task<string> CardAsync(Guid user) => (await _h.GetAsync(user, "/api/iam/maker-checker-requests/pending", Ct)).Json.GetProperty("toDecide").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == request).ToString();
        string[] rights = ["hrm.previous_employer_income.read", "hrm.previous_employer_income.update"];
        var narrow = await _h.UserAsync(Ct);
        await _h.AssignAsync(narrow, await _h.RoleAsync(Ct, ["hrm.pay.change.approve", "iam.maker_checker_requests.read", .. rights], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(narrow, await _h.RoleAsync(Ct, rights, [("*", "own")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
        var hidden = await CardAsync(narrow);
        Assert.DoesNotContain("300000", hidden, StringComparison.Ordinal);
        Assert.DoesNotContain("7500", hidden, StringComparison.Ordinal);
        Assert.Contains("hrm.pay.change.detail.amount_hidden", hidden, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(narrow, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "unseen" }, Ct)).Status);
        Assert.Equal(0L, await Logged(narrow));
        Assert.Contains("300000", await CardAsync(manager), StringComparison.Ordinal);
        Assert.Equal(1L, await Logged(manager));

        var ok = await _h.PostAsync(manager, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "certificate seen" }, Ct);
        Assert.True(ok.Status == HttpStatusCode.OK, ok.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.previous_employer_income where employment_id = $1", Ct, plain));

        // Someone without the salary class of the amounts sees the rows without them.
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var seen = await _h.GetAsync(hr, url, Ct);
        if (seen.Status == HttpStatusCode.OK)
        {
            Assert.DoesNotContain("300000", Erp.IntegrationTests.Web.Answers.WithoutIds(seen.Body), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FR_HRM_GHR_08_FR_HRM_PAY_21_a_new_table_version_is_previewed_on_twenty_employees_without_writing_and_a_result_explains_its_tax()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, t.Periods[0].Start);
        await TaxTestSupport.RuleAsync(_h, rig, slab);
        var hired = t.Periods[0].Start.AddDays(-30);
        var employees = new List<(Guid Id, decimal Salary)>();
        for (var i = 0; i < 20; i++)
        {
            var e = await rig.HireAsync(hired);
            var salary = 50_000m + (i * 10_000m); // TEST ONLY: 50,000 to 240,000
            await rig.PayAsync(e, t.Structure, hired, (t.Basic, salary));
            employees.Add((e, salary));
        }

        var run = await TaxTestSupport.CalculateAsync(t, t.Periods[0]);
        Assert.Equal("calculated", (await rig.SummaryAsync(run)).GetProperty("status").GetString());

        // A new version of the TEST slab (top rate 20%) from a date years ahead, entered through the table service (no second person while the setting is off).
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var from = rig.Today.AddYears(4);
        var added = await _h.PostAsync(manager, "/api/hrm/pay/tax/tables", new
        {
            code = slab, kind = "slab", companyId = rig.Company, validFrom = PayRunRig.Iso(from), description = new { en = "TEST ONLY fictional slabs", ur = "صرف آزمائش" },
            rows = new object[]
            {
                new { seq = 1, lowerBound = 0m, upperBound = 600_000m, fixedAmount = 0m, rate = 0m },
                new { seq = 2, lowerBound = 600_000m, upperBound = 1_200_000m, fixedAmount = 0m, rate = 0.05m },
                new { seq = 3, lowerBound = 1_200_000m, fixedAmount = 30_000m, rate = 0.20m },
            },
        }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        var version = added.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(manager, "/api/hrm/pay/tax/tables", new
        {
            code = slab, kind = "slab", companyId = rig.Company, validFrom = PayRunRig.Iso(from.AddDays(-1)), description = new { en = "TEST" }, rows = new object[] { new { seq = 1, rate = 0m } },
        }, Ct)).Status); // a version of the code already starts after that date

        var before = await rig.HashesAsync(run);
        var preview = await _h.PostAsync(manager, "/api/hrm/pay/tax/preview", new { runId = run, versionIds = new[] { version } }, Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal(20, preview.Json.GetProperty("employees").GetArrayLength());
        // The salary figures shown are in the access log (review S1.36b finding 5).
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.pay_results' and action = 'view' and actor_user_id = $1 and 'tax' = any(fields) and row_count = 20", Ct, manager));
        var rows = preview.Json.GetProperty("employees").EnumerateArray().ToDictionary(x => x.GetProperty("employmentId").GetGuid());
        foreach (var (id, salary) in employees)
        {
            // By hand (TEST ONLY), first period of twelve: annual 12 x salary; above 1,200,000 the new top rate is 20% instead of 15%.
            var annual = salary * 12;
            decimal Tax(decimal top) => annual <= 600_000m ? 0m : annual <= 1_200_000m ? 0.05m * (annual - 600_000m) : 30_000m + (top * (annual - 1_200_000m));
            var oldTax = decimal.Round(Tax(0.15m) / 12, 0, MidpointRounding.AwayFromZero);
            var newTax = decimal.Round(Tax(0.20m) / 12, 0, MidpointRounding.AwayFromZero);
            Assert.Equal(oldTax, decimal.Parse(rows[id].GetProperty("oldTax").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(newTax, decimal.Parse(rows[id].GetProperty("newTax").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(oldTax, await TaxTestSupport.TaxOfAsync(_h, t, run, id)); // the stored result is the old figure
        }

        Assert.Equal(before, await rig.HashesAsync(run)); // nothing written: snapshots, results and traces unchanged
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(manager, "/api/hrm/pay/tax/preview", new { runId = run, versionIds = new[] { Guid.NewGuid() } }, Ct)).Status);

        // The plain-language figures of one result: 150,000 a month (employee 11): 1,800,000: 120,000; 12 periods; 10,000.
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employees[10].Id);
        var explained = await _h.GetAsync(manager, $"/api/hrm/pay-results/{result}/tax-explanation", Ct);
        Assert.True(explained.Status == HttpStatusCode.OK, explained.Body);
        var b = explained.Json.GetProperty("breakdown");
        Assert.Equal("150000.00", b.GetProperty("thisPeriodRegular").GetString());
        Assert.Equal("1650000.00", b.GetProperty("projected").GetString());
        Assert.Equal("120000.00", b.GetProperty("annualTax").GetString());
        Assert.Equal(12, b.GetProperty("periodsLeft").GetInt32());
        Assert.Equal("10000.00", b.GetProperty("amount").GetString());
        Assert.Contains(slab, explained.Body, StringComparison.Ordinal);

        // The tables list shows both versions, the used one fixed.
        var tables = await _h.GetAsync(manager, $"/api/hrm/pay/tax/tables?code={slab}", Ct);
        Assert.Equal(2, tables.Json.GetProperty("items").GetArrayLength());
        Assert.Contains(tables.Json.GetProperty("items").EnumerateArray(), x => x.GetProperty("fixedReason").ValueKind == JsonValueKind.String);
    }

    [Fact]
    public async Task FR_HRM_PAY_21_a_customers_table_version_waits_for_a_second_payroll_manager_when_asked()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        await rig.SettingAsync("hrm.pay.change_approval", true);
        var (maker, checker) = (await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager"));
        var code = "test.rate_" + Guid.NewGuid().ToString("N")[..8];
        var held = await _h.PostAsync(maker, "/api/hrm/pay/tax/tables", new
        {
            code, kind = "rate", companyId = rig.Company, validFrom = PayRunRig.Iso(rig.Today.AddYears(4)), description = new { en = "TEST ONLY rate" }, rows = new object[] { new { seq = 1, rate = 0.1m } },
        }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_tables where code = $1", Ct, code));
        var request = held.Json.GetProperty("requestId").GetGuid();
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(maker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "checked" }, Ct)).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_table_rows r join hrm.statutory_tables h on h.id = r.table_id where h.code = $1 and r.rate = 0.1", Ct, code));

        // Every change is in the change log (review S1.36b finding 4): a later version, now direct, ends the first one; the version, its row and the ending each have an entry.
        await rig.SettingAsync("hrm.pay.change_approval", false);
        var first = await _h.ScalarAsync<Guid>("select id from hrm.statutory_tables where code = $1", Ct, code);
        var later = await _h.PostAsync(maker, "/api/hrm/pay/tax/tables", new
        {
            code, kind = "rate", companyId = rig.Company, validFrom = PayRunRig.Iso(rig.Today.AddYears(5)), description = new { en = "TEST ONLY rate" }, rows = new object[] { new { seq = 1, rate = 0.2m } },
        }, Ct);
        Assert.True(later.Status == HttpStatusCode.Created, later.Body);
        var second = later.Json.GetProperty("id").GetGuid();
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.statutory_tables' and entity_id = $1 and action = 'create'", Ct, second));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.change_log l join hrm.statutory_table_rows r on r.id = l.entity_id where l.entity_type = 'hrm.statutory_table_rows' and r.table_id = $1", Ct, second));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.statutory_tables' and entity_id = $1 and action = 'update'", Ct, first));

        // A version for all companies needs a grant for all companies (review S1.36b finding 6): a payroll manager of this company only may add the company's version, not one for every company.
        var local = await _h.UserAsync(Ct);
        await _h.AssignAsync(local, await _h.RoleIdAsync("payroll_manager", Ct), rig.Company, rig.Today.AddDays(-1), null, Ct);
        var tenantWide = await _h.PostAsync(local, "/api/hrm/pay/tax/tables", new
        {
            code = code + "w", kind = "rate", validFrom = PayRunRig.Iso(rig.Today.AddYears(4)), description = new { en = "TEST ONLY rate" }, rows = new object[] { new { seq = 1, rate = 0.1m } },
        }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, tenantWide.Status);
        Assert.Equal("errors.hrm.tax.table_tenant_wide_grant", tenantWide.Text("title"));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_tables where code = $1", Ct, code + "w"));
        var companyOwn = await _h.PostAsync(local, "/api/hrm/pay/tax/tables", new
        {
            code = code + "c", kind = "rate", companyId = rig.Company, validFrom = PayRunRig.Iso(rig.Today.AddYears(4)), description = new { en = "TEST ONLY rate" }, rows = new object[] { new { seq = 1, rate = 0.1m } },
        }, Ct);
        Assert.True(companyOwn.Status == HttpStatusCode.Created, companyOwn.Body);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), "/api/hrm/pay/tax/tables", new { code }, Ct)).Status);
    }
}
