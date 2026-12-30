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
    private static readonly string[] ReadInputs = ["hrm.pay.compensation.read", "hrm.pay_inputs.read"];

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
        // The tests of this class share one customer: a name, a birth date and an identifier of their own each time (two similar names with one birth date are a possible duplicate, which the hire refuses).
        first += Guid.NewGuid().ToString("N")[..6];
        var cnic = "35201" + System.Security.Cryptography.RandomNumberGenerator.GetInt32(10_000_000, 99_999_999).ToString(CultureInfo.InvariantCulture);
        var born = new DateOnly(1970, 1, 1).AddDays(System.Security.Cryptography.RandomNumberGenerator.GetInt32(10_000));
        var answer = await _rig.PostJsonAsync("/api/hrm/employments", new
        {
            person = new { firstName = first, lastName = "Paid", gender = "female", dateOfBirth = Iso(born), identifiers = new[] { new { kind = "cnic", countryCode = "PK", value = cnic } } },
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
            Row(_asha, amount: "abc"), // 10
            Row(_asha, amount: "\"12,50\""), // 11: 12.50 or 1250? refused, never guessed (review S1.86 M3)
            Row(_asha, amount: "100.12345"), // 12: more than the field keeps
            Row(_asha, units: "0.00004"), // 13
            Row(_asha, amount: "1000000000000000"), // 14: too large (L6)
            Row(_asha, amount: "10", units: "2")), Ct, _manager); // 15: payroll would ignore the units (L4)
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
        Assert.Equal(("amount", "errors.import.number_ambiguous"), found[11]);
        Assert.Equal(("amount", "errors.import.too_many_decimals"), found[12]);
        Assert.Equal(("units", "errors.import.too_many_decimals"), found[13]);
        Assert.Equal(("amount", "errors.import.number_too_large"), found[14]);
        Assert.Equal(("units", "errors.hrm.pay.input.amount_and_units"), found[15]);
        Assert.Equal(13, found.Count);

        // The problem file says it in words, the module's own refusals too (review S1.86 M6).
        var file = (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors.csv", Ct, _manager)).Text;
        Assert.Contains("employee_no: You cannot enter inputs to your own pay.", file, StringComparison.Ordinal);
        Assert.Contains("employee_no: This code does not exist.", file, StringComparison.Ordinal);

        // The rows wait for another payroll manager like entries of the page (R-3415), together as one request to look through; they are written with their batch when that person approves.
        await _rig.CommitAsync(id, Ct, skipErrors: true, user: _manager);
        Assert.Equal(0L, await CountAsync());
        var request = await _rig.ScalarAsync<Guid>("select (array_agg(r.id))[1] from iam.maker_checker_requests r join hrm.pay_periods p on p.id = r.subject_id where r.action_type = 'hrm.pay_inputs.enter' and r.status = 'pending' and p.pay_group_id = $1 having count(*) = 1", Ct, _groupId);
        Assert.Equal(HttpStatusCode.Forbidden, (await _rig.PostJsonAsync($"/api/iam/maker-checker-requests/{request}/approve", new { reason = "own" }, Ct, _manager)).Status);
        var colleague = await _rig.Docs.UserAsync(Ct, "payroll_manager", "tenant_admin");
        var approved = await _rig.PostJsonAsync($"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct, colleague);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Text);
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

        // A payroll officer's file is taken like their entries: every row waits (R-3415), and the check run asks nobody.
        var officer = await _rig.Docs.UserAsync(Ct, "payroll_officer", "tenant_admin");
        var (id, batch) = await _rig.UploadAndValidateAsync("hrm.pay_inputs", Csv, File([Row(_asha, amount: "777.25"), Row(_omar, units: "3"), .. Enumerable.Range(1, 99).Select(n => Row(_asha, amount: n.ToString(CultureInfo.InvariantCulture)))]), Ct, officer);
        Assert.True(batch.GetProperty("status").GetString() == "validated", batch + await _rig.Jobs.DumpAsync(Ct, _rig.Code));
        Assert.Equal(101, batch.GetProperty("okRows").GetInt32());
        Task<long> WaitingAsync() => _rig.ScalarAsync<long>("select count(*) from iam.maker_checker_requests where action_type = 'hrm.pay_inputs.enter' and requested_by = $1", Ct, officer);
        Assert.Equal(0L, await WaitingAsync());
        await _rig.CommitAsync(id, Ct, user: officer);
        Assert.Equal((2L, 0L), (await WaitingAsync(), await CountAsync())); // a request holds at most a hundred rows, as many as one person looks through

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

    [Fact]
    public async Task S186_review_M2_GHR_06_the_problem_file_shows_a_row_only_to_whom_the_page_shows_the_input_and_every_reading_is_logged()
    {
        var (id, _) = await _rig.UploadAndValidateAsync("hrm.pay_inputs", Csv, File(Row(_asha, _basic, "987654.32"), Row("E-NOBODY", amount: "111222.33")), Ct, _manager);
        var path = $"/api/itg/imports/batches/{id}/errors.csv";
        Task<long> LoggedAsync(Guid user) => _rig.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_inputs' and entity_id = $2 and action = 'export'", Ct, user, id);

        // The person who uploaded the file reads it back, and that is logged.
        var own = await _rig.GetAsync(path, Ct, _manager);
        Assert.Contains("987654.32", own.Text, StringComparison.Ordinal);
        Assert.Contains("111222.33", own.Text, StringComparison.Ordinal);
        Assert.Equal(1L, await LoggedAsync(_manager));

        // Payroll of the same company reads the row of an employee who exists; the row of nobody belongs to nobody they could be allowed to see.
        var colleague = await _rig.Docs.UserAsync(Ct, "payroll_officer", "tenant_admin");
        var seen = await _rig.GetAsync(path, Ct, colleague);
        Assert.Contains("987654.32", seen.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("111222.33", seen.Text, StringComparison.Ordinal);
        Assert.Contains("You may not read this row.", seen.Text, StringComparison.Ordinal);
        Assert.Equal(1L, await LoggedAsync(colleague));

        // Payroll of another company only: a file of this company is not found (R-2672); in a file of their own company the row of this company's employee is hidden.
        var companyB = (await _rig.UnitSetupAsync(Ct)).CompanyB;
        var manager = await _rig.ScalarAsync<Guid>("select id from iam.roles where code = 'payroll_manager'", Ct);
        var (elsewhere, sender) = (await _rig.Docs.UserAsync(Ct, "tenant_admin"), await _rig.Docs.UserAsync(Ct, "tenant_admin"));
        await GiveAsync(elsewhere, manager, companyB);
        await GiveAsync(sender, manager, companyB);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.GetAsync(path, Ct, elsewhere)).Status);
        var (theirs, _) = await _rig.UploadAndValidateAsync("hrm.pay_inputs", Csv, File(Row(_asha, _basic, "987654.32"), Row("E-NOBODY", amount: "111222.33")), Ct, sender);
        Assert.Equal(companyB, await _rig.ScalarAsync<Guid>("select company_id from itg.import_batches where id = $1", Ct, theirs));
        var hidden = await _rig.GetAsync($"/api/itg/imports/batches/{theirs}/errors.csv", Ct, elsewhere);
        Assert.Equal(HttpStatusCode.OK, hidden.Status);
        Assert.Contains("You may not read this row.", hidden.Text, StringComparison.Ordinal);
        Assert.DoesNotMatch("987654|111222|" + _asha, hidden.Text);
        Assert.Equal(0L, await _rig.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_inputs' and action = 'export'", Ct, elsewhere)); // no value was shown

        // The permission without the salary class.
        var blind = await _rig.Docs.UserAsync(Ct, "tenant_admin");
        var role = Guid.CreateVersion7();
        await _rig.ExecAsync("insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"No amounts\"}', 'tenant', now(), $3, now(), $3)", Ct, role, "na" + Guid.NewGuid().ToString("N")[..10], _manager);
        await _rig.ExecAsync("insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2)", Ct, role, ReadInputs);
        await _rig.ExecAsync("insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) select $1, '*', id from iam.data_scopes where code = 'all'", Ct, role);
        await _rig.ExecAsync("insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), $1, '*', 'class:salary', 'hidden', now(), $2, now(), $2)", Ct, role, _manager);
        await GiveAsync(blind, role, null);
        Assert.DoesNotMatch("987654|111222", (await _rig.GetAsync(path, Ct, blind)).Text);
        Assert.Equal(0L, await LoggedAsync(blind));
    }

    private Task GiveAsync(Guid user, Guid role, Guid? company) => _rig.ExecAsync(
        "insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), $1, $2, $3, 'test', current_date - 1, now(), $1, now(), $1)", Ct, user, role, company);
}
