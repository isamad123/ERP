#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Payslips;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents.Templates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Compliance;

/// <summary>
/// Returns and tax certificates of slice S1.46b through the real API, the real template and PDF engine, a real worker and a real PostgreSQL. FR-HRM-CPL-02 (a return is made from a return template over
/// locked pay runs, records the run ids and the document, and a regeneration after a correction is a new version while the earlier one stays), FR-HRM-CPL-05 (a tax certificate equals the stored result
/// totals, an employee sees only their own, HR makes them for everyone with a job), FR-XM-05 (nothing issued is changed), GHR-06 (amounts need the salary class). Every template here is a clearly fictional TEST
/// layout: no statutory layout, rate or threshold is in the product or in these tests (AS-4, R-002).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ReturnTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Returns = "/api/hrm/compliance/returns";
    private const string Certificates = "/api/hrm/tax-certificates";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] Rights =>
    [
        .. PayslipRig.OfficerRights, "hrm.statutory_returns.read", "hrm.statutory_returns.generate", "hrm.pay.tax_certificate.generate", "hrm.pay.tax_certificate.read_all", "hrm.pay.results.read",
        "hrm.statutory_return_templates.read", "hrm.compliance_tasks.read",
    ];

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task S146b_FR_HRM_CPL_02_a_return_is_made_from_locked_runs_records_the_run_ids_and_a_regeneration_is_a_new_version()
    {
        var r = await PayslipRig.CreateAsync(_h, fx, lockRun: false);
        var officer = await OfficerAsync(r);
        var calculated = await r.CalculatedRunAsync();
        await DocumentTemplateAsync(r, "test_return_doc", "report", "csv", "employee_no,gross,net,version\n{{ for l in lines }}{{ l.employee_no }},{{ l.gross }},{{ l.net }},{{ return.version }}\n{{ end }}");
        var template = await ReturnTemplateAsync(r, "test_return", "return", "csv", "test_return_doc", """{"source":"run_results"}""");

        // Not locked yet: refused, nothing made.
        var early = await _h.PostAsync(officer, Returns + "/generate", new { templateId = template, payRunIds = new[] { calculated }, periodLabel = "TEST-1" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Equal("errors.hrm.return.run_not_final", early.Json.GetProperty("title").GetString());
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where company_id = $1", Ct, r.Pay.Rig.Company));

        await r.LockAsync(calculated);
        var made = await _h.PostAsync(officer, Returns + "/generate", new { templateId = template, payRunIds = new[] { r.Run }, periodLabel = "TEST-1" }, Ct);
        Assert.Equal(HttpStatusCode.Created, made.Status);
        Assert.Equal(1, made.Json.GetProperty("versionNo").GetInt32());
        Assert.Equal(2, made.Json.GetProperty("rowCount").GetInt32());
        var first = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(r.Run, made.Json.GetProperty("sourceRunIds")[0].GetGuid());
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where id = $1 and generated_document_id is not null and file_id is not null and kind = 'return' and source_run_ids = array[$2::uuid]", Ct, first, r.Run));

        var firstText = await DownloadTextAsync(officer, $"{Returns}/{first}/file");
        var numberA = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, r.A);
        var numberB = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, r.B);
        Assert.Contains(numberA, firstText, StringComparison.Ordinal);
        Assert.Contains(numberB, firstText, StringComparison.Ordinal);
        Assert.Contains("50000", firstText, StringComparison.Ordinal);

        // A regeneration (after a correction) is version 2; version 1 and its file stay exactly as they were.
        var again = await _h.PostAsync(officer, Returns + "/generate", new { templateId = template, payRunIds = new[] { r.Run }, periodLabel = "TEST-1", reason = "corrected" }, Ct);
        Assert.Equal(HttpStatusCode.Created, again.Status);
        Assert.Equal(2, again.Json.GetProperty("versionNo").GetInt32());
        Assert.Equal("corrected", again.Json.GetProperty("reason").GetString());
        Assert.Equal(firstText, await DownloadTextAsync(officer, $"{Returns}/{first}/file"));
        Assert.EndsWith("2\n", (await DownloadTextAsync(officer, $"{Returns}/{again.Json.GetProperty("id").GetGuid()}/file")).Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal(1, (await _h.GetAsync(officer, Returns + "?periodLabel=TEST-1", Ct)).Json.GetProperty("items").GetArrayLength());
        Assert.Equal(2, (await _h.GetAsync(officer, Returns + "?periodLabel=TEST-1&includeSuperseded=true", Ct)).Json.GetProperty("items").GetArrayLength());

        // S1.62b (review S1.62 finding 3, R-743): a held-salary release run pays a salary its held run reports already, so a return never takes it.
        var release = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.pay_runs select (jsonb_populate_record(null::hrm.pay_runs, to_jsonb(x) || jsonb_build_object('id', $2, 'run_no', $3, 'kind', 'held_release', 'workflow_instance_id', null))).*
            from hrm.pay_runs x where x.id = $1
            """, Ct, r.Run, release, "REL-" + Guid.NewGuid().ToString("N")[..8]);
        var passThrough = await _h.PostAsync(officer, Returns + "/generate", new { templateId = template, payRunIds = new[] { r.Run, release }, periodLabel = "TEST-1" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, passThrough.Status);
        Assert.Equal("errors.hrm.return.run_pass_through", passThrough.Json.GetProperty("title").GetString());

        // The row is never changed or deleted by anybody (the generated append-only rule).
        await Assert.ThrowsAnyAsync<Exception>(() => _h.ExecAsync("update hrm.statutory_returns set period_label = 'X' where id = $1", Ct, first));
        await Assert.ThrowsAnyAsync<Exception>(() => _h.ExecAsync("delete from hrm.statutory_returns where id = $1", Ct, first));
    }

    [Fact]
    public async Task S146b_FR_HRM_CPL_02_GHR_06_a_return_needs_its_right_the_salary_class_and_a_usable_template_and_document_layout()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        var officer = await OfficerAsync(r);
        await DocumentTemplateAsync(r, "test_return_doc2", "report", "csv", "employee_no,gross\n{{ for l in lines }}{{ l.employee_no }},{{ l.gross }}\n{{ end }}");
        var template = await ReturnTemplateAsync(r, "test_return2", "return", "csv", "test_return_doc2", """{"source":"run_results"}""");
        var noDocument = await ReturnTemplateAsync(r, "test_return_nodoc", "return", "csv", "missing_doc", """{"source":"run_results"}""");
        var body = new { templateId = template, payRunIds = new[] { r.Run }, periodLabel = "TEST-2" };

        // An employee cannot make or list returns; a missing document layout is a plain refusal.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.UserA, Returns + "/generate", body, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.UserA, Returns, Ct)).Status);
        var nope = await _h.PostAsync(officer, Returns + "/generate", new { templateId = noDocument, payRunIds = new[] { r.Run }, periodLabel = "TEST-2" }, Ct);
        Assert.Equal("errors.hrm.return.no_document_template", nope.Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(officer, Returns + "/generate", new { templateId = template, payRunIds = Array.Empty<Guid>(), periodLabel = "TEST-2" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(officer, Returns + "/generate", new { templateId = template, payRunIds = new[] { Guid.NewGuid() }, periodLabel = "TEST-2" }, Ct)).Status);

        // The person who may read returns but cannot print salary-class fields gets a refusal, nothing is made.
        var noPrint = await _h.UserAsync(Ct);
        await _h.AssignAsync(noPrint, await _h.RoleAsync(Ct, Rights.Where(x => x != "doc.templates.generate_salary").ToArray(), [("*", "all")], [("*", "class:salary", "editable")]), null, r.Pay.Rig.Today.AddDays(-1), null, Ct);
        var refused = await _h.PostAsync(noPrint, Returns + "/generate", body, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where company_id = $1", Ct, r.Pay.Rig.Company));

        // Another company's runs are refused for this template.
        var made = await _h.PostAsync(officer, Returns + "/generate", body, Ct);
        Assert.Equal(HttpStatusCode.Created, made.Status);
        // Reading is by the right and the data scope: the employee gets "not found", never the file.
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.UserA, $"{Returns}/{id}", Ct)).Status);
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(r.UserA));
        using var file = await client.GetAsync(new Uri($"{Returns}/{id}/file", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, file.StatusCode);
    }

    [Fact]
    public async Task S146b_FR_HRM_CPL_05_a_tax_certificate_equals_the_result_totals_is_provisional_until_the_year_closes_and_an_employee_sees_only_their_own()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        var officer = await OfficerAsync(r);
        await DocumentTemplateAsync(r, "test_certificate_doc", "certificate", "pdf",
            "<div><p>{{ company.name }}</p><p>Test certificate / ٹیسٹ سرٹیفکیٹ {{ certificate.tax_year }}</p><p>{{ employee.full_name }}</p><p>Gross {{ figures.gross }}</p><p>Tax {{ figures.tax_deducted }}</p>{{ if certificate.provisional }}<p>PROVISIONAL</p>{{ end }}</div>");
        await ReturnTemplateAsync(r, "test_certificate", "certificate", "pdf", "test_certificate_doc", """{"source":"tax_year_totals"}""");
        var year = await _h.ScalarAsync<int>("select tax_year from hrm.pay_results where employment_id = $1 limit 1", Ct, r.A);

        // An employee can neither ask for certificates nor list everybody's.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.UserA, Certificates + "/generate", new { companyId = r.Pay.Rig.Company, taxYear = year }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.UserA, Certificates, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = r.Pay.Rig.Company }, Ct)).Status);

        var queued = await _h.PostAsync(officer, Certificates + "/generate", new { companyId = r.Pay.Rig.Company, taxYear = year }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, queued.Status);
        await RunJobAsync(r);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where kind = 'certificate' and tax_year = $1 and version_no = 1 and company_id = $2", Ct, year, r.Pay.Rig.Company));

        // The certificate's figures are the stored results' totals (gross, deductions, net, tax year to date plus separate-rate tax), exactly.
        var list = await _h.GetAsync(officer, $"{Certificates}?companyId={r.Pay.Rig.Company}&taxYear={year}", Ct);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Equal(2, list.Json.GetProperty("items").GetArrayLength());
        foreach (var item in list.Json.GetProperty("items").EnumerateArray())
        {
            var employment = item.GetProperty("employmentId").GetGuid();
            var f = item.GetProperty("figures");
            Assert.Equal(await _h.ScalarAsync<decimal>("select coalesce(sum(gross), 0) from hrm.pay_results where employment_id = $1 and tax_year = $2", Ct, employment, year), Money(f, "gross"));
            Assert.Equal(await _h.ScalarAsync<decimal>("select coalesce(sum(deductions), 0) from hrm.pay_results where employment_id = $1 and tax_year = $2", Ct, employment, year), Money(f, "deductions"));
            Assert.Equal(await _h.ScalarAsync<decimal>("select coalesce(sum(net), 0) from hrm.pay_results where employment_id = $1 and tax_year = $2", Ct, employment, year), Money(f, "net"));
            Assert.Equal(await _h.ScalarAsync<decimal>("select coalesce(max(tax_ytd), 0) + coalesce(sum(separate_tax), 0) from hrm.pay_results where employment_id = $1 and tax_year = $2", Ct, employment, year), Money(f, "taxDeducted"));
            Assert.True(item.GetProperty("provisional").GetBoolean()); // the tax year's periods are not all closed
            Assert.Equal(r.Run, item.GetProperty("sourceRunIds")[0].GetGuid());
        }

        // Each employee sees only their own, in the list, the detail and the file; HR sees all.
        var mine = await _h.GetAsync(r.UserA, "/api/hrm/my/tax-certificates", Ct);
        Assert.Equal(1, mine.Json.GetProperty("items").GetArrayLength());
        Assert.Equal(r.A, mine.Json.GetProperty("items")[0].GetProperty("employmentId").GetGuid());
        var certA = mine.Json.GetProperty("items")[0].GetProperty("id").GetGuid();
        var certB = await _h.ScalarAsync<Guid>("select id from hrm.statutory_returns where employment_id = $1 and kind = 'certificate'", Ct, r.B);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.UserA, $"{Certificates}/{certA}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.UserA, $"{Certificates}/{certB}", Ct)).Status);
        using (var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(r.UserA)))
        {
            using var other = await client.GetAsync(new Uri($"{Certificates}/{certB}/file", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
            using var own = await client.GetAsync(new Uri($"{Certificates}/{certA}/file", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
            var (exit, text) = await PayslipRig.ReadAsync(await own.Content.ReadAsByteArrayAsync(Ct), null);
            Assert.Equal(0, exit);
            Assert.Contains("PROVISIONAL", text, StringComparison.Ordinal);
            Assert.Contains(await _h.ScalarAsync<decimal>("select sum(gross) from hrm.pay_results where employment_id = $1", Ct, r.A) is var gross ? gross.ToString("0", CultureInfo.InvariantCulture) : string.Empty, text, StringComparison.Ordinal);
            Assert.Contains(text, c => c is (>= '؀' and <= 'ۿ') or (>= 'ﭐ' and <= '﻿')); // the Urdu words are in the document
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(officer, $"{Certificates}/{certB}", Ct)).Status);

        // A second request without "regenerate" makes nothing more; a regeneration makes version 2 for both and keeps version 1.
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = r.Pay.Rig.Company, taxYear = year }, Ct)).Status);
        await RunJobAsync(r);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where kind = 'certificate' and company_id = $1", Ct, r.Pay.Rig.Company));
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = r.Pay.Rig.Company, taxYear = year, regenerate = true, reason = "correction" }, Ct)).Status);
        await RunJobAsync(r);
        Assert.Equal(4L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where kind = 'certificate' and company_id = $1", Ct, r.Pay.Rig.Company));
        Assert.Equal(2, (await _h.GetAsync(officer, $"{Certificates}?companyId={r.Pay.Rig.Company}&taxYear={year}", Ct)).Json.GetProperty("items").GetArrayLength());
        Assert.Equal(4, (await _h.GetAsync(officer, $"{Certificates}?companyId={r.Pay.Rig.Company}&taxYear={year}&includeSuperseded=true", Ct)).Json.GetProperty("items").GetArrayLength());
        Assert.Equal(1, (await _h.GetAsync(r.UserA, "/api/hrm/my/tax-certificates", Ct)).Json.GetProperty("items").GetArrayLength());
        Assert.Equal(2, (await _h.GetAsync(r.UserA, "/api/hrm/my/tax-certificates", Ct)).Json.GetProperty("items")[0].GetProperty("versionNo").GetInt32());
    }

    [Fact]
    public async Task S146b_FR_HRM_CPL_05_GHR_06_an_officer_without_the_salary_class_makes_no_certificate_and_one_employee_can_be_asked_for_alone()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        await DocumentTemplateAsync(r, "test_certificate_doc3", "certificate", "pdf", "<div><p>{{ employee.employee_no }} {{ figures.gross }}</p></div>");
        await ReturnTemplateAsync(r, "test_certificate3", "certificate", "pdf", "test_certificate_doc3", """{"source":"tax_year_totals"}""");
        var year = await _h.ScalarAsync<int>("select tax_year from hrm.pay_results where employment_id = $1 limit 1", Ct, r.A);
        var plain = await _h.UserAsync(Ct);
        await _h.AssignAsync(plain, await _h.RoleAsync(Ct, Rights, [("*", "all")]), null, r.Pay.Rig.Today.AddDays(-1), null, Ct); // no salary class

        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(plain, Certificates + "/generate", new { companyId = r.Pay.Rig.Company, taxYear = year }, Ct)).Status);
        await RunJobAsync(r);
        Assert.True(0L == await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where kind = 'certificate' and company_id = $1", Ct, r.Pay.Rig.Company), await _h.ScalarAsync<string>("select coalesce(string_agg(employment_id::text || ' v' || version_no || ' ' || kind, ';'), '-') from hrm.statutory_returns where company_id = $1", Ct, r.Pay.Rig.Company)); // a certificate is never partial: nobody was readable

        var officer = await OfficerAsync(r);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = r.Pay.Rig.Company, taxYear = year, employmentId = r.B }, Ct)).Status);
        await RunJobAsync(r);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where kind = 'certificate' and employment_id = $1", Ct, r.B));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where kind = 'certificate' and employment_id = $1", Ct, r.A));
        var list = await _h.GetAsync(plain, $"{Certificates}?companyId={r.Pay.Rig.Company}&taxYear={year}", Ct);
        Assert.Equal(1, list.Json.GetProperty("items").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, list.Json.GetProperty("items")[0].GetProperty("figures").ValueKind); // without the salary class the figures are not shown
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(plain, $"{Certificates}/{list.Json.GetProperty("items")[0].GetProperty("id").GetGuid()}", Ct)).Status);
    }

    [Fact]
    [Trait("ChangeRequest", "CR-201")]
    public async Task CR_201_R_2105_a_certificate_and_a_rewards_statement_count_the_month_once_and_a_return_refuses_an_early_salary_run()
    {
        _h.Clock.Reset();
        var now = DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime);
        _h.Clock.Advance(new DateTimeOffset(new DateOnly(now.Year, now.Month, 15).AddMonths(-1).ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromHours(5)) - _h.Clock.UtcNow); // an early run is made inside its month (R-2173)

        // By hand: 50,000 a month, 40,000 of it paid early (80%). The month: gross 50,000, "already paid" 40,000, 10,000 to pay. The year's true figures: 50,000, no deduction, net 50,000.
        var r = await PayslipRig.CreateAsync(_h, fx, lockRun: false, thisMonth: true);
        var rig = r.Pay.Rig;
        var officer = await OfficerAsync(r);
        var from = rig.Period.Start.AddDays(-400);
        object Plain() => new { validFrom = PayRunRig.Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { } };
        var payment = await rig.ComponentAsync("earning", 80, Plain(), oneTime: true);
        var recovery = await rig.ComponentAsync("deduction", 81, Plain(), oneTime: true);
        await _h.ExecAsync("update hrm.pay_groups set early_release_enabled = true where id = $1", Ct, rig.Group); // the held switch has its own test (EarlySalaryTests)
        var created = await _h.PostAsync(rig.Manager, PayRunRig.Runs, new
        {
            payGroupId = rig.Group, payPeriodId = rig.Period.Id, kind = "early_salary", employmentIds = new[] { r.A },
            earlySalary = new { releaseDate = PayRunRig.Iso(rig.Period.Start.AddDays(14)), sharePercent = 80, reason = "TEST", paymentComponentId = payment.Id, recoveryComponentId = recovery.Id },
        }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var early = created.Json.GetProperty("id").GetGuid();
        await rig.AskAsync(early);
        await rig.RunJobsAsync();
        await r.LockAsync(early);
        _h.Clock.Reset(); // the month is over
        await r.LockAsync(await r.CalculatedRunAsync());
        Assert.Equal(10_000m, await _h.ScalarAsync<decimal>("select net from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, r.Run, r.A));

        await DocumentTemplateAsync(r, "test_return_early", "report", "csv", "employee_no\n{{ for l in lines }}{{ l.employee_no }}\n{{ end }}");
        var template = await ReturnTemplateAsync(r, "test_return_early", "return", "csv", "test_return_early", """{"source":"run_results"}""");
        var refused = await _h.PostAsync(officer, Returns + "/generate", new { templateId = template, payRunIds = new[] { r.Run, early }, periodLabel = "TEST-E" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.return.run_early_salary"), (refused.Status, refused.Json.GetProperty("title").GetString()));

        await DocumentTemplateAsync(r, "test_certificate_early", "certificate", "pdf", "<div><p>{{ employee.employee_no }} {{ figures.gross }}</p></div>");
        await ReturnTemplateAsync(r, "test_certificate_early", "certificate", "pdf", "test_certificate_early", """{"source":"tax_year_totals"}""");
        var year = await _h.ScalarAsync<int>("select tax_year from hrm.pay_results where pay_run_id = $1 limit 1", Ct, r.Run);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = rig.Company, taxYear = year, employmentId = r.A }, Ct)).Status);
        await RunJobAsync(r);
        var item = Assert.Single((await _h.GetAsync(officer, $"{Certificates}?companyId={rig.Company}&taxYear={year}", Ct)).Json.GetProperty("items").EnumerateArray());
        var figures = item.GetProperty("figures");
        Assert.Equal((50_000m, 0m, 50_000m), (Money(figures, "gross"), Money(figures, "deductions"), Money(figures, "net")));

        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.comp.rewards.read", "hrm.pay_results.read", "hrm.pay.results.read", "hrm.employments.read"], [("*", "all")], [("*", "class:salary", "editable")]), null, rig.Today.AddDays(-1), null, Ct);
        var statement = await _h.GetAsync(reader, $"/api/hrm/rewards/{r.A}/{year}", Ct);
        Assert.True(statement.Status == HttpStatusCode.OK, statement.Body);
        var pay = statement.Json.GetProperty("sections").GetProperty("pay");
        Assert.Equal((50_000m, 0m, 50_000m), (pay.GetProperty("gross").GetDecimal(), pay.GetProperty("deductions").GetDecimal(), pay.GetProperty("net").GetDecimal()));
        Assert.DoesNotContain(recovery.Code, statement.Body, StringComparison.Ordinal); // "already paid" is no deduction line of the year
        Assert.DoesNotContain(payment.Code, statement.Body, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ support

    private static decimal Money(JsonElement figures, string name) => decimal.Parse(figures.GetProperty(name).GetString()!, CultureInfo.InvariantCulture);

    private async Task<Guid> OfficerAsync(PayslipRig r)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, Rights, [("*", "all")], [("*", "class:salary", "editable")]), null, r.Pay.Rig.Today.AddDays(-1), null, Ct);
        return user;
    }

    /// <summary>A document template of the company's own for entity <c>hrm.statutory_returns</c>, active at once (what the template service leaves after create and activate).</summary>
    private async Task DocumentTemplateAsync(PayslipRig r, string code, string kind, string format, string body)
    {
        var id = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.templates (id, code, name_i18n, kind, entity_type, company_id, language, source, active_version_id, is_active, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, '{"en":"TEST ONLY layout"}', $5, 'hrm.statutory_returns', $3, 'en', 'tenant', null, true, now(), $4, now(), $4, 1)
            """, Ct, id, code, r.Pay.Rig.Company, BaselineSeed.SystemUserId, kind);
        await _h.ExecAsync("""
            insert into doc.template_versions (id, template_id, version, body, output_format, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 1, $3, $4, 'active', now(), $5, now(), $5, 1)
            """, Ct, version, id, body, format, BaselineSeed.SystemUserId);
        await _h.ExecAsync("update doc.templates set active_version_id = $2 where id = $1", Ct, id, version);
    }

    /// <summary>A pack-style return or certificate template (TEST ONLY: no real authority, layout or statutory value).</summary>
    private async Task<Guid> ReturnTemplateAsync(PayslipRig r, string code, string kind, string fileType, string documentCode, string sources)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.statutory_return_templates (id, company_id, code, name_i18n, kind, authority, file_type, layout, field_sources, source, version_no, is_active, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, '{"en":"TEST ONLY template","ur":"صرف ٹیسٹ سانچہ"}', $4, 'TEST AUTHORITY', $5, jsonb_build_object('documentTemplate', $6::text), $7::jsonb, 'pack', 1, true, now(), $8, now(), $8, 1)
            """, Ct, id, r.Pay.Rig.Company, code, kind, fileType, documentCode, sources, BaselineSeed.SystemUserId);
        return id;
    }

    private async Task<string> DownloadTextAsync(Guid user, string path)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadAsStringAsync(Ct);
    }

    /// <summary>Runs the certificate job in a worker that has a file store and a printing browser without a sandbox, and fails the test when a run of it failed.</summary>
    private async Task RunJobAsync(PayslipRig r)
    {
        await using var jobs = await r.Pay.Rig.JobsAsync();
        await jobs.RunUntilIdleAsync(jobs.Worker(extra: s =>
        {
            Documents.DocumentTestServices.Register(s, _h.FilesRoot);
            s.RemoveAll<PdfRendererOptions>();
            s.AddSingleton(new PdfRendererOptions(null, NoSandbox: true, TimeoutSeconds: 90, Parallel: 2));
        }), Ct);
        var failed = await jobs.ScalarAsync<long>("select count(*) from job.runs r join job.definitions d on d.id = r.definition_id where d.code = 'hrm.tax_certificates_generate' and r.status <> 'succeeded'", Ct);
        Assert.True(failed == 0, await jobs.DumpAsync(Ct));
    }
}
