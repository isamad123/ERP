using System.Globalization;
using System.Net;
using System.Text;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.ImportCentre;

/// <summary>
/// The import type <c>hrm.pay_inputs</c> (slice S1.86 item 6; FR-HRM-PAY-07 "importable from files", closes R-174; R-2414, R-2415) in the real API and worker pipeline: the pay-input service of
/// S1.35a runs inside the import transaction, so a file is refused exactly what the page is refused.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PayInputImportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Header = "company,employee_no,pay_group,period_start,component,amount,units";
    private const string Csv = "inputs.csv";

    private ImportRig _rig = null!;
    private Guid _manager;
    private Guid _hr;
    private Guid _companyId;
    private Guid _groupId;
    private string _company = string.Empty;
    private string _start = string.Empty;
    private string _asha = string.Empty;
    private string _omar = string.Empty;
    private string _own = string.Empty;

    // The tests of this class share one customer and company, so each brings its own codes.
    private readonly string _group = "M" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
    private readonly string _bonus = "B" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
    private readonly string _basic = "S" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _rig = await ImportRig.StartAsync(fx, Ct, "di");
        _manager = await _rig.Docs.UserAsync(Ct, "payroll_manager", "tenant_admin");
        _hr = await _rig.Docs.UserAsync(Ct, "hr_admin", "tenant_admin");
        var (_, _, company, code) = await _rig.UnitSetupAsync(Ct);
        (_companyId, _company) = (company, code);
        var unit = "PU" + Guid.NewGuid().ToString("N")[..5].ToUpperInvariant();
        var (id, _) = await _rig.UploadAndValidateAsync("org_units", "units.csv", Encoding.UTF8.GetBytes($"company,code,name_en,name_ur,unit_type,hierarchy,parent,valid_from\r\n{_company},{unit},Pay,,DEPT,REPORTING,,2026-01-01\r\n"), Ct, _hr);
        await _rig.CommitAsync(id, Ct);

        var today = DateOnly.FromDateTime(_rig.Docs.Clock.UtcNow.UtcDateTime);
        var group = await _rig.PostJsonAsync("/api/hrm/pay-groups", new { companyId = company, code = _group, nameI18n = new { en = "Monthly", ur = "ماہانہ" }, frequency = "monthly", taxYearStartMonth = 7 }, Ct, _manager);
        Assert.True(group.Status == HttpStatusCode.Created, group.Text);
        _groupId = group.Json.GetProperty("id").GetGuid();
        var periods = await _rig.PostJsonAsync($"/api/hrm/pay-groups/{_groupId}/periods/generate", new { taxYear = today.Month >= 7 ? today.Year : today.Year - 1 }, Ct, _manager);
        Assert.True(periods.Status == HttpStatusCode.Created, periods.Text);
        _start = Iso(new DateOnly(today.Year, today.Month, 1));

        await ComponentAsync(_bonus, oneTime: true, "manual");
        await ComponentAsync(_basic, oneTime: false, "fixed");
        var place = (Unit: await _rig.ScalarAsync<Guid>("select id from org.org_units where code = $1", Ct, unit), Branch: await _rig.ScalarAsync<Guid>("select id from org.branches where company_id = $1 order by created_at, id limit 1", Ct, company));
        _asha = await HireAsync("Asha", place.Unit, place.Branch, today);
        _omar = await HireAsync("Omar", place.Unit, place.Branch, today);
        _own = await HireAsync("Payman", place.Unit, place.Branch, today);
        await _rig.ExecAsync("update hrm.employments set user_ref = $2 where employee_no = $1", Ct, _own, _manager);
    }

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private async Task ComponentAsync(string code, bool oneTime, string method)
    {
        var made = await _rig.PostJsonAsync("/api/hrm/pay-components", new
        {
            companyId = _companyId, code, nameI18n = new { en = code, ur = code }, kind = "earning", payslipOrder = 10, isRecurring = !oneTime, isOneTimeAllowed = oneTime,
            version = new { validFrom = "2020-01-01", method, proRataRule = "none" },
        }, Ct, _manager);
        Assert.True(made.Status == HttpStatusCode.Created, made.Text);
    }

    private async Task<string> HireAsync(string first, Guid unit, Guid branch, DateOnly today)
    {
        // The tests of this class share one customer: a name and an identifier of their own each time.
        first += Guid.NewGuid().ToString("N")[..6];
        var cnic = "35201" + System.Security.Cryptography.RandomNumberGenerator.GetInt32(10_000_000, 99_999_999).ToString(CultureInfo.InvariantCulture);
        var answer = await _rig.PostJsonAsync("/api/hrm/employments", new
        {
            person = new { firstName = first, lastName = "Paid", gender = "female", dateOfBirth = "1985-05-05", identifiers = new[] { new { kind = "cnic", countryCode = "PK", value = cnic } } },
            companyId = _companyId, employeeType = "permanent", joiningDate = Iso(today.AddDays(-90)), assignment = new { orgUnitId = unit, branchId = branch, title = "Clerk", payGroupId = _groupId },
        }, Ct, _hr);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Text);
        return await _rig.ScalarAsync<string>("select e.employee_no from hrm.employments e join hrm.persons p on p.id = e.person_id where p.first_name = $1", Ct, first);
    }

    private string Row(string employee, string? component = null, string amount = "", string units = "", string? start = null) => $"{_company},{employee},{_group},{start ?? _start},{component ?? _bonus},{amount},{units}";

    private static byte[] File(params string[] rows) => Encoding.UTF8.GetBytes(Header + "\r\n" + string.Join("\r\n", rows) + "\r\n");

    private Task<long> CountAsync() => _rig.ScalarAsync<long>("select count(*) from hrm.pay_inputs i join hrm.pay_periods p on p.id = i.pay_period_id where p.pay_group_id = $1", Ct, _groupId);

    [Fact]
    public async Task FR_HRM_PAY_07_FR_KRN_INT_03_a_file_adds_the_good_rows_names_the_problem_of_each_bad_one_and_the_check_run_stores_nothing()
    {
        var (id, batch) = await _rig.UploadAndValidateAsync("hrm.pay_inputs", Csv, File(
            Row(_asha, amount: "1250.5075"), // 1
            Row(_omar, units: "2.5"), // 2
            Row("E-NOBODY", amount: "10"), // 3
            Row(_own, amount: "99999"), // 4: never one's own pay (FR-XM-32)
            Row(_asha, component: _basic, amount: "10"), // 5: takes no one-time amounts
            Row(_asha, component: "NOPE", amount: "10"), // 6
            Row(_asha), // 7: neither an amount nor units
            Row(_asha, amount: "-5"), // 8
            Row(_asha, amount: "10", start: "2026-01-02"), // 9: no period starts on this day
            Row(_asha, amount: "abc")), Ct, _manager); // 10
        Assert.True(batch.GetProperty("status").GetString() == "validated", batch + await _rig.Jobs.DumpAsync(Ct, _rig.Code));
        var problems = await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, _manager);
        Assert.True(batch.GetProperty("okRows").GetInt32() == 2, problems.Text);
        Assert.Equal(0L, await CountAsync()); // the check run is rolled back
        var found = problems.Json.GetProperty("items").EnumerateArray().ToDictionary(e => e.GetProperty("rowNo").GetInt32() - 1, e => (Field: e.GetProperty("field").GetString(), Message: e.GetProperty("message").GetString()));
        Assert.Equal(("employee_no", "errors.import.lookup_unknown"), found[3]);
        Assert.Equal(("employee_no", "errors.hrm.pay.input.own_pay"), found[4]);
        Assert.Equal(("component", "errors.hrm.pay.input.component_not_allowed"), found[5]);
        Assert.Equal(("component", "errors.import.lookup_unknown"), found[6]);
        Assert.Equal(("amount", "errors.hrm.pay.input.amount_or_units"), found[7]);
        Assert.Equal(("amount", "errors.hrm.pay.input.negative"), found[8]);
        Assert.Equal(("period_start", "errors.hrm.pay.input.period_unknown"), found[9]);
        Assert.Equal(("amount", "errors.import.not_a_number"), found[10]);
        Assert.Equal(8, found.Count);

        await _rig.CommitAsync(id, Ct, skipErrors: true, user: _manager);
        Assert.Equal(2L, await CountAsync());
        Assert.Equal(2L, await _rig.ScalarAsync<long>("select count(*) from hrm.pay_inputs where import_batch_id = $1 and source_type = 'import' and status = 'pending' and created_by = $2 and currency_code = 'PKR'", Ct, id, _manager));
        Assert.Equal(1250.5075m, await _rig.ScalarAsync<decimal>("select i.amount from hrm.pay_inputs i join hrm.employments e on e.id = i.employment_id where e.employee_no = $1", Ct, _asha)); // to the last digit
        Assert.Equal(2.5m, await _rig.ScalarAsync<decimal>("select i.units from hrm.pay_inputs i join hrm.employments e on e.id = i.employment_id where e.employee_no = $1", Ct, _omar));

        // Never deleted by a rollback; each is cancelled on the page like any other input.
        var rollback = await _rig.PostJsonAsync($"/api/itg/imports/batches/{id}/rollback", new { reason = "wrong file" }, Ct, _manager);
        Assert.Equal(HttpStatusCode.Conflict, rollback.Status);
        Assert.Equal(2L, await CountAsync());
        var input = await _rig.ScalarAsync<Guid>("select i.id from hrm.pay_inputs i join hrm.pay_periods p on p.id = i.pay_period_id where i.units is not null and p.pay_group_id = $1", Ct, _groupId);
        Assert.Equal(HttpStatusCode.OK, (await _rig.PostJsonAsync($"/api/hrm/pay-inputs/{input}/cancel", null, Ct, _manager)).Status);
    }

    [Fact]
    public async Task FR_HRM_PAY_07_GHR_06_a_file_needs_the_rights_of_the_page_and_its_rows_are_read_only_by_people_who_may_read_salaries()
    {
        // HR may use the import centre but not enter pay.
        var refused = await _rig.UploadAsync(await _rig.TemplateAsync("hrm.pay_inputs", Ct), Csv, File(Row(_asha, amount: "10")), Ct, _hr);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);

        // A payroll officer reads amounts but may not write them: units go in, an amount does not, exactly as on the page.
        var officer = await _rig.Docs.UserAsync(Ct, "payroll_officer", "tenant_admin");
        var (id, batch) = await _rig.UploadAndValidateAsync("hrm.pay_inputs", Csv, File(Row(_asha, amount: "777.25"), Row(_omar, units: "3")), Ct, officer);
        Assert.True(batch.GetProperty("status").GetString() == "validated", batch + await _rig.Jobs.DumpAsync(Ct, _rig.Code));
        Assert.Equal(1, batch.GetProperty("okRows").GetInt32());
        var problem = Assert.Single((await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, officer)).Json.GetProperty("items").EnumerateArray());
        Assert.Equal("errors.access.field_not_editable", problem.GetProperty("message").GetString());

        // The problem file repeats the rows. Another payroll person reads it; HR, who runs other imports, does not learn that the batch exists.
        Assert.Equal(HttpStatusCode.OK, (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors.csv", Ct, _manager)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors.csv", Ct, _hr)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.GetAsync($"/api/itg/imports/batches/{id}", Ct, _hr)).Status);
        Assert.DoesNotContain(id.ToString(), (await _rig.GetAsync("/api/itg/imports/batches?type=hrm.pay_inputs", Ct, _hr)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_PAY_07_FR_XM_05_a_period_that_was_closed_between_the_check_and_the_commit_takes_nothing()
    {
        var (id, batch) = await _rig.UploadAndValidateAsync("hrm.pay_inputs", Csv, File(Row(_asha, amount: "10")), Ct, _manager);
        Assert.Equal(1, batch.GetProperty("okRows").GetInt32());
        await _rig.ExecAsync("update hrm.pay_periods set status = 'closed' where pay_group_id = $1 and start_date = $2", Ct, _groupId, DateOnly.ParseExact(_start, "yyyy-MM-dd", CultureInfo.InvariantCulture));
        await _rig.CommitAsync(id, Ct, user: _manager);
        Assert.Equal(0L, await CountAsync());
        Assert.Contains("errors.hrm.pay.input.period_closed", (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, _manager)).Text, StringComparison.Ordinal);
    }
}
