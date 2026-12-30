using System.Globalization;
using System.Net;
using System.Text;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.ImportCentre;

/// <summary>Gap part G16 (B84; FR-KRN-MET-02, R-3848) in a customer of its own: a compulsory own field does not stop a file import, which cannot send it.</summary>
[Collection(TenancyGroup.Name)]
public sealed class EmployeeImportOwnFieldTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Header = "company,employee_type,joining_date,reason_code,first_name,middle_name,last_name,name_local,gender,date_of_birth,father_or_spouse_name,identifier_kind,identifier_country,identifier_value,contact_kind,contact_value,org_unit,branch,title,manager_employee_no";

    private ImportRig _rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _rig = await ImportRig.StartAsync(fx, Ct, "gio");

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    [Fact]
    [Trait("Requirement", "FR-KRN-MET-02")]
    public async Task FR_KRN_MET_02_a_compulsory_own_field_does_not_stop_a_file_import_which_cannot_send_it()
    {
        var hr = await _rig.Docs.UserAsync(Ct, "hr_admin", "tenant_admin");
        var (_, _, companyId, company) = await _rig.UnitSetupAsync(Ct);
        var unit = "HR" + Guid.NewGuid().ToString("N")[..5].ToUpperInvariant();
        var (units, _) = await _rig.UploadAndValidateAsync("org_units", "units.csv", Encoding.UTF8.GetBytes($"company,code,name_en,name_ur,unit_type,hierarchy,parent,valid_from\r\n{company},{unit},People,,DEPT,REPORTING,,2026-01-01\r\n"), Ct);
        await _rig.CommitAsync(units, Ct);
        var branch = await _rig.ScalarAsync<string>("select code from org.branches where company_id = $1 order by created_at, id limit 1", Ct, companyId);
        foreach (var entity in new[] { "hrm.persons", "hrm.employments" })
        {
            var made = await _rig.PostJsonAsync("/api/cfg/custom-fields", new { entityType = entity, fieldKey = "g16_" + Guid.NewGuid().ToString("N")[..8], dataType = "text", label = new { en = "Own" }, isRequired = true }, Ct, hr);
            Assert.True(made.Status == HttpStatusCode.Created, made.Text);
        }

        var joining = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_rig.Docs.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime).AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var line = $"{company},permanent,{joining},,Own,,Field,,male,1990-01-01,,cnic,,3520000004001,mobile,03000004001,{unit},{branch},Clerk,";
        var (id, batch) = await _rig.UploadAndValidateAsync("hrm.employees", "own.csv", Encoding.UTF8.GetBytes(Header + "\r\n" + line + "\r\n"), Ct, hr);
        Assert.True(batch.GetProperty("okRows").GetInt32() == 1, (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=10", Ct, hr)).Text);
        var committed = await _rig.CommitAsync(id, Ct, user: hr);
        Assert.Equal("committed", committed.GetProperty("status").GetString());
    }
}
