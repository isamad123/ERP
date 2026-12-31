using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Letters;

/// <summary>
/// The salary in letters and the maker's own words (G9, CR-235, R-3300 to R-3307; FR-HRM-DOC-04, -07, -08, FR-XM-05, -32): the real API, a salary agreed through the real compensation service, Chromium's PDF read back with
/// pdftotext, real approval engine and PostgreSQL.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-DOC-04")]
[Trait("Requirement", "FR-HRM-DOC-08")]
public sealed partial class LetterSalaryTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Letters = "/api/hrm/letters";
    private const string Pay = "/api/hrm/pay-components";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    /// <summary>What a test changed of the shipped set-up, which belongs to the whole class.</summary>
    private readonly List<Func<Task>> _undo = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var undo in Enumerable.Reverse(_undo))
        {
            await undo();
        }
    }

    // ------------------------------------------------------------------ the company, its people and their pay

    /// <param name="Org">The company; its HR user may do everything in HR with the salary editable and sets the pay up.</param>
    /// <param name="Hr">The shipped HR administrator, who may not see salaries.</param>
    /// <param name="Payroll">The shipped payroll manager.</param>
    /// <param name="Second">Another payroll manager.</param>
    /// <param name="Employment">The employee.</param>
    /// <param name="User">The employee's user.</param>
    private sealed record Rig(ReportOrg Org, Guid Hr, Guid Payroll, Guid Second, Guid Employment, Guid User);

    private async Task<Rig> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, user) = await o.HireAsync("employee");
        return new Rig(o, await _h.UserAsync(Ct, null, "hr_admin"), await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager"), employment, user);
    }

    private async Task<JsonAnswer> AgreedAsync(Rig r, Task<Answer> asked)
    {
        var answer = await asked;
        Assert.True((int)answer.Status is >= 200 and < 300, answer.Body);
        if (answer.Status == HttpStatusCode.Accepted) // held for a second person
        {
            var approved = await _h.PostAsync(r.Second, $"/api/iam/maker-checker-requests/{answer.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }

        return new JsonAnswer(answer.Json);
    }

    private sealed record JsonAnswer(JsonElement Json);

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private sealed record Structure(Guid Id, Guid Basic, Guid House, Guid Overtime);

    /// <summary>Basic pay (fixed), house rent (45 % of it) and overtime (by the hour), agreed in one currency.</summary>
    private async Task<Structure> StructureAsync(Rig r, string currency = "PKR")
    {
        var from = ReportOrg.Iso(r.Org.Today.AddYears(-2));
        async Task<Guid> ComponentAsync(string en, string ur, int order, object version) => (await AgreedAsync(r, _h.PostAsync(r.Org.Hr, Pay, new
        {
            companyId = r.Org.Company, code = Code("C"), nameI18n = new { en, ur }, kind = "earning", payslipOrder = order, isRecurring = true, version,
        }, Ct))).Json.GetProperty("id").GetGuid();
        var basic = await ComponentAsync("Basic pay", "بنیادی تنخواہ", 1, new { validFrom = from, method = "fixed", proRataRule = "none", statutoryFlags = new { } });
        var house = await ComponentAsync("House rent", "مکان کا کرایہ", 2, new { validFrom = from, method = "percent_of", baseComponentIds = new[] { basic }, proRataRule = "none", statutoryFlags = new { } });
        var overtime = await ComponentAsync("Overtime", "اوور ٹائم", 3, new { validFrom = from, method = "per_hour", proRataRule = "none", statutoryFlags = new { } });
        var structure = (await AgreedAsync(r, _h.PostAsync(r.Org.Hr, "/api/hrm/salary-structures", new { companyId = r.Org.Company, code = Code("S"), nameI18n = new { en = "Structure", ur = "ڈھانچہ" } }, Ct))).Json.GetProperty("id").GetGuid();
        await AgreedAsync(r, _h.PutAsync(r.Org.Hr, "/api/hrm/salary-structures/" + structure, new
        {
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.salary_structures where id = $1", Ct, structure),
            components = new
            {
                validFrom = from,
                items = new object[]
                {
                    new { componentId = basic, evaluationOrder = 1, isMandatory = true, currencyCode = currency },
                    new { componentId = house, evaluationOrder = 2, defaultPercent = 45m, isMandatory = false, currencyCode = currency },
                    new { componentId = overtime, evaluationOrder = 3, defaultAmount = 500m, isMandatory = false, currencyCode = currency },
                },
            },
        }, Ct));
        return new Structure(structure, basic, house, overtime);
    }

    private Task<JsonAnswer> AgreeAsync(Rig r, Structure s, decimal basic, int daysAgo) => AgreedAsync(r, _h.PostAsync(r.Org.Hr, $"/api/hrm/employments/{r.Employment}/compensation", new
    {
        structureId = s.Id, validFrom = ReportOrg.Iso(r.Org.Today.AddDays(-daysAgo)), reasonCode = daysAgo > 80 ? "initial_pay" : "market_adjustment", lines = new[] { new { componentId = s.Basic, amount = basic } },
    }, Ct));

    private async Task<JsonElement> DraftAsync(Rig r, Guid user, string type, string language = "en", string? text = null)
    {
        var made = await _h.PostAsync(user, Letters, new { employmentId = r.Employment, letterType = type, language, text }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json;
    }

    private Task<Answer> ActAsync(Guid user, JsonElement letter, string action) =>
        _h.PostAsync(user, $"{Letters}/{letter.GetProperty("id").GetGuid()}/{action}", new { rowVersion = letter.GetProperty("rowVersion").GetInt64() }, Ct);

    private async Task<JsonElement> LetterAsync(Guid user, Guid id)
    {
        var got = await _h.GetAsync(user, $"{Letters}/{id}", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return got.Json.GetProperty("letter");
    }

    /// <summary>The text of a letter's PDF, as whoever asks gets it: the preview, which for an issued letter is the stored file.</summary>
    private async Task<string> PdfAsync(Guid user, Guid id)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        var bytes = await client.GetByteArrayAsync(new Uri($"{Letters}/{id}/preview", UriKind.Relative), Ct);
        var path = Path.Combine(Path.GetTempPath(), "letter-" + Guid.NewGuid().ToString("N") + ".pdf");
        await File.WriteAllBytesAsync(path, bytes, Ct);
        try
        {
            if (Environment.GetEnvironmentVariable("ERP_LETTER_PDFS") is { Length: > 0 } folder)
            {
                File.Copy(path, Path.Combine(folder, id.ToString("N") + ".pdf"), overwrite: true);
            }

            var start = new ProcessStartInfo("pdftotext") { RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, UseShellExecute = false };
            foreach (var argument in new[] { "-raw", path, "-" })
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            var text = await process.StandardOutput.ReadToEndAsync(Ct);
            await process.WaitForExitAsync(Ct);
            return string.Join(' ', text.Normalize(NormalizationForm.FormKC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string? Error(Answer a) => a.Json.ValueKind == JsonValueKind.Object && a.Json.TryGetProperty("title", out var t) ? t.GetString() : null;

    private Task<long> ViewsAsync(Guid user, Guid id) =>
        _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_id = $2 and action = 'view'", Ct, user, id);

    // ------------------------------------------------------------------ the certificate (required)

    [Theory]
    [InlineData("en")]
    [InlineData("ur")]
    public async Task G9_FR_HRM_DOC_04_A13_a_salary_certificate_states_the_salary_its_parts_and_what_is_worked_out_each_period_in_both_languages(string language)
    {
        var r = await SetUpAsync();
        await AgreeAsync(r, await StructureAsync(r), 100_000m, 85);
        var draft = await DraftAsync(r, r.Payroll, "salary_certificate", language);
        Assert.True(draft.GetProperty("containsSalary").GetBoolean());
        var issued = await ActAsync(r.Payroll, draft, "issue");
        Assert.True(issued.Status == HttpStatusCode.OK, issued.Body);
        var id = draft.GetProperty("id").GetGuid();
        var text = await PdfAsync(r.Payroll, id);
        Assert.Contains("145,000.00", text, StringComparison.Ordinal); // 100,000 and 45 % of it
        Assert.Contains("100,000.00", text, StringComparison.Ordinal);
        Assert.Contains("45,000.00", text, StringComparison.Ordinal);
        Assert.Contains("PKR", text, StringComparison.Ordinal);
        Assert.DoesNotContain("500.00", text.Replace(",500.00", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal); // a rate by the hour is no amount of the month
        Assert.DoesNotContain("{{", text, StringComparison.Ordinal);
        Assert.DoesNotContain("attached", text, StringComparison.Ordinal);
        foreach (var word in language == "en" ? English : Urdu)
        {
            Assert.Contains(word, text, StringComparison.Ordinal);
        }

        // The employee reads their own letter with the amount; the read is in the access log as well.
        var before = await ViewsAsync(r.User, id);
        var own = await _h.GetAsync(r.User, $"{Letters}/{id}", Ct);
        Assert.Contains("145000", own.Body, StringComparison.Ordinal);
        Assert.Equal(before + 1, await ViewsAsync(r.User, id));
        Assert.Contains("145,000.00", await PdfAsync(r.User, id), StringComparison.Ordinal);
    }

    private static readonly string[] English = ["gross salary agreed with", "per month", "Basic pay", "House rent", "worked out for each pay period: Overtime"];
    private static readonly string[] Urdu = ["PKR", "2026"]; // the words of every Urdu template are compared letter by letter in UrduDocumentTests

    [Fact]
    public async Task G9_FR_HRM_DOC_04_A13_the_shipped_HR_administrator_and_a_role_whose_field_rules_hide_or_mask_the_salary_neither_make_nor_find_nor_print_the_certificate()
    {
        var r = await SetUpAsync();
        await AgreeAsync(r, await StructureAsync(r), 100_000m, 85);
        var masked = await _h.MaskedAsync(r.Payroll, Ct); // every permission of a payroll manager, the salary masked
        foreach (var user in new[] { r.Hr, masked })
        {
            var refused = await _h.PostAsync(user, Letters, new { employmentId = r.Employment, letterType = "salary_certificate" }, Ct);
            Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.letters.salary_right"), (refused.Status, Error(refused)));
        }

        var issued = (await ActAsync(r.Payroll, await DraftAsync(r, r.Payroll, "salary_certificate"), "issue")).Json;
        var id = issued.GetProperty("id").GetGuid();
        var file = await _h.ScalarAsync<Guid>("select id from doc.files where owner_id = $1", Ct, id);
        var document = await _h.ScalarAsync<Guid>("select id from doc.generated_documents where owner_id = $1", Ct, id);
        var template = await _h.ScalarAsync<Guid>("select template_id from hrm.employee_letters where id = $1", Ct, id);
        foreach (var user in new[] { r.Hr, masked })
        {
            Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(user, $"{Letters}?employmentId={r.Employment}", Ct)).Body, StringComparison.Ordinal);
            foreach (var path in new[] { $"{Letters}/{id}", $"{Letters}/{id}/preview", $"/api/doc/attachments/{file}/content", $"/api/doc/attachments/{file}" })
            {
                var answer = await _h.GetAsync(user, path, Ct);
                Assert.True(answer.Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden, path + ": " + answer.Status);
            }

            foreach (var (path, body) in new (string, object)[] { ("/api/doc/templates/generate", new { templateId = template, ownerId = id }), ($"/api/doc/generated/{document}/send", new { }) })
            {
                var answer = await _h.PostAsync(user, path, body, Ct);
                Assert.True((int)answer.Status is >= 400 and < 500 && !answer.Body.Contains("145", StringComparison.Ordinal), path + ": " + answer.Status + answer.Body);
            }
        }

        // Neither the letter nor its amount stands in the change history, whoever reads it; nor in a notice.
        var auditor = await _h.UserAsync(Ct, null, "auditor", "tenant_admin");
        foreach (var user in new[] { r.Hr, r.Payroll, auditor })
        {
            var history = await _h.GetAsync(user, $"/api/aud/history/hrm.employee_letters/{id}", Ct);
            Assert.DoesNotContain("145000", Erp.IntegrationTests.Web.Answers.WithoutIds(history.Body), StringComparison.Ordinal);
            Assert.DoesNotContain("100000", Erp.IntegrationTests.Web.Answers.WithoutIds(history.Body), StringComparison.Ordinal);
        }

        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where aggregate_id = $1 and payload::text like '%45000%'", Ct, id));
    }

    // ------------------------------------------------------------------ offer, appointment, increment (optional)

    [Fact]
    public async Task G9_FR_HRM_DOC_04_A13_an_offer_states_the_salary_when_the_maker_may_see_it_and_HR_makes_it_without_as_before()
    {
        var r = await SetUpAsync();
        await AgreeAsync(r, await StructureAsync(r), 100_000m, 85);
        var masked = await _h.MaskedAsync(r.Payroll, Ct);
        foreach (var user in new[] { r.Hr, masked })
        {
            var plain = await DraftAsync(r, user, "offer");
            Assert.False(plain.GetProperty("containsSalary").GetBoolean());
            var plainId = plain.GetProperty("id").GetGuid();
            Assert.False((await _h.GetAsync(user, $"{Letters}/{plainId}", Ct)).Json.GetProperty("data").TryGetProperty("salary", out _));
            var text = await PdfAsync(user, plainId);
            Assert.Contains("Offer of employment", text, StringComparison.Ordinal);
            Assert.DoesNotContain("salary", text, StringComparison.OrdinalIgnoreCase);
        }

        var stated = await DraftAsync(r, r.Payroll, "offer");
        Assert.True(stated.GetProperty("containsSalary").GetBoolean());
        var id = stated.GetProperty("id").GetGuid();
        Assert.Contains("Your gross salary, before deductions, is PKR 145,000.00 per month.", await PdfAsync(r.Payroll, id), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Hr, $"{Letters}/{id}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.User, $"{Letters}/{id}", Ct)).Status); // a draft is not the employee's yet
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ur")]
    public async Task G9_FR_HRM_DOC_04_A13_an_increment_letter_states_the_old_and_the_new_salary_and_is_approved_by_payroll(string language)
    {
        var r = await SetUpAsync();
        var s = await StructureAsync(r);
        await AgreeAsync(r, s, 100_000m, 85);
        await AgreeAsync(r, s, 120_000m, 5);
        var draft = await DraftAsync(r, r.Payroll, "increment", language);
        var id = draft.GetProperty("id").GetGuid();
        var submitted = await ActAsync(r.Payroll, draft, "submit");
        Assert.True(submitted.Status == HttpStatusCode.Accepted, submitted.Body);

        // The request says that the letter states the salary, never how much; HR's queue does not get it, payroll's does (R-3303).
        var instance = submitted.Json.GetProperty("workflowInstanceId").GetGuid();
        var context = await _h.ScalarAsync<string>("select document_type || context::text from wf.workflow_instances where id = $1", Ct, instance);
        Assert.StartsWith("hrm.salary_letter", context, StringComparison.Ordinal);
        Assert.DoesNotContain("174000", context, StringComparison.Ordinal);
        Assert.Equal("payroll_manager", await _h.ScalarAsync<string>("select r.code from wf.workflow_tasks t join iam.roles r on r.id = t.assignee_role_id where t.instance_id = $1", Ct, instance));
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1", Ct, instance);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.Hr, $"/api/wf/tasks/{task}/approve", new { comment = "blind" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.Payroll, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Contains("174,000.00", await PdfAsync(r.Second, id), StringComparison.Ordinal); // the approver reads what they approve
        var approved = await _h.PostAsync(r.Second, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(r.Payroll, await LetterAsync(r.Payroll, id), "issue")).Status);
        var text = await PdfAsync(r.User, id);
        Assert.Contains("145,000.00", text, StringComparison.Ordinal);
        Assert.Contains("174,000.00", text, StringComparison.Ordinal);
        if (language == "en")
        {
            Assert.Contains("changes from PKR 145,000.00 to PKR 174,000.00 per month with effect from", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task G9_FR_HRM_DOC_04_R3303_an_approver_who_may_not_see_the_salary_cannot_approve_the_letter_but_can_send_it_back()
    {
        var r = await SetUpAsync();
        await AgreeAsync(r, await StructureAsync(r), 100_000m, 85);
        var draft = await DraftAsync(r, r.Payroll, "appointment");
        var id = draft.GetProperty("id").GetGuid();
        var instance = (await ActAsync(r.Payroll, draft, "submit")).Json.GetProperty("workflowInstanceId").GetGuid();
        // As in a customer whose route sends every letter to HR.
        await _h.ExecAsync("update wf.workflow_tasks set assignee_role_id = (select id from iam.roles where code = 'hr_admin') where instance_id = $1", Ct, instance);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1", Ct, instance);
        var refused = await _h.PostAsync(r.Hr, $"/api/wf/tasks/{task}/approve", new { comment = "blind" }, Ct);
        Assert.True((int)refused.Status is 400 or 409 && refused.Body.Contains("errors.hrm.letters.approver_salary_right", StringComparison.Ordinal), refused.Body);
        Assert.Equal("pending_approval", (await LetterAsync(r.Payroll, id)).GetProperty("status").GetString());
        var returned = await _h.PostAsync(r.Hr, $"/api/wf/tasks/{task}/return", new { comment = "Payroll decides this" }, Ct);
        Assert.True(returned.Status == HttpStatusCode.OK, returned.Body);
        Assert.Equal("draft", (await LetterAsync(r.Payroll, id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task G9_FR_HRM_DOC_04_R3300_pay_in_another_currency_is_stated_as_agreed_and_a_raise_across_two_has_no_difference()
    {
        var r = await SetUpAsync();
        await AgreeAsync(r, await StructureAsync(r), 100_000m, 85);
        // Structures of the page are in the company's currency; a structure agreed in dollars is a row of its own.
        var dollars = await StructureAsync(r);
        await _h.ExecAsync("update hrm.salary_structure_components set currency_code = 'USD' where structure_id = $1", Ct, dollars.Id);
        await AgreeAsync(r, dollars, 1_000m, 5);
        var certificate = await DraftAsync(r, r.Payroll, "salary_certificate");
        var text = await PdfAsync(r.Payroll, certificate.GetProperty("id").GetGuid());
        Assert.Contains("USD 1,450.00", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PKR", text, StringComparison.Ordinal);
        var raise = (await DraftAsync(r, r.Payroll, "increment")).GetProperty("id").GetGuid();
        var salary = (await _h.GetAsync(r.Payroll, $"{Letters}/{raise}", Ct)).Json.GetProperty("data").GetProperty("salary");
        Assert.Equal(("PKR", "USD"), (salary.GetProperty("previous_currency").GetString(), salary.GetProperty("raise_currency").GetString()));
        Assert.True(!salary.TryGetProperty("raise_by", out var by) || by.ValueKind == JsonValueKind.Null);
        Assert.Contains("from PKR 145,000.00 to USD 1,450.00", await PdfAsync(r.Payroll, raise), StringComparison.Ordinal);
    }

    [Fact]
    public async Task G7_FR_HRM_DOC_04_R_3768_a_raise_letter_names_the_salary_that_was_paid_before_and_never_one_that_was_typed_wrong_and_replaced()
    {
        var r = await SetUpAsync();
        var s = await StructureAsync(r);
        await AgreeAsync(r, s, 100_000m, 85);
        await AgreeAsync(r, s, 200_000m, 5);
        await AgreedAsync(r, _h.PostAsync(r.Org.Hr, $"/api/hrm/employments/{r.Employment}/compensation", new
        {
            structureId = s.Id, validFrom = ReportOrg.Iso(r.Org.Today.AddDays(-5)), reasonCode = "correction", correction = true, reason = "typed wrong", lines = new[] { new { componentId = s.Basic, amount = 120_000m } },
        }, Ct));
        var raise = (await DraftAsync(r, r.Payroll, "increment")).GetProperty("id").GetGuid();
        Assert.Contains("from PKR 145,000.00 to PKR 174,000.00", await PdfAsync(r.Payroll, raise), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ stale, missing, asked for

    [Fact]
    public async Task G9_FR_HRM_DOC_04_R3305_a_certificate_is_not_issued_once_the_salary_it_prints_is_no_longer_true()
    {
        var r = await SetUpAsync();
        var s = await StructureAsync(r);
        await AgreeAsync(r, s, 100_000m, 85);
        var draft = await DraftAsync(r, r.Payroll, "salary_certificate");
        await AgreeAsync(r, s, 120_000m, 5);
        var refused = await ActAsync(r.Payroll, draft, "issue");
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.letters.salary_changed"), (refused.Status, Error(refused)));
        Assert.Equal(JsonValueKind.Null, (await LetterAsync(r.Payroll, draft.GetProperty("id").GetGuid())).GetProperty("letterNo").ValueKind); // no number was spent
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(r.Payroll, await DraftAsync(r, r.Payroll, "salary_certificate"), "issue")).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-DOC-07")]
    public async Task G9_FR_HRM_DOC_04_R3304_a_certificate_an_employee_asks_for_goes_to_payroll_and_one_without_a_recorded_salary_waits_for_HR_and_is_not_issued()
    {
        var r = await SetUpAsync();
        async Task<(JsonElement Letter, string Event)> AskAsync()
        {
            var asked = await _h.PostAsync(r.User, "/api/hrm/letters/requests", new { letterType = "salary_certificate", language = "en" }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
            Assert.DoesNotContain("145", asked.Body.Replace(asked.Json.GetProperty("id").GetString()!, string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
            return (asked.Json, await _h.ScalarAsync<string>("select event_type from hrm.outbox_messages where aggregate_id = $1", Ct, asked.Json.GetProperty("id").GetGuid()));
        }

        // Nothing is recorded: the request still reaches HR, who sees why it cannot be issued.
        var (empty, told) = await AskAsync();
        Assert.Equal("hrm.letter.requested", told);
        var refused = await ActAsync(r.Hr, empty, "issue");
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.letters.no_salary"), (refused.Status, Error(refused)));
        var nothing = await _h.PostAsync(r.Payroll, Letters, new { employmentId = r.Employment, letterType = "salary_certificate" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.letters.no_salary"), (nothing.Status, Error(nothing)));

        await AgreeAsync(r, await StructureAsync(r), 100_000m, 85);
        var (letter, payroll) = await AskAsync();
        var id = letter.GetProperty("id").GetGuid();
        Assert.Equal("hrm.letter.salary_requested", payroll);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Hr, $"{Letters}/{id}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.User, $"{Letters}/{id}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(r.Payroll, letter, "issue")).Status);
        Assert.Contains("145,000.00", await PdfAsync(r.User, id), StringComparison.Ordinal);
    }

    private async Task<long> TypeVersionAsync(Guid user, string code) =>
        (await _h.GetAsync(user, "/api/hrm/letter-types", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == code).GetProperty("rowVersion").GetInt64();

    private async Task ChangeTypeAsync(Guid hr, string code, object change)
    {
        var set = await _h.PutAsync(hr, "/api/hrm/letter-types/" + code, change, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-DOC-07")]
    public async Task G9_FR_HRM_DOC_04_R3304_a_certificate_marked_as_self_service_is_made_at_once_with_the_employees_own_salary()
    {
        var r = await SetUpAsync();
        await AgreeAsync(r, await StructureAsync(r), 100_000m, 85);
        _undo.Add(async () => await ChangeTypeAsync(r.Hr, "salary_certificate", new { selfService = false, rowVersion = await TypeVersionAsync(r.Hr, "salary_certificate") }));
        await ChangeTypeAsync(r.Hr, "salary_certificate", new { selfService = true, rowVersion = await TypeVersionAsync(r.Hr, "salary_certificate") });
        Assert.Contains("salary_certificate", (await _h.GetAsync(r.User, "/api/hrm/letter-types", Ct)).Body, StringComparison.Ordinal);
        var made = await _h.PostAsync(r.User, "/api/hrm/letters/requests", new { letterType = "salary_certificate", language = "en" }, Ct);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        Assert.Equal("issued", made.Json.GetProperty("status").GetString());
        Assert.Contains("145,000.00", await PdfAsync(r.User, made.Json.GetProperty("id").GetGuid()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task G9_FR_HRM_DOC_04_R3301_the_page_of_letter_types_decides_whether_a_type_states_the_salary()
    {
        var r = await SetUpAsync();
        await AgreeAsync(r, await StructureAsync(r), 100_000m, 85);
        var both = await _h.UserAsync(Ct, null, "hr_admin", "payroll_manager"); // a kind that states no salary is HR's (R-3526)
        _undo.Add(async () => await ChangeTypeAsync(r.Hr, "offer", new { salary = "optional", rowVersion = await TypeVersionAsync(r.Hr, "offer") }));
        await ChangeTypeAsync(r.Hr, "offer", new { salary = "none", rowVersion = await TypeVersionAsync(r.Hr, "offer") });
        Assert.False((await DraftAsync(r, both, "offer")).GetProperty("containsSalary").GetBoolean());
        await ChangeTypeAsync(r.Hr, "offer", new { needsApproval = true, rowVersion = await TypeVersionAsync(r.Hr, "offer") }); // another change leaves the answer alone
        Assert.False((await DraftAsync(r, both, "offer")).GetProperty("containsSalary").GetBoolean());
        await ChangeTypeAsync(r.Hr, "offer", new { salary = "required", rowVersion = await TypeVersionAsync(r.Hr, "offer") });
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.Hr, Letters, new { employmentId = r.Employment, letterType = "offer" }, Ct)).Status);
        var wrong = await _h.PutAsync(r.Hr, "/api/hrm/letter-types/offer", new { salary = "always", rowVersion = await TypeVersionAsync(r.Hr, "offer") }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.Status);
    }

    // ------------------------------------------------------------------ own words (B44) and what was issued

    [Theory]
    [InlineData("en", "On 3 May you left <b>early</b>.\nPlease reply in 7 days.", "On 3 May you left <b>early</b>. Please reply in 7 days.")]
    [InlineData("ur", "آپ 3 مئی کو وقت سے پہلے چلے گئے۔", "3")]
    public async Task G9_FR_HRM_DOC_04_B44_a_warning_is_not_sent_without_words_and_prints_the_ones_HR_wrote(string language, string words, string printed)
    {
        var r = await SetUpAsync();
        var draft = await DraftAsync(r, r.Hr, "warning", language);
        var id = draft.GetProperty("id").GetGuid();
        var refused = await ActAsync(r.Hr, draft, "submit");
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.letters.text_required"), (refused.Status, Error(refused)));
        async Task<Answer> TextAsync(Guid user, string? text) => await _h.PutAsync(user, $"{Letters}/{id}/text", new { text, rowVersion = (await LetterAsync(r.Hr, id)).GetProperty("rowVersion").GetInt64() }, Ct);
        var written = await TextAsync(r.Hr, words);
        Assert.True(written.Status == HttpStatusCode.OK, written.Body);
        Assert.Equal(words, (await _h.GetAsync(r.Hr, $"{Letters}/{id}", Ct)).Json.GetProperty("data").GetProperty("letter").GetProperty("text").GetString());
        var tooLong = await TextAsync(r.Hr, new string('x', 4001));
        Assert.True(tooLong.Status == HttpStatusCode.BadRequest && tooLong.Body.Contains("errors.hrm.letters.text_too_long", StringComparison.Ordinal), tooLong.Body);
        Assert.Contains(printed, await PdfAsync(r.Hr, id), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(r.User, $"{Letters}/{id}/text", new { text = "mine", rowVersion = 1 }, Ct)).Status);

        // What is waiting for approval stays as the approver reads it.
        Assert.Equal(HttpStatusCode.Accepted, (await ActAsync(r.Hr, await LetterAsync(r.Hr, id), "submit")).Status);
        var late = await TextAsync(r.Hr, "something else");
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.letters.wrong_status"), (late.Status, Error(late)));
    }

    [Fact]
    public async Task G9_FR_HRM_DOC_04_B44_words_a_companys_own_template_would_not_print_are_refused_instead_of_dropped()
    {
        var r = await SetUpAsync();
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var own = await _h.PostAsync(admin, "/api/doc/templates", new
        {
            code = "letter_noc", name = new { en = "Own" }, kind = "letter", entityType = "hrm.employee_letters", language = "en", outputFormat = "pdf", companyId = r.Org.Company, body = "<p>{{ employee.full_name }}</p>",
        }, Ct);
        Assert.True(own.Status == HttpStatusCode.Created, own.Body);
        var version = (await _h.GetAsync(admin, $"/api/doc/templates/{own.Json.GetProperty("id").GetGuid()}/versions", Ct)).Json.EnumerateArray().Single();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, $"/api/doc/templates/versions/{version.GetProperty("id").GetGuid()}/activate", new { rowVersion = version.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        var refused = await _h.PostAsync(r.Hr, Letters, new { employmentId = r.Employment, letterType = "noc", language = "en", text = "To study in Lahore." }, Ct);
        Assert.True(refused.Status == HttpStatusCode.BadRequest && refused.Body.Contains("errors.hrm.letters.text_not_printed", StringComparison.Ordinal), refused.Body);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Hr, Letters, new { employmentId = r.Employment, letterType = "noc", language = "en" }, Ct)).Status);
        Assert.Contains("To study in Lahore.", (await PdfAsync(r.Hr, (await DraftAsync(r, r.Hr, "experience", "en", "To study in Lahore.")).GetProperty("id").GetGuid())), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-XM-05")]
    public async Task G9_FR_HRM_DOC_04_R3307_the_preview_of_an_issued_letter_is_the_file_that_was_issued_whatever_the_template_says_today()
    {
        var r = await SetUpAsync();
        var letter = (await ActAsync(r.Hr, await DraftAsync(r, r.Hr, "experience"), "issue")).Json;
        var id = letter.GetProperty("id").GetGuid();
        var version = await _h.ScalarAsync<Guid>("select active_version_id from doc.templates where code = 'letter_experience' and language = 'en' and company_id is null", Ct);
        var body = await _h.ScalarAsync<string>("select body from doc.template_versions where id = $1", Ct, version);
        _undo.Add(() => _h.ExecAsync("update doc.template_versions set body = $2 where id = $1", Ct, version, body));
        await _h.ExecAsync("update doc.template_versions set body = '<p>Another text</p>' where id = $1", Ct, version);
        Assert.Contains("Another text", await PdfAsync(r.Hr, (await DraftAsync(r, r.Hr, "experience")).GetProperty("id").GetGuid()), StringComparison.Ordinal);
        foreach (var user in new[] { r.Hr, r.User })
        {
            var text = await PdfAsync(user, id);
            Assert.Contains("This is to certify", text, StringComparison.Ordinal);
            Assert.Contains(letter.GetProperty("letterNo").GetString()!, text, StringComparison.Ordinal);
        }
    }
}
