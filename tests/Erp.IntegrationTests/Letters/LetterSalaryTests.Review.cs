using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Letters;

/// <summary>What the review of G9 asked for (R-3520 to R-3526; FR-HRM-DOC-04, -05, -07, -08, FR-XM-32, GHR-05), with the shipped roles.</summary>
public sealed partial class LetterSalaryTests
{
    /// <summary>The same structure with another share of house rent from a day on.</summary>
    private async Task HouseRentAsync(Rig r, Structure s, decimal percent, int daysAgo) => await AgreedAsync(r, _h.PutAsync(r.Org.Hr, "/api/hrm/salary-structures/" + s.Id, new
    {
        rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.salary_structures where id = $1", Ct, s.Id),
        components = new
        {
            validFrom = ReportOrg.Iso(r.Org.Today.AddDays(-daysAgo)),
            items = new object[]
            {
                new { componentId = s.Basic, evaluationOrder = 1, isMandatory = true, currencyCode = "PKR" },
                new { componentId = s.House, evaluationOrder = 2, defaultPercent = percent, isMandatory = false, currencyCode = "PKR" },
                new { componentId = s.Overtime, evaluationOrder = 3, defaultAmount = 500m, isMandatory = false, currencyCode = "PKR" },
            },
        },
    }, Ct));

    private async Task<Answer> CancelAsync(Guid user, JsonElement letter, bool reissue = false) =>
        await _h.PostAsync(user, $"{Letters}/{letter.GetProperty("id").GetGuid()}/cancel", new { reason = "No longer true", reissue, rowVersion = letter.GetProperty("rowVersion").GetInt64() }, Ct);

    private Task<string> StatusAsync(JsonElement letter) => _h.ScalarAsync<string>("select status from hrm.employee_letters where id = $1", Ct, letter.GetProperty("id").GetGuid());

