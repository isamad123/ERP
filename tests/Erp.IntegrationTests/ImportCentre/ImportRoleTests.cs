using System.Net;
using System.Text;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.ImportCentre;

/// <summary>The shipped roles <c>payroll_manager</c> and <c>hr_admin</c> use the import centre (product owner, 2026-12-26, R-2429): only for the types they may create records of, and they see nothing of the others.</summary>
[Collection(TenancyGroup.Name)]
public sealed class ImportRoleTests(TenancyFixture fx) : IAsyncLifetime
{
    private ImportRig _rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _rig = await ImportRig.StartAsync(fx, Ct, "irl");

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    [Theory]
    [InlineData("payroll_manager", new[] { "hrm.pay_inputs" })]
    [InlineData("hr_admin", new[] { "hrm.employees", "hrm.site_applicability", "hrm.sites", "hrm.tasks" })]
    public async Task S187_FR_KRN_INT_03_FR_KRN_IAM_13_a_shipped_role_imports_its_own_types_and_neither_loads_nor_reads_another(string role, string[] own)
    {
        var user = await _rig.Docs.UserAsync(Ct, role);
        var types = await _rig.GetAsync("/api/itg/imports/types", Ct, user);
        Assert.True(types.Status == HttpStatusCode.OK, types.Text);
        var all = types.Json.EnumerateArray().ToDictionary(t => t.GetProperty("code").GetString()!, t => t.GetProperty("canRun").GetBoolean());
        Assert.Equal(own, all.Where(t => t.Value).Select(t => t.Key).Order(StringComparer.Ordinal));

        foreach (var type in all.Where(t => !t.Value).Select(t => t.Key))
        {
            var template = await _rig.TemplateAsync(type, Ct);
            var loaded = await _rig.UploadAsync(template, "rows.csv", Encoding.UTF8.GetBytes("code\r\nSECRETROW\r\n"), Ct, user);
            Assert.True(loaded.Status == HttpStatusCode.Forbidden, $"{type}: {loaded.Status} {loaded.Text}");
            Assert.Contains("errors.import.type_forbidden", loaded.Text, StringComparison.Ordinal);
        }

        // Somebody else's file of a type the role has no right for: not in the list, and its address answers "not found" to every reading and every step.
        var (id, batch) = await _rig.UploadAndValidateAsync("org_units", "units.csv", Encoding.UTF8.GetBytes("company,code,name_en,name_ur,unit_type,hierarchy,parent,valid_from\r\nSECRETROW,U1,People,,DEPT,REPORTING,,2026-01-01\r\n"), Ct);
        Assert.Equal(1, batch.GetProperty("errorRows").GetInt32());
        var list = await _rig.GetAsync("/api/itg/imports/batches?limit=100", Ct, user);
        Assert.True(list.Status == HttpStatusCode.OK, list.Text);
        Assert.Empty(list.Json.GetProperty("items").EnumerateArray());
        foreach (var path in new[] { "", "/errors", "/errors.csv" })
        {
            var read = await _rig.GetAsync($"/api/itg/imports/batches/{id}{path}", Ct, user);
            Assert.True(read.Status is HttpStatusCode.NotFound, $"{path}: {read.Status}");
            Assert.DoesNotContain("SECRETROW", read.Text, StringComparison.Ordinal);
        }

        foreach (var step in new[] { "validate", "commit", "rollback" })
        {
            var done = await _rig.PostJsonAsync($"/api/itg/imports/batches/{id}/{step}", new { skipErrors = true, reason = "try" }, Ct, user);
            Assert.True(done.Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden, $"{step}: {done.Status} {done.Text}");
        }
    }

    [Fact]
    public async Task R2672_FR_KRN_IAM_12_a_file_belongs_to_a_company_and_only_who_may_import_there_checks_or_commits_it()
    {
        var (companyB, codeB, companyA, _) = await _rig.UnitSetupAsync(Ct);
        var importer = await _rig.UnitImporterAsync(companyB, Ct); // may import for company B only; the first company is another one
        var file = Encoding.UTF8.GetBytes("company,code,name_en,name_ur,unit_type,hierarchy,parent,valid_from\r\n" + codeB + ",R2672,People,,DEPT,REPORTING,,2026-01-01\r\n");
        var loaded = await _rig.UploadAsync(await _rig.TemplateAsync("org_units", Ct), "units.csv", file, Ct, importer);
        Assert.True(loaded.Status == HttpStatusCode.Created, loaded.Text);
        var id = loaded.Json.GetProperty("id").GetGuid();
        Assert.Equal(companyB, await _rig.ScalarAsync<Guid>("select company_id from itg.import_batches where id = $1", Ct, id)); // the company the right covers, not simply the first one

        await _rig.ExecAsync("update iam.user_roles set company_id = $2 where user_id = $1", Ct, importer, companyA); // the right covers the other company now
        var refused = await _rig.PostJsonAsync($"/api/itg/imports/batches/{id}/validate", new { }, Ct, importer);
        Assert.True(refused.Status == HttpStatusCode.Forbidden, $"{refused.Status} {refused.Text}");
        await _rig.ExecAsync("update iam.user_roles set company_id = $2 where user_id = $1", Ct, importer, companyB);
        Assert.Equal(HttpStatusCode.Accepted, (await _rig.PostJsonAsync($"/api/itg/imports/batches/{id}/validate", new { }, Ct, importer)).Status);
    }

    [Fact]
    public async Task S194_FR_KRN_IAM_12_a_file_of_rows_that_belong_to_no_company_needs_the_right_for_all_companies()
    {
        var (companyB, _, _, _) = await _rig.UnitSetupAsync(Ct);
        var importer = await _rig.UnitImporterAsync(companyB, Ct);
        await _rig.ExecAsync("insert into iam.role_permissions (role_id, permission_id) select u.role_id, p.id from iam.user_roles u, iam.permissions p where u.user_id = $1 and p.code = 'ref.holidays.create'", Ct, importer);
        var template = await _rig.TemplateAsync("holidays", Ct);
        var file = (await _rig.GetAsync($"/api/itg/imports/templates/{template}/file?format=csv", Ct)).Bytes;
        var refused = await _rig.UploadAsync(template, "holidays.csv", file, Ct, importer);
        Assert.True(refused.Status == HttpStatusCode.Forbidden && refused.Text.Contains("errors.access.all_companies", StringComparison.Ordinal), $"{refused.Status} {refused.Text}");
        await _rig.ExecAsync("update iam.user_roles set company_id = null where user_id = $1", Ct, importer);
        Assert.Equal(HttpStatusCode.Created, (await _rig.UploadAsync(template, "holidays.csv", file, Ct, importer)).Status);
    }
}
