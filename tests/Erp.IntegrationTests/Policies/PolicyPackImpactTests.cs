#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Packs;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Packs.PackTestSupport;
using static Erp.IntegrationTests.Policies.PolicyTestSupport;

namespace Erp.IntegrationTests.Policies;

/// <summary>
/// The employee-level preview of a staged pack release (slice S1.73a, R-953; FR-HRM-POL-05): which employees' policy results an upgrade would
/// change, with nothing written. The customer is a harness of its own (a pack installs into every company of its country).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PolicyPackImpactTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FR_HRM_POL_05_the_preview_names_the_employees_a_pack_upgrade_would_change_and_writes_nothing()
    {
        await KeyAsync(fx);
        var h = await AccessHarness.ForTenantAsync(fx, "pi");
        h.Clock.Reset();
        var today = h.Today;
        var admin = await h.UserAsync(Ct, null, "tenant_admin", "hr_admin");
        var company = await h.CompanyAsync(Ct);
        await using (var c = await h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(c, "update org.companies set country_code = 'PK' where id = $1", Ct, company);
        }

        var id = NewId();
        var key = "test_leave:PK_" + Code(id)[..8].ToUpperInvariant();
        await PublishAsync(fx, id, "1.0.0", [new TestObject("policy", key, new { name = new { en = "Pack leave" }, parameters = new { days = 10 } })]);
        var installed = await h.PostAsync(admin, "/api/cfg/packs/install", new { packId = id }, Ct);
        Assert.True(installed.Status == HttpStatusCode.OK, installed.Body);

        // The pack assigns nobody: HR assigns its policy to everyone, then an employee is hired.
        var policy = await h.ScalarAsync<Guid>("select id from hrm.policies where company_id = $1 and code = $2", Ct, company, key[(key.IndexOf(':', StringComparison.Ordinal) + 1)..]);
        Assert.Equal(HttpStatusCode.OK, (await h.ActivateSetAsync(admin, company, "test_leave", today.AddYears(-1), Ct, (policy, 1, []))).Status);
        var place = await h.PlaceAsync(company, Ct);
        var person = (Guid)(await h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var hired = await h.PostAsync(admin, "/api/hrm/employments", new
        {
            personId = person, companyId = company, employeeType = "permanent", joiningDate = Iso(today.AddDays(-200)),
            assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer" },
        }, Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);

        await PublishAsync(fx, id, "1.0.1", [new TestObject("policy", key, new { name = new { en = "Pack leave" }, parameters = new { days = 12 } })]);
        var versionsBefore = await h.ScalarAsync<long>("select count(*) from hrm.policy_versions where policy_id = $1", Ct, policy);
        var preview = await h.PostAsync(admin, "/api/hrm/policies/pack-impact", new { packId = id }, Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal("1.0.1", preview.Json.GetProperty("toVersion").GetString());
        var one = preview.Json.GetProperty("policies").EnumerateArray().Single(p => p.GetProperty("key").GetString() == key && p.GetProperty("companyId").GetGuid() == company);
        Assert.Equal("update", one.GetProperty("effect").GetString());
        Assert.Equal(1, one.GetProperty("changed").GetInt32());
        var difference = one.GetProperty("items")[0].GetProperty("differences")[0];
        Assert.Equal("version", difference.GetProperty("kind").GetString());
        Assert.Equal("days", difference.GetProperty("parameters")[0].GetString());
        Assert.Equal(versionsBefore, await h.ScalarAsync<long>("select count(*) from hrm.policy_versions where policy_id = $1", Ct, policy)); // nothing written

        // A person without the pack permission, and an unknown pack, are refused.
        var hrOnly = await h.UserAsync(Ct, null, "hr_admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostAsync(hrOnly, "/api/hrm/policies/pack-impact", new { packId = id }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostAsync(admin, "/api/hrm/policies/pack-impact", new { }, Ct)).Status);
    }
}