    /// <summary>The company's own text of a letter type, in force at once.</summary>
    private async Task OwnTextAsync(Rig r, string type, string body)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var code = "letter_" + type;
        var own = await _h.ScalarAsync<Guid?>("select id from doc.templates where code = $1 and language = 'en' and company_id = $2", Ct, code, r.Org.Company);
        if (own is null)
        {
            var made = await _h.PostAsync(admin, "/api/doc/templates", new { code, name = new { en = "Own" }, kind = "letter", entityType = "hrm.employee_letters", language = "en", outputFormat = "pdf", companyId = r.Org.Company, body }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            own = made.Json.GetProperty("id").GetGuid();
        }
        else
        {
            var next = await _h.PostAsync(admin, $"/api/doc/templates/{own}/versions", new { body }, Ct);
            Assert.True((int)next.Status is >= 200 and < 300, next.Body);
        }

        var draft = (await _h.GetAsync(admin, $"/api/doc/templates/{own}/versions", Ct)).Json.EnumerateArray().Single(v => v.GetProperty("status").GetString() == "draft");
        var active = await _h.PostAsync(admin, $"/api/doc/templates/versions/{draft.GetProperty("id").GetGuid()}/activate", new { rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(active.Status == HttpStatusCode.OK, active.Body);
    }

    [Fact]
    public async Task R3520_FR_HRM_DOC_04_a_raise_starts_from_the_salary_of_the_day_before_it()
    {
        var r = await SetUpAsync();
        var s = await StructureAsync(r);
        await AgreeAsync(r, s, 100_000m, 85);
        await HouseRentAsync(r, s, 60m, -3); // before the raise begins the person has 160,000
        await AgreeAsync(r, s, 120_000m, -10);
        var letter = await DraftAsync(r, r.Payroll, "increment");
        Assert.Contains("changes from PKR 160,000.00 to PKR 192,000.00 per month", await PdfAsync(r.Payroll, letter.GetProperty("id").GetGuid()), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ cancelling (R-3521)

    /// <summary>A type of letter says who handles it (X3, R-3353): the letters about discipline are HR's, whatever roles payroll holds.</summary>
    [Theory]
    [InlineData("warning")]
    [InlineData("show_cause")]
    public async Task X3_FR_HRM_DOC_05_a_letter_about_discipline_is_made_and_read_by_HR_and_by_no_payroll_role(string type)
    {
        var r = await SetUpAsync();
        var made = await _h.PostAsync(r.Hr, Letters, new { employmentId = r.Employment, letterType = type, language = "en", text = "TEST-DISCIPLINE" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Contains("TEST-DISCIPLINE", await PdfAsync(r.Hr, id), StringComparison.Ordinal);
        foreach (var role in new[] { "payroll_manager", "payroll_officer", "payroll_approver", "finance_approver", "line_manager" })
        {
            var user = await _h.UserAsync(Ct, null, role);
            Assert.NotEqual(HttpStatusCode.Created, (await _h.PostAsync(user, Letters, new { employmentId = r.Employment, letterType = type, language = "en", text = "x" }, Ct)).Status);
            foreach (var path in new[] { $"{Letters}/{id}", $"{Letters}/{id}/preview" })
            {
                Assert.NotEqual(HttpStatusCode.OK, (await _h.GetAsync(user, path, Ct)).Status);
            }

            Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(user, $"{Letters}?employmentId={r.Employment}", Ct)).Body, StringComparison.Ordinal);
            Assert.NotEqual(HttpStatusCode.OK, (await CancelAsync(user, made.Json)).Status);
        }

        // One that stated a salary before the type became HR's stays closed to payroll; HR, who does not see salaries, may only cancel it (R-3521). Such a type never states one again.
        await _h.ExecAsync("update hrm.employee_letters set contains_salary = true where id = $1", Ct, id);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.GetAsync(r.Payroll, $"{Letters}/{id}", Ct)).Status);
        Assert.True((await _h.GetAsync(r.Hr, $"{Letters}?employmentId={r.Employment}", Ct)).Json.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id).GetProperty("cancelOnly").GetBoolean());
        var row = (await _h.GetAsync(r.Hr, "/api/hrm/letter-types", Ct)).Json.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("code").GetString() == type);
        Assert.Equal("hr", row.GetProperty("handledBy").GetString());
        if (type == "warning")
        {
            Web.WebAnswers.Same("letter-type-warning", row, "code", "handledBy", "salary"); // the page is tested with this very answer (R-3441)
        }

        var stated = await _h.PutAsync(r.Hr, "/api/hrm/letter-types/" + type, new { salary = "optional", rowVersion = row.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, stated.Status);
        Assert.Contains("errors.hrm.letters.hr_only_no_salary", stated.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task R3521_FR_HRM_DOC_08_HR_cancels_a_draft_that_is_no_longer_true_without_reading_it()
    {
        var r = await SetUpAsync();
        var s = await StructureAsync(r);
        await AgreeAsync(r, s, 100_000m, 85);
        var draft = await DraftAsync(r, r.Payroll, "salary_certificate", text: "TEST-WORDS 145,000");
        await AgreeAsync(r, s, 120_000m, 5);
        var id = draft.GetProperty("id").GetGuid();
        var listed = (await _h.GetAsync(r.Hr, $"{Letters}?employmentId={r.Employment}", Ct)).Json.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id);
        Assert.True(listed.GetProperty("cancelOnly").GetBoolean());
        Assert.False((await _h.GetAsync(r.Payroll, $"{Letters}?employmentId={r.Employment}", Ct)).Json.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id).GetProperty("cancelOnly").GetBoolean());
        foreach (var path in new[] { $"{Letters}/{id}", $"{Letters}/{id}/preview" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Hr, path, Ct)).Status);
        }

