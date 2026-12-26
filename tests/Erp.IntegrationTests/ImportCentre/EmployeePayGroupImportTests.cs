using System.Globalization;
using System.Net;
using System.Text;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.Itg;

namespace Erp.IntegrationTests.ImportCentre;

/// <summary>The optional column <c>pay_group</c> of the employee import (slice S1.87, R-2545). A customer of its own: <see cref="EmployeeImportTests"/> counts everybody in the shared one.</summary>
[Collection(TenancyGroup.Name)]
public sealed class EmployeePayGroupImportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Header = "company,employee_type,joining_date,reason_code,first_name,middle_name,last_name,name_local,gender,date_of_birth,father_or_spouse_name,identifier_kind,identifier_country,identifier_value,contact_kind,contact_value,org_unit,branch,title,manager_employee_no";

    private ImportRig _rig = null!;
    private Guid _hr;
    private Guid _company;
    private Guid _other;
    private string _place = string.Empty;
    private string _code = string.Empty;
    private string _joining = string.Empty;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _rig = await ImportRig.StartAsync(fx, Ct, "epg");
        _hr = await _rig.Docs.UserAsync(Ct, "hr_admin", "tenant_admin");
        (_other, _, _company, _code) = await _rig.UnitSetupAsync(Ct);
        var unit = "HR" + Guid.NewGuid().ToString("N")[..5].ToUpperInvariant();
        var (id, batch) = await _rig.UploadAndValidateAsync("org_units", "units.csv", Encoding.UTF8.GetBytes($"company,code,name_en,name_ur,unit_type,hierarchy,parent,valid_from\r\n{_code},{unit},People,,DEPT,REPORTING,,2026-01-01\r\n"), Ct);
        Assert.Equal(1, batch.GetProperty("okRows").GetInt32());
        await _rig.CommitAsync(id, Ct);
        _place = unit + "," + await _rig.ScalarAsync<string>("select code from org.branches where company_id = $1 order by created_at, id limit 1", Ct, _company);
        _joining = DateOnly.FromDateTime(_rig.Docs.Clock.UtcNow.UtcDateTime).AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private string Line(string first, string born, int number, string group) =>
        $"{_code},permanent,{_joining},,{first},,Row,,male,{born},,cnic,,{"3520" + number.ToString("D9", CultureInfo.InvariantCulture)},mobile,0300000{number},{_place},Clerk,,{group}";

    [Fact]
    public async Task S187_FR_HRM_EMP_07_FR_HRM_PAY_01_a_file_may_name_the_pay_group_by_its_code_and_a_wrong_one_is_refused_next_to_its_column()
    {
        // MON is a group of this company and of another one; THEIRS only of the other one.
        var maker = await _rig.Docs.UserAsync(Ct, "payroll_manager");
        async Task<Guid> Group(Guid company, string code)
        {
            var made = await _rig.PostJsonAsync("/api/hrm/pay-groups", new { companyId = company, code, nameI18n = new { en = code }, frequency = "monthly", taxYearStartMonth = 7 }, Ct, maker);
            Assert.True(made.Status == HttpStatusCode.Created, made.Text);
            return made.Json.GetProperty("id").GetGuid();
        }

        var mine = await Group(_company, "MON");
        await Group(_other, "MON");
        await Group(_other, "THEIRS");

        var lines = new[]
        {
            Line("Paid", "1992-06-01", 9001, "MON"),
            Line("Unpaid", "1992-06-02", 9002, ""),
            Line("Wrong", "1992-06-03", 9003, "NOSUCH"),
            Line("Foreign", "1992-06-04", 9004, "THEIRS"),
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
    public async Task S187_FR_KRN_INT_03_FR_ADM_INT_04_a_customer_from_before_the_column_gets_it_with_migrate_and_a_template_that_leaves_it_out_says_so()
    {
        const string Default = "default.hrm.employees";
        const string Without = "jsonb_set(mapping, '{columns}', (select jsonb_agg(c) from jsonb_array_elements(mapping->'columns') c where c->>'field' <> 'pay_group'))";
        Task<bool> ReadsAsync() => _rig.ScalarAsync<bool>("select mapping::text like '%pay_group%' from itg.import_templates where code = $1", Ct, Default);
        async Task<ImportSetupResult> MigrateAsync()
        {
            await using var owner = await fx.OpenTenantAsync(_rig.Code, TenantLogins.Owner, Ct);
            return await ImportSetup.EnsureAsync(owner, null, fx.Migrations.AccessFolders(["hrm"]), _rig.Docs.Clock.UtcNow, Ct);
        }

        // The template as provisioning wrote it before the column existed: a file with the column is taken without a wrong row, and the check says what is left out.
        await _rig.ExecAsync($"update itg.import_templates set mapping = {Without} where code = $1", Ct, Default);
        var file = Encoding.UTF8.GetBytes(Header + ",pay_group\r\n" + Line("Older", "1993-06-01", 9011, "NOSUCH") + "\r\n");
        var (id, batch) = await _rig.UploadAndValidateAsync("hrm.employees", "older.csv", file, Ct, _hr);
        Assert.Equal((1, 0), (batch.GetProperty("okRows").GetInt32(), batch.GetProperty("errorRows").GetInt32()));
        Assert.Equal(["pay_group"], batch.GetProperty("unreadColumns").EnumerateArray().Select(c => c.GetString()));
        var notice = (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, _hr)).Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal((1, "pay_group", "errors.import.column_not_read"), (notice.GetProperty("rowNo").GetInt32(), notice.GetProperty("field").GetString(), notice.GetProperty("message").GetString()));
        var sample = await _rig.TestAsync(await _rig.TemplateAsync("hrm.employees", Ct), "older.csv", file, Ct, _hr);
        Assert.True(sample.Status == HttpStatusCode.OK, sample.Text);
        Assert.Contains("errors.import.column_not_read", sample.Text, StringComparison.Ordinal);
        Assert.Equal(0, sample.Json.GetProperty("errorRows").GetInt32());

        // migrate brings the untouched template up to date; the same file is then refused next to its column.
        var upgraded = await MigrateAsync();
        Assert.Equal((0, 1, 0), (upgraded.Created, upgraded.Updated, upgraded.LeavingOut.Count));
        Assert.True(await ReadsAsync());
        var (_, again) = await _rig.UploadAndValidateAsync("hrm.employees", "again.csv", file, Ct, _hr);
        Assert.Equal((0, 1, 0), (again.GetProperty("okRows").GetInt32(), again.GetProperty("errorRows").GetInt32(), again.GetProperty("unreadColumns").GetArrayLength()));
        Assert.Equal(0, (await MigrateAsync()).Updated);

        // One the customer changed stays as it is and is named.
        await _rig.ExecAsync($"update itg.import_templates set mapping = {Without}, version = 2, updated_by = $2 where code = $1", Ct, Default, _hr);
        var named = await MigrateAsync();
        Assert.Equal((0, "default.hrm.employees does not read pay_group"), (named.Updated, Assert.Single(named.LeavingOut)));
        Assert.False(await ReadsAsync());
        await _rig.ExecAsync("update itg.import_templates set version = 1, updated_by = created_by where code = $1", Ct, Default);
        Assert.Equal(1, (await MigrateAsync()).Updated); // as it was for the other test of this customer
    }
}
