using System.Globalization;
using System.Net;
using System.Text;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.ImportCentre;

/// <summary>The employee import type <c>hrm.employees</c> (slice S1.21b Build item 9, CR-123) in the real API and worker pipeline: the hire service runs inside the import transaction.</summary>
[Collection(TenancyGroup.Name)]
public sealed class EmployeeImportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Header = "company,employee_type,joining_date,reason_code,first_name,middle_name,last_name,name_local,gender,date_of_birth,father_or_spouse_name,identifier_kind,identifier_country,identifier_value,contact_kind,contact_value,org_unit,branch,title,manager_employee_no";

    private ImportRig _rig = null!;
    private Guid _hr;
    private string _company = string.Empty;
    private string _unit = string.Empty;
    private string _branch = string.Empty;
    private Guid _companyId;
    private string _joining = string.Empty;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _rig = await ImportRig.StartAsync(fx, Ct);
        _hr = await _rig.Docs.UserAsync(Ct, "hr_admin", "tenant_admin");
        var (_, _, company, code) = await _rig.UnitSetupAsync(Ct);
        _companyId = company;
        _company = code;
        _unit = "HR" + Guid.NewGuid().ToString("N")[..5].ToUpperInvariant();
        var (id, batch) = await _rig.UploadAndValidateAsync("org_units", "units.csv", Encoding.UTF8.GetBytes($"company,code,name_en,name_ur,unit_type,hierarchy,parent,valid_from\r\n{_company},{_unit},People,,DEPT,REPORTING,,2026-01-01\r\n"), Ct);
        Assert.Equal(1, batch.GetProperty("okRows").GetInt32());
        await _rig.CommitAsync(id, Ct);
        _branch = await _rig.ScalarAsync<string>("select code from org.branches where company_id = $1 order by created_at, id limit 1", Ct, company);
        // The company's own calendar day from the harness clock (Asia/Karachi), a month back so the hire is already in force.
        _joining = DateOnly.FromDateTime(_rig.Docs.Clock.UtcNow.UtcDateTime).AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    /// <summary>Letters only, so the name of row <paramref name="i"/> is its own (a name normalizes to its letters).</summary>
    private static string Letters(int i)
    {
        var text = new StringBuilder();
        do
        {
            text.Insert(0, (char)('a' + (i % 26)));
            i /= 26;
        }
        while (i > 0);
        return text.ToString();
    }

    private static string Cnic(int i) => "3520" + i.ToString("D9", CultureInfo.InvariantCulture);

    private string Line(string first, string last, string dob, string cnic, string? unit = null, string? branch = null, string title = "Clerk", string joining = "") =>
        $"{_company},permanent,{(joining.Length == 0 ? _joining : joining)},,{first},,{last},,male,{dob},,cnic,,{cnic},mobile,0300{cnic.PadLeft(7, '0')[^7..]},{unit ?? _unit},{branch ?? _branch},{title},";

    private static byte[] Csv(IEnumerable<string> lines) => Encoding.UTF8.GetBytes(Header + "\r\n" + string.Join("\r\n", lines) + "\r\n");

    private async Task HireExistingAsync(string first, string last, string dob, string cnic)
    {
        var place = (OrgUnit: await _rig.ScalarAsync<Guid>("select id from org.org_units where code = $1", Ct, _unit), Branch: await _rig.ScalarAsync<Guid>("select id from org.branches where company_id = $1 order by created_at, id limit 1", Ct, _companyId));
        var answer = await _rig.PostJsonAsync("/api/hrm/employments", new
        {
            person = new { firstName = first, lastName = last, gender = "male", dateOfBirth = dob, identifiers = new[] { new { kind = "cnic", countryCode = "PK", value = cnic } } },
            companyId = _companyId,
            employeeType = "permanent",
            joiningDate = _joining,
            assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Existing" },
        }, Ct, _hr);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Text);
    }

    private async Task<long> NumberOfAsync(string column, string table, string where = "true") =>
        await _rig.ScalarAsync<long>($"select coalesce(max(regexp_replace({column}, '[^0-9]', '', 'g')::bigint), 0) from {table} where {where}", Ct);

    [Fact]
    public async Task S121b_FR_HRM_EMP_07_FR_HRM_EMP_18_FR_KRN_INT_03_three_hundred_rows_with_five_exact_and_four_possible_duplicates_hire_291_and_queue_the_four()
    {
        // Nine people already on file: five whose identifiers the file repeats, four whose name and birth date it repeats.
        for (var i = 1; i <= 5; i++)
        {
            await HireExistingAsync("Old" + Letters(i), "Exact", "1980-02-0" + i, Cnic(900 + i));
        }

        for (var i = 1; i <= 4; i++)
        {
            await HireExistingAsync("Same" + Letters(i), "Person", "1981-03-0" + i, Cnic(950 + i));
        }

        var employeesBefore = await _rig.ScalarAsync<long>("select count(*) from hrm.employments", Ct);
        var lines = new List<string>();
        for (var i = 1; i <= 300; i++)
        {
            lines.Add(i switch
            {
                >= 11 and <= 15 => Line("Dup" + Letters(i), "Row", "1990-01-01", Cnic(900 + (i - 10))),
                >= 21 and <= 24 => Line("Same" + Letters(i - 20), "Person", "1981-03-0" + (i - 20), Cnic(2000 + i)),
                _ => Line("Imp" + Letters(i), "Row", $"199{i % 10}-0{1 + (i % 9)}-1{i % 9}", Cnic(i)),
            });
        }

        var (id, batch) = await _rig.UploadAndValidateAsync("hrm.employees", "employees.csv", Csv(lines), Ct, _hr);
        Assert.True(batch.GetProperty("status").GetString() == "validated", batch + await _rig.Jobs.DumpAsync(Ct, _rig.Code));
        Assert.True(291 == batch.GetProperty("okRows").GetInt32(), (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, _hr)).Text);
        Assert.Equal(9, batch.GetProperty("errorRows").GetInt32());

        // The check run wrote nothing and took no number from either series.
        Assert.Equal(employeesBefore, await _rig.ScalarAsync<long>("select count(*) from hrm.employments", Ct));
        Assert.Equal(employeesBefore, await NumberOfAsync("employee_no", "hrm.employments"));
        Assert.Equal(0, await _rig.ScalarAsync<long>("select count(*) from hrm.person_duplicate_cases where source = 'import'", Ct));

        var committed = await _rig.CommitAsync(id, Ct, skipErrors: true, user: _hr);
        Assert.True(committed.GetProperty("status").GetString() == "committed", committed + await _rig.Jobs.DumpAsync(Ct, _rig.Code));
        Assert.Equal(291, committed.GetProperty("createdRows").GetInt32());
        Assert.Equal(300, await _rig.ScalarAsync<long>("select count(*) from hrm.employments", Ct));
        Assert.Equal(300, await NumberOfAsync("employee_no", "hrm.employments")); // contiguous: the nine refused rows took no number
        Assert.True(304 == await _rig.ScalarAsync<long>("select count(*) from hrm.persons", Ct), (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, _hr)).Text); // the four possible duplicates are on file as people without an employment
        Assert.Equal(304, await NumberOfAsync("person_no", "hrm.persons"));
        Assert.Equal(300, await _rig.ScalarAsync<long>("select count(*) from hrm.employment_events where kind = 'hire'", Ct));
        Assert.Equal(0, await _rig.ScalarAsync<long>("select count(*) from hrm.persons p where not exists (select 1 from hrm.employments e where e.person_id = p.id) and not exists (select 1 from hrm.person_duplicate_cases c where c.person_id = p.id)", Ct));

        // The error file lists the nine, the five by identifier and the four as possible duplicates.
        var errors = (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, _hr)).Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(9, errors.Count);
        Assert.Equal(5, errors.Count(e => e.GetProperty("message").GetString() == "errors.hrm.identifier.duplicate"));
        Assert.Equal(4, errors.Count(e => e.GetProperty("message").GetString() == "errors.hrm.person.possible_duplicates"));
        Assert.Equal(["11", "12", "13", "14", "15", "21", "22", "23", "24"], errors.Select(e => e.GetProperty("rowNo").GetInt32() - 1).OrderBy(n => n).Select(n => n.ToString(CultureInfo.InvariantCulture)));

        // The review queue holds the four, open, with both persons.
        var queue = await _rig.GetAsync("/api/hrm/duplicates?status=open&limit=50", Ct, _hr);
        Assert.Equal(HttpStatusCode.OK, queue.Status);
        var items = queue.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(4, items.Count);
        Assert.All(items, i => Assert.Equal("import", i.GetProperty("source").GetString()));

        // An employee is never deleted by a rollback (FR-XM-05): the batch cannot be rolled back.
        Assert.False(committed.GetProperty("canRollback").GetBoolean());
        var rolled = await _rig.PostJsonAsync($"/api/itg/imports/batches/{id}/rollback", new { reason = "undo" }, Ct, _hr);
        Assert.Equal(HttpStatusCode.Conflict, rolled.Status);
        Assert.Contains("errors.import.rollback_not_allowed", rolled.Text, StringComparison.Ordinal);
        Assert.Equal(300, await _rig.ScalarAsync<long>("select count(*) from hrm.employments", Ct));

        // Every imported change is audited as an import.
        Assert.True(await _rig.ScalarAsync<long>("select count(*) from aud.change_log where source = 'import' and entity_type = 'hrm.employments'", Ct) >= 291);
    }

    [Fact]
    public async Task S121b_FR_HRM_EMP_07_FR_KRN_INT_03_a_row_the_hire_refuses_is_reported_next_to_its_column_and_a_repeated_identifier_in_the_file_is_caught()
    {
        var lines = new[]
        {
            Line("Good", "One", "1992-05-05", Cnic(7001)),
            Line("Bad", "Format", "1992-05-06", "12ab"),
            Line("Bad", "Unit", "1992-05-07", Cnic(7003), unit: "NOSUCHUNIT"),
            Line("Same", "File", "1992-05-08", Cnic(7001)),
            Line("Manager", "Gone", "1992-05-09", Cnic(7005)).TrimEnd(',') + ",E-NOPE",
        };
        var (id, batch) = await _rig.UploadAndValidateAsync("hrm.employees", "mixed.csv", Csv(lines), Ct, _hr);
        Assert.True(batch.GetProperty("status").GetString() == "validated", batch.ToString());
        Assert.Equal(1, batch.GetProperty("okRows").GetInt32());
        var errors = (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, _hr)).Json.GetProperty("items").EnumerateArray().ToDictionary(e => e.GetProperty("rowNo").GetInt32() - 1, e => (Field: e.GetProperty("field").GetString(), Message: e.GetProperty("message").GetString()));
        Assert.Equal("identifier_value", errors[2].Field);
        Assert.Equal("org_unit", errors[3].Field);
        Assert.Equal("errors.import.lookup_unknown", errors[3].Message);
        Assert.Equal("identifier_value", errors[4].Field);
        Assert.Equal("errors.hrm.identifier.duplicate", errors[4].Message); // the first row of the file is already on file inside the check run
        Assert.Equal("manager_employee_no", errors[5].Field);
        Assert.Equal(0, await _rig.ScalarAsync<long>("select count(*) from hrm.persons where first_name in ('Good', 'Bad', 'Same', 'Manager')", Ct));
    }

    [Fact]
    public async Task S187_FR_HRM_EMP_07_FR_HRM_PAY_01_a_file_may_name_the_pay_group_by_its_code_and_a_wrong_one_is_refused_next_to_its_column()
    {
        // MON is a group of this company and of another one; THEIRS only of the other one.
        var maker = await _rig.Docs.UserAsync(Ct, "payroll_manager");
        var other = (await _rig.UnitSetupAsync(Ct)).CompanyB;
        async Task<Guid> Group(Guid company, string code)
        {
            var made = await _rig.PostJsonAsync("/api/hrm/pay-groups", new { companyId = company, code, nameI18n = new { en = code }, frequency = "monthly", taxYearStartMonth = 7 }, Ct, maker);
            Assert.True(made.Status == HttpStatusCode.Created, made.Text);
            return made.Json.GetProperty("id").GetGuid();
        }

        var mine = await Group(_companyId, "MON");
        await Group(other, "MON");
        await Group(other, "THEIRS");

        var lines = new[]
        {
            Line("Paid", "One", "1992-06-01", Cnic(9001)) + ",MON",
            Line("Unpaid", "Two", "1992-06-02", Cnic(9002)) + ",",
            Line("Wrong", "Three", "1992-06-03", Cnic(9003)) + ",NOSUCH",
            Line("Foreign", "Four", "1992-06-04", Cnic(9004)) + ",THEIRS",
        };
        var file = Encoding.UTF8.GetBytes(Header + ",pay_group\r\n" + string.Join("\r\n", lines) + "\r\n");
        var (id, batch) = await _rig.UploadAndValidateAsync("hrm.employees", "groups.csv", file, Ct, _hr);
        Assert.True(batch.GetProperty("status").GetString() == "validated", batch.ToString());
        var errors = (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, _hr)).Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([3, 4], errors.Select(e => e.GetProperty("rowNo").GetInt32() - 1).Order());
        Assert.All(errors, e => Assert.Equal("pay_group", e.GetProperty("field").GetString()));
        await _rig.CommitAsync(id, Ct, skipErrors: true, user: _hr);
        Task<string> GroupOf(string name) => _rig.ScalarAsync<string>("select coalesce(a.pay_group_id::text, 'none') from hrm.employment_assignments a join hrm.employments e on e.id = a.employment_id join hrm.persons p on p.id = e.person_id where p.first_name = $1", Ct, name);
        Assert.Equal(mine.ToString(), await GroupOf("Paid"));
        Assert.Equal("none", await GroupOf("Unpaid"));
    }

    [Fact]
    public async Task S121b_FR_HRM_EMP_07_FR_KRN_IAM_13_a_person_without_the_hire_permission_cannot_import_employees()
    {
        var clerk = await _rig.Docs.UserAsync(Ct, "tenant_admin");
        var types = await _rig.GetAsync("/api/itg/imports/types", Ct, clerk);
        var type = types.Json.EnumerateArray().Single(t => t.GetProperty("code").GetString() == "hrm.employees");
        Assert.False(type.GetProperty("canRun").GetBoolean());
        var template = await _rig.TemplateAsync("hrm.employees", Ct);
        var refused = await _rig.UploadAsync(template, "employees.csv", Csv([Line("No", "Right", "1993-01-01", Cnic(8001))]), Ct, clerk);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal(0, await _rig.ScalarAsync<long>("select count(*) from hrm.persons where first_name = 'No'", Ct));

        var hr = (await _rig.GetAsync("/api/itg/imports/types", Ct, _hr)).Json.EnumerateArray().Single(t => t.GetProperty("code").GetString() == "hrm.employees");
        Assert.True(hr.GetProperty("canRun").GetBoolean());
        Assert.Equal(21, hr.GetProperty("columns").GetArrayLength());
    }
}
