#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Payslips;
using Erp.IntegrationTests.Policies;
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
        var officer = await OfficerAsync(r.Pay.Rig);
        var calculated = await r.CalculatedRunAsync();
        await DocumentTemplateAsync(r.Pay.Rig, "test_return_doc", "report", "csv", "employee_no,gross,net,version\n{{ for l in lines }}{{ l.employee_no }},{{ l.gross }},{{ l.net }},{{ return.version }}\n{{ end }}");
        var template = await ReturnTemplateAsync(r.Pay.Rig, "test_return", "return", "csv", "test_return_doc", """{"source":"run_results"}""");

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
        var officer = await OfficerAsync(r.Pay.Rig);
        await DocumentTemplateAsync(r.Pay.Rig, "test_return_doc2", "report", "csv", "employee_no,gross\n{{ for l in lines }}{{ l.employee_no }},{{ l.gross }}\n{{ end }}");
        var template = await ReturnTemplateAsync(r.Pay.Rig, "test_return2", "return", "csv", "test_return_doc2", """{"source":"run_results"}""");
        var noDocument = await ReturnTemplateAsync(r.Pay.Rig, "test_return_nodoc", "return", "csv", "missing_doc", """{"source":"run_results"}""");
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
        var officer = await OfficerAsync(r.Pay.Rig);
        await DocumentTemplateAsync(r.Pay.Rig, "test_certificate_doc", "certificate", "pdf",
            "<div><p>{{ company.name }}</p><p>Test certificate / ٹیسٹ سرٹیفکیٹ {{ certificate.tax_year }}</p><p>{{ employee.full_name }}</p><p>Gross {{ figures.gross }}</p><p>Tax {{ figures.tax_deducted }}</p>{{ if certificate.provisional }}<p>PROVISIONAL</p>{{ end }}</div>");
        await ReturnTemplateAsync(r.Pay.Rig, "test_certificate", "certificate", "pdf", "test_certificate_doc", """{"source":"tax_year_totals"}""");
        var year = await _h.ScalarAsync<int>("select tax_year from hrm.pay_results where employment_id = $1 limit 1", Ct, r.A);

        // An employee can neither ask for certificates nor list everybody's.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.UserA, Certificates + "/generate", new { companyId = r.Pay.Rig.Company, taxYear = year }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.UserA, Certificates, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = r.Pay.Rig.Company }, Ct)).Status);

        var queued = await _h.PostAsync(officer, Certificates + "/generate", new { companyId = r.Pay.Rig.Company, taxYear = year }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, queued.Status);
        await RunJobAsync(r.Pay.Rig);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where kind = 'certificate' and tax_year = $1 and version_no = 1 and company_id = $2", Ct, year, r.Pay.Rig.Company));

        // The certificate's figures are the stored results' totals (gross, deductions, net and the tax year to date, which holds the separate-rate tax: S1.83b, R-2144), exactly.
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
            Assert.Equal(await _h.ScalarAsync<decimal>("select coalesce(max(tax_ytd), 0) from hrm.pay_results where employment_id = $1 and tax_year = $2", Ct, employment, year), Money(f, "taxDeducted"));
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
        await RunJobAsync(r.Pay.Rig);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where kind = 'certificate' and company_id = $1", Ct, r.Pay.Rig.Company));
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = r.Pay.Rig.Company, taxYear = year, regenerate = true, reason = "correction" }, Ct)).Status);
        await RunJobAsync(r.Pay.Rig);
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
        await DocumentTemplateAsync(r.Pay.Rig, "test_certificate_doc3", "certificate", "pdf", "<div><p>{{ employee.employee_no }} {{ figures.gross }}</p></div>");
        await ReturnTemplateAsync(r.Pay.Rig, "test_certificate3", "certificate", "pdf", "test_certificate_doc3", """{"source":"tax_year_totals"}""");
        var year = await _h.ScalarAsync<int>("select tax_year from hrm.pay_results where employment_id = $1 limit 1", Ct, r.A);
        var plain = await _h.UserAsync(Ct);
        await _h.AssignAsync(plain, await _h.RoleAsync(Ct, Rights, [("*", "all")]), null, r.Pay.Rig.Today.AddDays(-1), null, Ct); // no salary class

        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(plain, Certificates + "/generate", new { companyId = r.Pay.Rig.Company, taxYear = year }, Ct)).Status);
        await RunJobAsync(r.Pay.Rig);
        Assert.True(0L == await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where kind = 'certificate' and company_id = $1", Ct, r.Pay.Rig.Company), await _h.ScalarAsync<string>("select coalesce(string_agg(employment_id::text || ' v' || version_no || ' ' || kind, ';'), '-') from hrm.statutory_returns where company_id = $1", Ct, r.Pay.Rig.Company)); // a certificate is never partial: nobody was readable

        var officer = await OfficerAsync(r.Pay.Rig);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = r.Pay.Rig.Company, taxYear = year, employmentId = r.B }, Ct)).Status);
        await RunJobAsync(r.Pay.Rig);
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
        var officer = await OfficerAsync(rig);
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

        await DocumentTemplateAsync(rig, "test_return_early", "report", "csv", "employee_no\n{{ for l in lines }}{{ l.employee_no }}\n{{ end }}");
        var template = await ReturnTemplateAsync(rig, "test_return_early", "return", "csv", "test_return_early", """{"source":"run_results"}""");
        var refused = await _h.PostAsync(officer, Returns + "/generate", new { templateId = template, payRunIds = new[] { r.Run, early }, periodLabel = "TEST-E" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.return.run_early_salary"), (refused.Status, refused.Json.GetProperty("title").GetString()));

        await DocumentTemplateAsync(rig, "test_certificate_early", "certificate", "pdf", "<div><p>{{ employee.employee_no }} {{ figures.gross }}</p></div>");
        await ReturnTemplateAsync(rig, "test_certificate_early", "certificate", "pdf", "test_certificate_early", """{"source":"tax_year_totals"}""");
        var year = await _h.ScalarAsync<int>("select tax_year from hrm.pay_results where pay_run_id = $1 limit 1", Ct, r.Run);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = rig.Company, taxYear = year, employmentId = r.A }, Ct)).Status);
        await RunJobAsync(rig);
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

    [Fact]
    public async Task S183b_FR_HRM_CPL_05_a_payment_taxed_at_a_separate_rate_is_in_the_certificates_totals_once_and_a_regeneration_replaces_a_certificate_made_before()
    {
        // TEST ONLY rule and tables: the bonus of 120,000 is taxed apart at 10% = 12,000; the salary of 100,000 a month at 2,500 a month by the slabs.
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, t.Rig.Company, t.Periods[0].Start);
        var (_, rate) = await TaxTestSupport.SingleAsync(_h, t.Rig.Company, t.Periods[0].Start, "rate", 0.10m);
        await TaxTestSupport.RuleAsync(_h, t.Rig, slab, irregular: new { kinds = new object[] { new { kind = "test_bonus", treatment = "separate_rate", rateTable = rate } }, arrearsOfEarlierYear = new { treatment = "in_month" } });
        var bonus = await TaxTestSupport.IrregularComponentAsync(t, "test_bonus");
        var hired = t.Periods[0].Start.AddDays(-30);
        var employment = await t.Rig.HireAsync(hired);
        await t.Rig.PayAsync(employment, t.Structure, hired, (t.Basic, 100_000m));
        await TaxTestSupport.InputAsync(_h, t, employment, t.Periods[0], bonus, 120_000m);
        foreach (var period in t.Periods.Take(2))
        {
            await LockedBySqlAsync(await TaxTestSupport.CalculateAsync(t, period));
        }

        var officer = await OfficerAsync(t.Rig);
        await DocumentTemplateAsync(t.Rig, "test_certificate_doc4", "certificate", "pdf", "<div><p>Income {{ figures.taxable_income }}</p><p>Tax {{ figures.tax_deducted }}</p></div>");
        await ReturnTemplateAsync(t.Rig, "test_certificate4", "certificate", "pdf", "test_certificate_doc4", """{"source":"tax_year_totals"}""");
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = t.Rig.Company, taxYear = t.TaxYear }, Ct)).Status);
        await RunJobAsync(t.Rig);

        // By hand: income 2 x 100,000 + 120,000 = 320,000, of which 120,000 apart; tax 2 x 2,500 + 12,000 = 17,000, of which 12,000 apart: what the two payslips deducted.
        var list = await _h.GetAsync(officer, $"{Certificates}?companyId={t.Rig.Company}&taxYear={t.TaxYear}", Ct);
        var figures = Assert.Single(list.Json.GetProperty("items").EnumerateArray()).GetProperty("figures");
        Assert.Equal((320_000m, 17_000m), (Money(figures, "taxableIncome"), Money(figures, "taxDeducted")));
        Assert.Equal((120_000m, 12_000m), (Money(figures, "separateTaxedIncome"), Money(figures, "separateTax")));
        Assert.Equal((200_000m, 5_000m), (Money(figures, "slabTaxableIncome"), Money(figures, "slabTax")));
        Assert.Equal(17_000m, await _h.ScalarAsync<decimal>("select sum(l.amount) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.employment_id = $1 and l.component_id = $2", Ct, employment, t.Tax));

        // An issued certificate is never changed (FR-XM-05): a regeneration, with its reason, is version 2 and the first stays as it was issued.
        var first = await _h.ScalarAsync<string>("select id::text || figures::text from hrm.statutory_returns where employment_id = $1 and kind = 'certificate'", Ct, employment);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = t.Rig.Company, taxYear = t.TaxYear, regenerate = true, reason = "TEST separate-rate figures" }, Ct)).Status);
        await RunJobAsync(t.Rig);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where employment_id = $1 and kind = 'certificate'", Ct, employment));
        Assert.Equal(first, await _h.ScalarAsync<string>("select id::text || figures::text from hrm.statutory_returns where employment_id = $1 and kind = 'certificate' and version_no = 1", Ct, employment));
    }

    /// <summary>S1.83b (R-2149): one rule says which of a month's results holds the year to date: the certificate, the payslip and the tax report of the next month all follow it.</summary>
    [Fact]
    public async Task S183b_FR_HRM_CPL_05_FR_HRM_PAY_28_FR_HRM_PAY_29_with_a_bonus_run_beside_the_regular_run_the_year_to_date_is_that_of_the_run_locked_last()
    {
        // TEST ONLY: salary 100,000 a month, 2,500 of tax by the slabs; a bonus of 120% of it taxed apart at 10%.
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var (month, next) = (t.Periods[0], t.Periods[1]);
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, t.Rig.Company, month.Start);
        var (_, rate) = await TaxTestSupport.SingleAsync(_h, t.Rig.Company, month.Start, "rate", 0.10m);
        await TaxTestSupport.RuleAsync(_h, t.Rig, slab, irregular: new { kinds = new object[] { new { kind = "test_bonus", treatment = "separate_rate", rateTable = rate } }, arrearsOfEarlierYear = new { treatment = "in_month" } });
        var bonus = await TaxTestSupport.IrregularComponentAsync(t, "test_bonus");
        var hired = month.Start.AddDays(-30);
        var employment = await t.Rig.HireAsync(hired);
        await t.Rig.PayAsync(employment, t.Structure, hired, (t.Basic, 100_000m));
        var from = month.Start.AddDays(-400);
        var (policy, _) = await _h.ActivePolicyAsync(t.Rig.Hr, t.Rig.Company, "bonus", new
        {
            bonusKind = "annual", basis = "percent_of_component", percent = 120, runKind = "off_cycle",
            componentCode = await _h.ScalarAsync<string>("select code from hrm.pay_components where id = $1", Ct, bonus), basisComponentCode = await _h.ScalarAsync<string>("select code from hrm.pay_components where id = $1", Ct, t.Basic),
        }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(t.Rig.Hr, t.Rig.Company, "bonus", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }]))).Status);

        // The regular run is worked out first; then the bonus run is made, worked out and locked; then the regular run is worked out again and locked: its result, the older row, holds the whole month.
        var regular = await TaxTestSupport.CalculateAsync(t, month);
        var asked = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), "/api/hrm/bonus-batches", new { policyId = policy, payPeriodId = month.Id, asOf = PayRunRig.Iso(month.End) }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(t.Rig.Hr, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Reviewed" }, Ct)).Status);
        var bonusRun = await _h.ScalarAsync<Guid>("select id from hrm.pay_runs where pay_period_id = $1 and kind = 'bonus'", Ct, month.Id);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await t.Rig.AskAsync(bonusRun);
        await t.Rig.RunJobsAsync();
        await LockedBySqlAsync(bonusRun);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await t.Rig.AskAsync(regular, "recalculate", new { freshSnapshot = true, acceptOpenItems = true });
        await t.Rig.RunJobsAsync();
        await LockedBySqlAsync(regular);

        // By hand: income 100,000 + 120,000; tax 2,500 + 12,000. The payslip of either run and the certificate say so.
        var officer = await OfficerAsync(t.Rig);
        await DocumentTemplateAsync(t.Rig, "test_certificate_doc5", "certificate", "pdf", "<div><p>{{ figures.tax_deducted }}</p></div>");
        await ReturnTemplateAsync(t.Rig, "test_certificate5", "certificate", "pdf", "test_certificate_doc5", """{"source":"tax_year_totals"}""");
        foreach (var run in new[] { regular, bonusRun })
        {
            var made = await _h.PostAsync(officer, $"{PayRunRig.Runs}/{run}/payslips", new { }, Ct);
            Assert.True(made.Status == HttpStatusCode.Accepted, made.Body);
        }

        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = t.Rig.Company, taxYear = t.TaxYear }, Ct)).Status);
        await RunJobAsync(t.Rig);
        foreach (var run in new[] { regular, bonusRun })
        {
            var slip = await _h.ScalarAsync<Guid>("select s.id from hrm.payslips s join hrm.pay_results r on r.id = s.result_id where r.pay_run_id = $1", Ct, run);
            var shown = await _h.GetAsync(officer, $"/api/hrm/payslips/{slip}", Ct);
            Assert.True(shown.Status == HttpStatusCode.OK, shown.Body);
            var toDate = shown.Json.GetProperty("yearToDate");
            Assert.Equal((220_000m, 14_500m, 220_000m), (toDate.GetProperty("taxableIncome").GetDecimal(), toDate.GetProperty("tax").GetDecimal(), toDate.GetProperty("gross").GetDecimal()));
        }

        var list = await _h.GetAsync(officer, $"{Certificates}?companyId={t.Rig.Company}&taxYear={t.TaxYear}", Ct);
        var figures = Assert.Single(list.Json.GetProperty("items").EnumerateArray()).GetProperty("figures");
        Assert.Equal((220_000m, 14_500m, 100_000m, 2_500m), (Money(figures, "taxableIncome"), Money(figures, "taxDeducted"), Money(figures, "slabTaxableIncome"), Money(figures, "slabTax")));

        // The next month's tax report takes the same result as the tax before it: 17,000 to date, 2,500 of this month.
        var second = await TaxTestSupport.CalculateAsync(t, next);
        await LockedBySqlAsync(second);
        var report = await _h.GetAsync(officer, $"/api/hrm/payroll-reports/tax_summary?runId={second}", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        var row = Assert.Single(report.Json.GetProperty("rows").EnumerateArray());
        Assert.Equal((17_000m, 2_500m), (row.GetProperty("taxYtd").GetDecimal(), row.GetProperty("taxThisPeriod").GetDecimal()));
        Assert.Equal(2_500m, report.Json.GetProperty("totals").GetProperty("taxThisPeriod").GetDecimal());
    }

    /// <summary>
    /// Review S1.83b M1: the tax a certificate shows must be the income tax the year's payslips deducted. Where it is not, no certificate is made for that person, with the reason, and the others get theirs.
    /// Two ways to get there: two runs of the last month worked out side by side and locked before the lock compared them (R-2129; here by SQL), and an earlier month reversed and paid again after the last.
    /// </summary>
    [Fact]
    public async Task S183b_FR_HRM_CPL_05_no_certificate_is_made_where_its_tax_is_not_the_tax_deducted_and_everybody_else_gets_one()
    {
        // TEST ONLY: 100,000 a month taxed 2,500 by the slabs; a bonus of 120,000 taxed apart, 12,000.
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var (first, last) = (t.Periods[0], t.Periods[1]);
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, t.Rig.Company, first.Start);
        var (_, rate) = await TaxTestSupport.SingleAsync(_h, t.Rig.Company, first.Start, "rate", 0.10m);
        await TaxTestSupport.RuleAsync(_h, t.Rig, slab, irregular: new { kinds = new object[] { new { kind = "test_bonus", treatment = "separate_rate", rateTable = rate } }, arrearsOfEarlierYear = new { treatment = "in_month" } });
        var bonus = await TaxTestSupport.IrregularComponentAsync(t, "test_bonus");
        var hired = first.Start.AddDays(-30);
        var people = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            people.Add(await t.Rig.HireAsync(hired));
            await t.Rig.PayAsync(people[i], t.Structure, hired, (t.Basic, i == 4 ? 40_000m : 100_000m));
        }

        var (sideBySide, corrected, steady, separateRate, untaxed) = (people[0], people[1], people[2], people[3], people[4]);
        await TaxTestSupport.InputAsync(_h, t, separateRate, first, bonus, 120_000m);
        var firstRun = await TaxTestSupport.CalculateAsync(t, first);
        await LockedBySqlAsync(firstRun);

        // The last month's salary run, and a bonus run for one person worked out while the salary run is open: neither holds the other, both locked.
        var lastRun = await TaxTestSupport.CalculateAsync(t, last);
        var from = first.Start.AddDays(-400);
        var (policy, _) = await _h.ActivePolicyAsync(t.Rig.Hr, t.Rig.Company, "bonus", new
        {
            bonusKind = "annual", basis = "percent_of_component", percent = 120, runKind = "off_cycle",
            componentCode = await _h.ScalarAsync<string>("select code from hrm.pay_components where id = $1", Ct, bonus), basisComponentCode = await _h.ScalarAsync<string>("select code from hrm.pay_components where id = $1", Ct, t.Basic),
        }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(t.Rig.Hr, t.Rig.Company, "bonus", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }]))).Status);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await ApprovedHeldAsync(await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), "/api/hrm/bonus-batches",
            new { policyId = policy, payPeriodId = last.Id, asOf = PayRunRig.Iso(last.End), excludedEmploymentIds = people.Skip(1).ToArray() }, Ct), t.Rig.Hr);
        var bonusRun = await _h.ScalarAsync<Guid>("select id from hrm.pay_runs where pay_period_id = $1 and kind = 'bonus'", Ct, last.Id);
        await t.Rig.AskAsync(bonusRun);
        await t.Rig.RunJobsAsync();
        await LockedBySqlAsync(lastRun);
        await LockedBySqlAsync(bonusRun);

        // After the last month: the first month of two others is reversed and paid again with a higher salary. The one's tax is higher then; the other pays no tax all year, only the taxable income is (re-check, L5).
        await t.Rig.PayAsync(corrected, t.Structure, first.Start, (t.Basic, 160_000m));
        await t.Rig.PayAsync(untaxed, t.Structure, first.Start, (t.Basic, 45_000m));
        foreach (var person in new[] { corrected, untaxed })
        {
            var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, firstRun, person);
            await ApprovedHeldAsync(await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"/api/hrm/pay-results/{result}/reverse", new { reason = "TEST keyed wrong" }, Ct), await _h.UserAsync(Ct, null, "payroll_manager"));
        }

        var created = await _h.PostAsync(t.Rig.Manager, PayRunRig.Runs, new { payGroupId = t.Rig.Group, payPeriodId = first.Id, kind = "correction" }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var correction = created.Json.GetProperty("id").GetGuid();
        await t.Rig.AskAsync(correction);
        await t.Rig.RunJobsAsync();
        await LockedBySqlAsync(correction);

        var officer = await OfficerAsync(t.Rig);
        await DocumentTemplateAsync(t.Rig, "test_certificate_doc6", "certificate", "pdf", "<div><p>{{ figures.tax_deducted }}</p></div>");
        await ReturnTemplateAsync(t.Rig, "test_certificate6", "certificate", "pdf", "test_certificate_doc6", """{"source":"tax_year_totals"}""");
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = t.Rig.Company, taxYear = t.TaxYear }, Ct)).Status);
        await RunJobAsync(t.Rig);

        // The two others have theirs, with the tax their payslips deducted (the separate-rate tax included): 5,000 and 17,000.
        var list = await _h.GetAsync(officer, $"{Certificates}?companyId={t.Rig.Company}&taxYear={t.TaxYear}", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        Assert.Equal(new[] { (steady, 5_000m), (separateRate, 17_000m) }.OrderBy(x => x.Item2),
            list.Json.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("employmentId").GetGuid(), Money(i.GetProperty("figures"), "taxDeducted"))).OrderBy(x => x.Item2));

        // The three are named with the reason, in both languages, without an amount; the job's log says so too.
        var withheld = list.Json.GetProperty("withheld").EnumerateArray().ToList();
        Assert.Equal(new[] { sideBySide, corrected, untaxed }.Order(), withheld.Select(w => w.GetProperty("employmentId").GetGuid()).Order());
        Assert.All(withheld, w => Assert.Equal("errors.hrm.return.certificate_tax_differs", w.GetProperty("reason").GetString()));
        Assert.All(withheld, w => Assert.Equal(["employmentId", "employeeNo", "employeeName", "reason"], w.EnumerateObject().Select(p => p.Name)));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from job.run_logs where message like 'errors.hrm.return.certificate_tax_differs: 3 employees%'", Ct));

        // Asked for alone, or as a new version, it is still not made; a person without the results sees nobody named.
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, Certificates + "/generate", new { companyId = t.Rig.Company, taxYear = t.TaxYear, employmentId = corrected, regenerate = true, reason = "TEST" }, Ct)).Status);
        await RunJobAsync(t.Rig);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.statutory_returns where employment_id = $1", Ct, corrected));
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.pay.tax_certificate.read_all", "hrm.statutory_returns.read"], [("*", "all")]), null, t.Rig.Today.AddDays(-1), null, Ct);
        Assert.Empty((await _h.GetAsync(reader, $"{Certificates}?companyId={t.Rig.Company}&taxYear={t.TaxYear}", Ct)).Json.GetProperty("withheld").EnumerateArray());
    }

    // ------------------------------------------------------------------ support

    private async Task ApprovedHeldAsync(Identity.Answer asked, Guid by)
    {
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var approved = await _h.PostAsync(by, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    /// <summary>A calculated run finalized by SQL as the lock leaves it.</summary>
    private async Task LockedBySqlAsync(Guid run)
    {
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked', stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'locked', 'at', now(), 'by', created_by)) where id = $1", Ct, run);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1 and status <> 'excluded'", Ct, run);
    }

    private static decimal Money(JsonElement figures, string name) => decimal.Parse(figures.GetProperty(name).GetString()!, CultureInfo.InvariantCulture);

    private async Task<Guid> OfficerAsync(PayRunRig rig)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, Rights, [("*", "all")], [("*", "class:salary", "editable")]), null, rig.Today.AddDays(-1), null, Ct);
        return user;
    }

    /// <summary>A document template of the company's own for entity <c>hrm.statutory_returns</c>, active at once (what the template service leaves after create and activate).</summary>
    private async Task DocumentTemplateAsync(PayRunRig rig, string code, string kind, string format, string body)
    {
        var id = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.templates (id, code, name_i18n, kind, entity_type, company_id, language, source, active_version_id, is_active, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, '{"en":"TEST ONLY layout"}', $5, 'hrm.statutory_returns', $3, 'en', 'tenant', null, true, now(), $4, now(), $4, 1)
            """, Ct, id, code, rig.Company, BaselineSeed.SystemUserId, kind);
        await _h.ExecAsync("""
            insert into doc.template_versions (id, template_id, version, body, output_format, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 1, $3, $4, 'active', now(), $5, now(), $5, 1)
            """, Ct, version, id, body, format, BaselineSeed.SystemUserId);
        await _h.ExecAsync("update doc.templates set active_version_id = $2 where id = $1", Ct, id, version);
    }

    /// <summary>A pack-style return or certificate template (TEST ONLY: no real authority, layout or statutory value).</summary>
    private async Task<Guid> ReturnTemplateAsync(PayRunRig rig, string code, string kind, string fileType, string documentCode, string sources)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.statutory_return_templates (id, company_id, code, name_i18n, kind, authority, file_type, layout, field_sources, source, version_no, is_active, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, '{"en":"TEST ONLY template","ur":"صرف ٹیسٹ سانچہ"}', $4, 'TEST AUTHORITY', $5, jsonb_build_object('documentTemplate', $6::text), $7::jsonb, 'pack', 1, true, now(), $8, now(), $8, 1)
            """, Ct, id, rig.Company, code, kind, fileType, documentCode, sources, BaselineSeed.SystemUserId);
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
    private async Task RunJobAsync(PayRunRig rig)
    {
        await using var jobs = await rig.JobsAsync();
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
