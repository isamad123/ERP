using System.Globalization;
using System.Text;
using Erp.IntegrationTests.ImportCentre;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Sites;

/// <summary>
/// The import types <c>hrm.sites</c> and <c>hrm.site_applicability</c> (slice S1.64a Build item 5; FR-HRM-ATT-34) through the real import centre and worker: the check run is the
/// preview and refuses a half-given circle; the commit makes the site with its first sealed fence through the site services, and the bulk assignment names a unit.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-ATT-34")]
public sealed class SiteImportTests(TenancyFixture fx) : IAsyncLifetime
{
    private ImportRig _rig = null!;
    private Guid _hr;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _rig = await ImportRig.StartAsync(fx, Ct);
        _hr = await _rig.Docs.UserAsync(Ct, "hr_admin", "tenant_admin");
    }

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private async Task<string> LocationAsync(Guid company)
    {
        var code = "IMP" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var branch = await _rig.ScalarAsync<Guid>("select id from org.branches where company_id = $1 order by created_at, id limit 1", Ct, company);
        await _rig.ExecAsync("""
            insert into org.locations (id, company_id, code, name_i18n, branch_id, address, region_code, time_zone, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, '{"en":"Imported"}', $4, '{}', 'PB', 'Asia/Karachi', now(), $5, now(), $5)
            """, Ct, Guid.CreateVersion7(), company, code, branch, BaselineSeed.SystemUserId);
        return code;
    }

    [Fact]
    public async Task FR_HRM_ATT_34_sites_and_who_they_apply_to_are_imported_with_a_preview()
    {
        var company = _rig.Docs.Company;
        var companyCode = await _rig.ScalarAsync<string>("select code from org.companies where id = $1", Ct, company);
        var (good, bad) = (await LocationAsync(company), await LocationAsync(company));
        var csv = "company,location,kind,latitude,longitude,radius_m,valid_from,fence_label,note\r\n"
            + $"{companyCode},{good},factory,24.860700,67.001100,150,,Main gate,Imported\r\n"
            + $"{companyCode},{bad},office,24.9,67.1,,,,\r\n";
        var (id, batch) = await _rig.UploadAndValidateAsync("hrm.sites", "sites.csv", Encoding.UTF8.GetBytes(csv), Ct, _hr);
        Assert.Equal(1, batch.GetProperty("okRows").GetInt32());
        Assert.Equal(1, batch.GetProperty("errorRows").GetInt32());
        Assert.Equal(0, await _rig.ScalarAsync<long>("select count(*) from hrm.attendance_sites s join org.locations l on l.id = s.location_id where l.code in ($1, $2)", Ct, good, bad)); // the check run writes nothing
        var done = await _rig.CommitAsync(id, Ct, skipErrors: true, user: _hr);
        Assert.Equal(1, done.GetProperty("okRows").GetInt32());
        var site = await _rig.ScalarAsync<Guid>("select s.id from hrm.attendance_sites s join org.locations l on l.id = s.location_id where l.code = $1", Ct, good);
        Assert.Equal("imported", await _rig.ScalarAsync<string>("select source from hrm.geo_fences where site_id = $1", Ct, site));
        Assert.Equal(150m, await _rig.ScalarAsync<decimal>("select radius_m from hrm.geo_fences where site_id = $1", Ct, site));
        Assert.Equal(0, await _rig.ScalarAsync<long>("select count(*) from hrm.attendance_sites s join org.locations l on l.id = s.location_id where l.code = $1", Ct, bad));

        var unit = "IU" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await _rig.UnitSetupAsync(Ct); // the unit type DEPT
        await _rig.ExecAsync("""
            insert into org.org_units (id, company_id, code, name_i18n, unit_type_id, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, '{"en":"Imported unit"}', (select id from org.org_unit_types where code = 'DEPT'), now(), $4, now(), $4)
            """, Ct, Guid.CreateVersion7(), company, unit, BaselineSeed.SystemUserId);
        var from = DateOnly.FromDateTime(_rig.Docs.Clock.UtcNow.UtcDateTime).AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var rows = "company,location,kind,employee_no,unit,with_sub_units,employee_type,precedence,valid_from,valid_to\r\n"
            + $"{companyCode},{good},primary,,{unit},true,,10,{from},\r\n"
            + $"{companyCode},{good},secondary,,,,,20,{from},\r\n"; // neither a person nor a rule: refused, never everyone by accident
        var (applied, check) = await _rig.UploadAndValidateAsync("hrm.site_applicability", "who.csv", Encoding.UTF8.GetBytes(rows), Ct, _hr);
        Assert.True(check.GetProperty("okRows").GetInt32() == 1, check.ToString() + await _rig.ScalarAsync<string>("select coalesce(string_agg(row_no || ':' || coalesce(field, '') || ':' || message, '; '), '') from itg.import_batch_errors where batch_id = $1", Ct, applied));
        await _rig.CommitAsync(applied, Ct, skipErrors: true, user: _hr);
        Assert.Equal(1, await _rig.ScalarAsync<long>("select count(*) from hrm.site_applicability where site_id = $1 and kind = 'primary' and rule is not null", Ct, site));
    }
}