        foreach (var action in new[] { "submit", "issue" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await ActAsync(r.Hr, draft, action)).Status);
        }

        // The next draft would copy words they may not read.
        var again = await CancelAsync(r.Hr, draft, reissue: true);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.letters.salary_right"), (again.Status, Error(again)));
        Assert.Equal("draft", await StatusAsync(draft));
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        Assert.Equal(HttpStatusCode.Forbidden, (await CancelAsync(officer, draft)).Status);
        var cancelled = await CancelAsync(r.Hr, draft);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.DoesNotContain("145", cancelled.Body.Replace(id.ToString(), string.Empty, StringComparison.Ordinal).Replace(r.Employment.ToString(), string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal("cancelled", await StatusAsync(draft));
    }

    /// <summary>HR makes these kinds too, without the salary, so nothing but the closed draft itself stops a new one with its words.</summary>
    [Theory]
    [InlineData("offer")]
    [InlineData("increment")]
    public async Task R3521_FR_HRM_DOC_08_HR_does_not_put_a_new_letter_in_the_place_of_a_draft_it_may_only_cancel(string type)
    {
        var r = await SetUpAsync();
        var s = await StructureAsync(r);
        await AgreeAsync(r, s, 100_000m, 85);
        await AgreeAsync(r, s, 120_000m, 5);
        var draft = await DraftAsync(r, r.Payroll, type, text: "TEST-WORDS 174,000");
        Assert.True(draft.GetProperty("containsSalary").GetBoolean());
        var again = await CancelAsync(r.Hr, draft, reissue: true);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.letters.salary_right"), (again.Status, Error(again)));
        Assert.Equal("draft", await StatusAsync(draft));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.employee_letters where employment_id = $1", Ct, r.Employment));
        Assert.DoesNotContain("TEST-WORDS", (await _h.GetAsync(r.Hr, $"{Letters}?employmentId={r.Employment}", Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task R3521_FR_HRM_DOC_05_a_payroll_manager_cancels_an_approved_letter_and_puts_a_new_one_in_the_place_of_an_issued_one()
    {
        var r = await SetUpAsync();
        var s = await StructureAsync(r);
        await AgreeAsync(r, s, 100_000m, 85);
        var draft = await DraftAsync(r, r.Payroll, "increment");
        var issued = (await ActAsync(r.Payroll, await DraftAsync(r, r.Payroll, "salary_certificate"), "issue")).Json;
        await AgreeAsync(r, s, 120_000m, 5);
        draft = await DraftAsync(r, r.Payroll, "increment");
        var submitted = (await ActAsync(r.Payroll, draft, "submit")).Json;
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1", Ct, submitted.GetProperty("workflowInstanceId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Second, $"/api/wf/tasks/{task}/approve", new { }, Ct)).Status);
        await AgreeAsync(r, s, 130_000m, 1);
        var approved = await LetterAsync(r.Payroll, draft.GetProperty("id").GetGuid());
        var stale = await ActAsync(r.Payroll, approved, "issue");
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.letters.salary_changed"), (stale.Status, Error(stale)));
        Assert.Equal(HttpStatusCode.NotFound, (await CancelAsync(r.Hr, approved)).Status); // no longer a draft: payroll's
        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(r.Payroll, approved)).Status);
        Assert.Equal("cancelled", await StatusAsync(approved));

        var replaced = await CancelAsync(r.Payroll, issued, reissue: true);
        Assert.True(replaced.Status == HttpStatusCode.OK, replaced.Body);
        Assert.Equal("cancelled", await StatusAsync(issued));
        var next = replaced.Json.GetProperty("reissued");
        Assert.Equal(issued.GetProperty("id").GetGuid(), next.GetProperty("replacesLetterId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(r.Payroll, next, "issue")).Status);
        Assert.Contains("188,500.00", await PdfAsync(r.User, next.GetProperty("id").GetGuid()), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the text of the company (R-3522)

    [Fact]
    public async Task R3522_FR_HRM_DOC_04_a_certificate_whose_own_text_prints_no_salary_is_not_made_and_one_that_reads_it_under_another_name_is_checked()
    {
        var r = await SetUpAsync();
        var s = await StructureAsync(r);
        await AgreeAsync(r, s, 100_000m, 85);
        var before = await DraftAsync(r, r.Payroll, "salary_certificate");
        await OwnTextAsync(r, "salary_certificate", "<p>{{ employee.full_name }} is paid as agreed.</p>");
        var refused = await _h.PostAsync(r.Payroll, Letters, new { employmentId = r.Employment, letterType = "salary_certificate", language = "en" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.letters.salary_not_printed"), (refused.Status, Error(refused)));
        await _h.ExecAsync("update hrm.employee_letters set template_id = (select id from doc.templates where code = 'letter_salary_certificate' and language = 'en' and company_id = $2) where id = $1", Ct, before.GetProperty("id").GetGuid(), r.Org.Company);
        var late = await ActAsync(r.Payroll, before, "issue"); // the text was changed after the draft
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.letters.salary_not_printed"), (late.Status, Error(late)));

        await OwnTextAsync(r, "salary_certificate", "<p>{{ s = salary }}{{ s.currency }} {{ s.gross | math.format \"N2\" }}</p>");
        var draft = await DraftAsync(r, r.Payroll, "salary_certificate");
        Assert.Contains("PKR 145,000.00", await PdfAsync(r.Payroll, draft.GetProperty("id").GetGuid()), StringComparison.Ordinal);
        await AgreeAsync(r, s, 120_000m, 5);
        var changed = await ActAsync(r.Payroll, draft, "issue");
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.letters.salary_changed"), (changed.Status, Error(changed)));
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(r.Payroll, await DraftAsync(r, r.Payroll, "salary_certificate"), "issue")).Status);
    }

    [Fact]
    public async Task R3522_FR_HRM_DOC_04_a_certificate_whose_own_text_prints_the_parts_alone_is_made_and_its_total_is_their_sum()
    {
        var r = await SetUpAsync();
        var s = await StructureAsync(r);
        await AgreeAsync(r, s, 100_000.50m, 85); // 45 % is 45,000.225: payroll pays 45,000.23
        var shipped = await DraftAsync(r, r.Payroll, "salary_certificate");
        Assert.Equal((145_000.73m, 145_000.73m), (await _h.ScalarAsync<decimal>("select (data #>> '{salary,gross}')::numeric from hrm.employee_letters where id = $1", Ct, shipped.GetProperty("id").GetGuid()),
            await _h.ScalarAsync<decimal>("select sum((p ->> 'pay_amount')::numeric) from hrm.employee_letters l, jsonb_array_elements(l.data #> '{salary,parts}') p where l.id = $1", Ct, shipped.GetProperty("id").GetGuid())));

        await OwnTextAsync(r, "salary_certificate", "<table>{{ for p in salary.parts }}<tr><td>{{ p.pay_name }}</td><td>{{ p.pay_amount | math.format \"N2\" }}</td></tr>{{ end }}</table>");
        var draft = await DraftAsync(r, r.Payroll, "salary_certificate");
        Assert.True(draft.GetProperty("containsSalary").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(r.Payroll, draft, "issue")).Status);
        Assert.Contains("45,000.23", await PdfAsync(r.User, draft.GetProperty("id").GetGuid()), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Hr, $"{Letters}/{draft.GetProperty("id").GetGuid()}", Ct)).Status);
    }

    // ------------------------------------------------------------------ what a letter keeps (R-3523)

    private static string[] Kept(JsonElement data) => [.. data.GetProperty("salary").EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => p.Name).Order(StringComparer.Ordinal)];

    private static readonly string[] CertificateKeeps = ["currency", "frequency", "from", "gross", "parts", "variable_parts"];

    [Fact]
    public async Task R3523_FR_HRM_DOC_08_a_letter_keeps_the_fields_its_text_prints()
    {
        var r = await SetUpAsync();
        var s = await StructureAsync(r);
        await AgreeAsync(r, s, 100_000m, 85);
        await AgreeAsync(r, s, 120_000m, -30); // agreed, from next month
        var draft = await DraftAsync(r, r.Payroll, "salary_certificate");
        var id = draft.GetProperty("id").GetGuid();
        Assert.Equal(CertificateKeeps, Kept(JsonDocument.Parse(await _h.ScalarAsync<string>("select data::text from hrm.employee_letters where id = $1", Ct, id)).RootElement));

        // The answer follows the same rule, whatever is stored.
        await _h.ExecAsync("""
            update hrm.employee_letters set data = jsonb_set(data, '{salary}', (data->'salary') || jsonb_build_object('raise_gross', 174000, 'raise_currency', 'PKR', 'raise_from', $2::text, 'previous_gross', 145000)) where id = $1
            """, Ct, id, ReportOrg.Iso(r.Org.Today.AddDays(30)));
        Assert.Equal(CertificateKeeps, Kept((await _h.GetAsync(r.Payroll, $"{Letters}/{id}", Ct)).Json.GetProperty("data")));
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(r.Payroll, draft, "issue")).Status);
        var own = await _h.GetAsync(r.User, $"{Letters}/{id}", Ct);
        Assert.Equal(CertificateKeeps, Kept(own.Json.GetProperty("data")));
        Assert.DoesNotContain("174000", Erp.IntegrationTests.Web.Answers.WithoutIds(own.Body), StringComparison.Ordinal);
        Assert.DoesNotContain("174000", await CopyAsync(r.Org, r.Employment, r.User), StringComparison.Ordinal);

        // The increment letter is the one that tells of it.
        var raise = await DraftAsync(r, r.Payroll, "increment");
        Assert.Contains("changes from PKR 145,000.00 to PKR 174,000.00", await PdfAsync(r.Payroll, raise.GetProperty("id").GetGuid()), StringComparison.Ordinal);
        await OwnTextAsync(r, "offer", "<p>{{ salary.gross }}{{ if salary.raise_gross }} then {{ salary.raise_gross }}{{ end }}</p>");
        Assert.DoesNotContain("174", await PdfAsync(r.Payroll, (await DraftAsync(r, r.Payroll, "offer")).GetProperty("id").GetGuid()), StringComparison.Ordinal);
    }

    /// <summary>The letters in the person's copy of their own data, as text.</summary>
    private async Task<string> CopyAsync(ReportOrg o, Guid employment, Guid user)
    {
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using var scope = _h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
        var section = await scope.ServiceProvider.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(x => x.ModuleCode == "hrm").ExportAsync(new PersonalDataSubject(person, [employment], [user], o.Hr), Ct);
        return string.Concat(section.Tables.Where(t => t.Table == "hrm.employee_letters").SelectMany(t => t.Rows).Select(x => x.ToJsonString()));
    }

    [Fact]
    [Trait("Requirement", "GHR-05")]
    public async Task R3525_GHR_05_the_copy_of_a_persons_data_holds_the_letters_they_have_been_given()
    {
        var r = await SetUpAsync();
        var waiting = await DraftAsync(r, r.Hr, "warning", text: "TEST-NOT-GIVEN");
        Assert.DoesNotContain("TEST-NOT-GIVEN", await CopyAsync(r.Org, r.Employment, r.User), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Accepted, (await ActAsync(r.Hr, waiting, "submit")).Status);
        var given = await DraftAsync(r, r.Hr, "experience", text: "TEST-GIVEN");
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(r.Hr, given, "issue")).Status);
        var copy = await CopyAsync(r.Org, r.Employment, r.User);
        Assert.DoesNotContain("TEST-NOT-GIVEN", copy, StringComparison.Ordinal);
        Assert.DoesNotContain(waiting.GetProperty("id").GetString()!, copy, StringComparison.Ordinal);
        Assert.Contains("TEST-GIVEN", copy, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ letters about oneself (R-3524)

    [Theory]
    [InlineData("payroll_manager", "salary_certificate")]
    [InlineData("hr_admin", "experience")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task R3524_FR_XM_32_a_letter_about_a_person_is_made_by_somebody_else(string role, string type)
    {
        var r = await SetUpAsync();
        var s = await StructureAsync(r);
        var (mine, me) = await r.Org.HireAsync(role);
        await _h.AssignAsync(me, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct);
        // A second employment of the same person, linked to no user.
        await _h.ExecAsync("update hrm.employments set person_id = (select person_id from hrm.employments where id = $1), user_ref = null, is_primary = false where id = $2", Ct, mine, r.Employment);
        await AgreeAsync(r with { Employment = mine }, s, 100_000m, 85);
        await AgreeAsync(r, s, 100_000m, 85);
        var colleague = role == "hr_admin" ? r.Hr : r.Payroll;
        foreach (var employment in new[] { mine, r.Employment })
        {
            var refused = await _h.PostAsync(me, Letters, new { employmentId = employment, letterType = type, text = "To whom it may concern" }, Ct);
            Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.letters.own_letter"), (refused.Status, Error(refused)));

            // A colleague's draft about them is neither read, worded, sent, issued nor cancelled by them.
            var draft = await DraftAsync(r with { Employment = employment }, colleague, type);
            var id = draft.GetProperty("id").GetGuid();
            var version = draft.GetProperty("rowVersion").GetInt64();
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(me, $"{Letters}/{id}", Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(me, $"{Letters}/{id}/text", new { text = "mine", rowVersion = version }, Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await ActAsync(me, draft, "submit")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await ActAsync(me, draft, "issue")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await CancelAsync(me, draft)).Status);
            var issued = await ActAsync(colleague, draft, "issue");
            Assert.True(issued.Status == HttpStatusCode.OK, issued.Body);
            var cancelled = await CancelAsync(me, issued.Json);
            Assert.True(cancelled.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, cancelled.Body);
            Assert.Equal("issued", await StatusAsync(draft));
        }

        // Their own request still works, without words; the certificate waits for a colleague.
        var asked = await _h.PostAsync(me, $"{Letters}/requests", new { letterType = type, language = "en" }, Ct);
        Assert.True((int)asked.Status is 200 or 201, asked.Body);
        if (type == "salary_certificate")
        {
            Assert.Equal(HttpStatusCode.NotFound, (await ActAsync(me, asked.Json, "issue")).Status);
            Assert.Equal(HttpStatusCode.OK, (await ActAsync(colleague, asked.Json, "issue")).Status);
        }

        Assert.Equal("issued", await StatusAsync(asked.Json));
    }

    [Fact]
    [Trait("Requirement", "FR-XM-32")]
    public async Task R3524_FR_XM_32_the_approval_of_a_letter_is_never_the_persons_own_whichever_employment_it_names()
    {
        var r = await SetUpAsync();
        var (mine, me) = await r.Org.HireAsync("hr_admin");
        await _h.ExecAsync("update hrm.employments set person_id = (select person_id from hrm.employments where id = $1), user_ref = null, is_primary = false where id = $2", Ct, mine, r.Employment);
        var submitted = await ActAsync(r.Hr, await DraftAsync(r, r.Hr, "confirmation"), "submit");
        Assert.True(submitted.Status == HttpStatusCode.Accepted, submitted.Body);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1", Ct, submitted.Json.GetProperty("workflowInstanceId").GetGuid());
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(me, $"/api/wf/tasks/{task}/approve", new { }, Ct)).Status);
        Assert.Equal("pending_approval", await StatusAsync(submitted.Json));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(await _h.UserAsync(Ct, null, "hr_admin"), $"/api/wf/tasks/{task}/approve", new { }, Ct)).Status);
    }

    // ------------------------------------------------------------------ who sees which kind, and at every step (R-3526)

    [Fact]
    public async Task R3526_FR_HRM_DOC_08_a_reissue_asks_what_making_the_letter_asks_before_anything_is_cancelled()
    {
        var r = await SetUpAsync();
        await AgreeAsync(r, await StructureAsync(r), 100_000m, 85);
        var issued = (await ActAsync(r.Hr, await DraftAsync(r, r.Hr, "experience"), "issue")).Json;
        _undo.Add(async () => await ChangeTypeAsync(r.Hr, "experience", new { salary = "none", rowVersion = await TypeVersionAsync(r.Hr, "experience") }));
        await ChangeTypeAsync(r.Hr, "experience", new { salary = "required", rowVersion = await TypeVersionAsync(r.Hr, "experience") });
        var refused = await CancelAsync(r.Hr, issued, reissue: true);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.letters.salary_right"), (refused.Status, Error(refused)));
        Assert.Equal("issued", await StatusAsync(issued));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.employee_letters where employment_id = $1", Ct, r.Employment));
    }

    [Fact]
    public async Task R3526_FR_HRM_DOC_08_payroll_works_with_the_kinds_that_state_a_salary_and_every_look_at_a_letter_is_logged()
    {
        var r = await SetUpAsync();
        await AgreeAsync(r, await StructureAsync(r), 100_000m, 85);
        var warning = await DraftAsync(r, r.Hr, "warning", text: "TEST-HR-WORDS");
        var id = warning.GetProperty("id").GetGuid();
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        foreach (var user in new[] { r.Payroll, officer })
        {
            Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(user, $"{Letters}?employmentId={r.Employment}", Ct)).Body, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, $"{Letters}/{id}", Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, $"{Letters}/{id}/preview", Ct)).Status);
            var kinds = (await _h.GetAsync(user, "/api/hrm/letter-types", Ct)).Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()).ToList();
            Assert.Contains("salary_certificate", kinds);
            Assert.DoesNotContain("warning", kinds);
            Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(user, Letters, new { employmentId = r.Employment, letterType = "warning", text = "x" }, Ct)).Status);
            Assert.False((await DraftAsync(r, r.Hr, "offer")).GetProperty("containsSalary").GetBoolean());
        }

        var before = await ViewsAsync(r.Hr, id);
        Assert.Contains("TEST-HR-WORDS", (await _h.GetAsync(r.Hr, $"{Letters}/{id}", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(before + 1, await ViewsAsync(r.Hr, id));
        await PdfAsync(r.Hr, id);
        Assert.Equal(before + 2, await ViewsAsync(r.Hr, id));

        // Somebody who is both reads both.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(await _h.UserAsync(Ct, null, "hr_admin", "payroll_manager"), $"{Letters}/{id}", Ct)).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-DOC-05")]
    public async Task R3526_FR_HRM_DOC_05_every_step_of_an_approval_asks_whether_the_approver_may_read_the_letter()
    {
        var r = await SetUpAsync();
        await AgreeAsync(r, await StructureAsync(r), 100_000m, 85);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var definition = await _h.ScalarAsync<Guid>("select id from wf.workflow_definitions where document_type = 'hrm.salary_letter'", Ct);
        var shipped = await _h.ScalarAsync<Guid>("select active_version_id from wf.workflow_definitions where id = $1", Ct, definition);
        static object Step(string key, string role) => new { key, name = new { en = key, ur = key }, approver = new { kind = "role", role } };
        var made = await _h.PostAsync(admin, $"/api/wf/definitions/{definition}/versions", new { route = new { steps = new[] { Step("hr", "hr_admin"), Step("payroll", "payroll_manager") } } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var version = made.Json.GetProperty("id").GetGuid();
        _undo.Add(async () =>
        {
            await _h.ExecAsync("update wf.workflow_versions set status = 'retired' where id = $1", Ct, version);
            await _h.ExecAsync("update wf.workflow_versions set status = 'active' where id = $1", Ct, shipped);
            await _h.ExecAsync("update wf.workflow_definitions set active_version_id = $2 where id = $1", Ct, definition, shipped);
        });
        var second = await _h.UserAsync(Ct, null, "tenant_admin");
        var active = await _h.PostAsync(admin, $"/api/wf/versions/{version}/activate", new { rowVersion = 1 }, Ct);
        Assert.True((int)active.Status is >= 200 and < 300, active.Body);
        if (active.Status == HttpStatusCode.Accepted)
        {
            var agreed = await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{active.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
            Assert.True(agreed.Status == HttpStatusCode.OK, agreed.Body);
        }

        Assert.Equal(version, await _h.ScalarAsync<Guid>("select active_version_id from wf.workflow_definitions where id = $1", Ct, definition));

        var draft = await DraftAsync(r, r.Payroll, "offer");
        var instance = (await ActAsync(r.Payroll, draft, "submit")).Json.GetProperty("workflowInstanceId").GetGuid();
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance);
        var refused = await _h.PostAsync(r.Hr, $"/api/wf/tasks/{task}/approve", new { comment = "blind" }, Ct);
        Assert.True((int)refused.Status is 400 or 409 && refused.Body.Contains("errors.hrm.letters.approver_salary_right", StringComparison.Ordinal), refused.Body);
        Assert.Equal("hr", await _h.ScalarAsync<string>("select step_key from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance));
        var both = await _h.UserAsync(Ct, null, "hr_admin", "payroll_manager");
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(both, $"/api/wf/tasks/{task}/approve", new { }, Ct)).Status);
        Assert.Equal("payroll", await _h.ScalarAsync<string>("select step_key from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance));
    }
}
