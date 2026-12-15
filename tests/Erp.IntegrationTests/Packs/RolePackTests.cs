using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Packs.PackTestSupport;

namespace Erp.IntegrationTests.Packs;

/// <summary>
/// Slice S1.74a (CR-164, R-1263; FR-ADM-ROL-12): roles exported from one customer as configuration-package objects, built into a signed pack and installed in
/// another: the same permissions, scopes and field rules; a role the customer or a module made is never taken over; an unknown permission is refused, never
/// dropped; a pack never adds permissions to a role people hold (the role designer does, under segregation of duties).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class RolePackTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Packs = "/api/cfg/packs";
    private static readonly string[] Locations = ["org.locations.read", "org.locations.update"];
    private static readonly string[] ReadOnly = ["org.locations.read"];
    private static readonly string[] Nothing = ["nothing.at_all.read"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await KeyAsync(fx);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FR_ADM_ROL_12_a_role_exported_from_one_customer_installs_in_another_with_the_same_rules()
    {
        var source = await _h.ProvisionAsync("ra", Ct);
        var sourceAdmin = await _h.UserAsync(Ct, source, "tenant_admin");
        var role = await _h.RoleAsync(Ct, Locations, [("org.locations", "all")], [("org.locations", "region_code", "masked")], code: source);
        var code = await Scalar<string>(source, "select code from iam.roles where id = $1", role);

        var exported = await _h.GetAsync(sourceAdmin, "/api/iam/roles/export?codes=" + code, Ct, source);
        Assert.Equal(HttpStatusCode.OK, exported.Status);
        var obj = exported.Json.GetProperty("objects").EnumerateArray().Single();
        Assert.Equal("role", obj.GetProperty("type").GetString());
        Assert.Equal(code, obj.GetProperty("key").GetString());
        var value = obj.GetProperty("value");
        Assert.Equal(Locations, value.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal("all", value.GetProperty("scopes").GetProperty("org.locations").GetString());

        var id = NewId("roles");
        await PublishAsync(fx, id, "1.0.0", [new TestObject("role", code, JsonSerializer.Deserialize<object>(value.GetRawText())!)]);
        var target = await _h.ProvisionAsync("rb", Ct);
        var admin = await _h.UserAsync(Ct, target, "tenant_admin");
        var installed = await _h.PostAsync(admin, Packs + "/install", new { packId = id }, Ct, target);
        Assert.True(installed.Status == HttpStatusCode.OK, installed.Body);

        Assert.Equal("pack", await Scalar<string>(target, "select source from iam.roles where code = $1", code));
        Assert.Equal(2L, await Scalar<long>(target, "select count(*) from iam.role_permissions rp join iam.roles r on r.id = rp.role_id where r.code = $1", code));
        Assert.Equal("masked", await Scalar<string>(target, "select fp.access from iam.field_policies fp join iam.roles r on r.id = fp.role_id where r.code = $1 and fp.field_key = 'region_code'", code));
        Assert.Equal("all", await Scalar<string>(target, "select ds.code from iam.role_data_scopes rds join iam.roles r on r.id = rds.role_id join iam.data_scopes ds on ds.id = rds.data_scope_id where r.code = $1", code));
        // The export of the installed role reads back exactly what was exported.
        var again = (await _h.GetAsync(admin, "/api/iam/roles/export?codes=" + code, Ct, target)).Json.GetProperty("objects")[0].GetProperty("value");
        Assert.Equal(value.GetProperty("permissions").GetRawText(), again.GetProperty("permissions").GetRawText());
        Assert.Equal(value.GetProperty("fields").GetRawText(), again.GetProperty("fields").GetRawText());
        // A security event says a role was made, as when the role designer makes one.
        Assert.True(await Scalar<long>(target, "select count(*) from aud.security_events where event_type = 'iam.role_created' and details::text like '%' || $1 || '%'", code) >= 1);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct, target), "/api/iam/roles/export", Ct, target)).Status);
    }

    [Fact]
    public async Task FR_ADM_ROL_12_a_pack_never_takes_over_a_customers_role_never_drops_an_unknown_permission_and_never_widens_a_held_role()
    {
        var target = await _h.ProvisionAsync("rc", Ct);
        var admin = await _h.UserAsync(Ct, target, "tenant_admin");

        var takeover = NewId("rt");
        await PublishAsync(fx, takeover, "1.0.0", [new TestObject("role", "tenant_admin", new { name = new { en = "Taken" }, permissions = ReadOnly })]);
        // The module's role already exists with other content: the installer keeps the customer's (here the module's) role as it is and writes nothing to it.
        var before = await Scalar<long>(target, "select count(*) from iam.role_permissions rp join iam.roles r on r.id = rp.role_id where r.code = 'tenant_admin'");
        var kept = await _h.PostAsync(admin, Packs + "/install", new { packId = takeover }, Ct, target);
        Assert.True(kept.Status == HttpStatusCode.OK, kept.Body);
        Assert.Equal("module", await Scalar<string>(target, "select source from iam.roles where code = 'tenant_admin'"));
        Assert.Equal(before, await Scalar<long>(target, "select count(*) from iam.role_permissions rp join iam.roles r on r.id = rp.role_id where r.code = 'tenant_admin'"));
        Assert.NotEqual("Taken", await Scalar<string>(target, "select name_i18n->>'en' from iam.roles where code = 'tenant_admin'"));

        var unknown = NewId("ru");
        await PublishAsync(fx, unknown, "1.0.0", [new TestObject("role", "auditors_" + unknown.Replace("-", "_", StringComparison.Ordinal)[^6..], new { name = new { en = "Auditors" }, permissions = Nothing })]);
        var refusedUnknown = await _h.PostAsync(admin, Packs + "/install", new { packId = unknown }, Ct, target);
        Assert.NotEqual(HttpStatusCode.OK, refusedUnknown.Status);
        Assert.Contains("errors.packs.role_permission_unknown", refusedUnknown.Body, StringComparison.Ordinal);

        // Version 1.0.0 makes a role; somebody is given it; 1.0.1 would add a permission: refused, the role keeps its permissions.
        var held = NewId("rh");
        var roleCode = "clerks_" + held.Replace("-", "_", StringComparison.Ordinal)[^6..];
        await PublishAsync(fx, held, "1.0.0", [new TestObject("role", roleCode, new { name = new { en = "Clerks" }, permissions = ReadOnly })]);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, Packs + "/install", new { packId = held }, Ct, target)).Status);
        var clerk = await _h.UserAsync(Ct, target);
        await _h.AssignAsync(clerk, await Scalar<Guid>(target, "select id from iam.roles where code = $1", roleCode), null, _h.Today.AddDays(-1), null, Ct, target);
        await PublishAsync(fx, held, "1.0.1", [new TestObject("role", roleCode, new { name = new { en = "Clerks" }, permissions = Locations })]);
        var widened = await _h.PostAsync(admin, $"{Packs}/{held}/upgrade", new { version = "1.0.1" }, Ct, target);
        Assert.NotEqual(HttpStatusCode.OK, widened.Status);
        Assert.Contains("errors.packs.role_in_use", widened.Body, StringComparison.Ordinal);
        Assert.Equal(1L, await Scalar<long>(target, "select count(*) from iam.role_permissions rp join iam.roles r on r.id = rp.role_id where r.code = $1", roleCode));
    }

    private async Task<T> Scalar<T>(string code, string sql, params object[] values)
    {
        await using var c = await _h.OwnerAsync(code, Ct);
        return await AccessHarness.ScalarAsync<T>(c, sql, Ct, values);
    }
}
