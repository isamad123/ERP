using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Metadata;

/// <summary>Basic custom objects (FR-KRN-MET-10, R-1704): define, record, number, validate, narrow to roles and companies, and log.</summary>
[Collection(TenancyGroup.Name)]
public sealed class CustomObjectTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "cob");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static object Field(string key, string type, bool required = false, object? settings = null, string? reference = null, string[]? options = null) =>
        new { key, type, label = new { en = key }, required, settings, reference, options = options?.Select(o => new { code = o, label = new { en = o } }) };

    private Task<Answer> DefineAsync(Guid user, string code, object[] fields, string[]? readRoles = null, string[]? writeRoles = null) =>
        _h.PostAsync(user, "/api/cfg/custom-objects", new { code, name = new { en = code }, fields, readRoles, writeRoles }, Ct);

    [Fact]
    public async Task FR_KRN_MET_10_records_are_checked_numbered_per_company_and_logged_and_a_reference_stays_in_its_company()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var company = await _h.DefaultCompanyAsync(Ct);
        var other = await _h.CompanyAsync(Ct);
        var made = await DefineAsync(admin, "vehicle", [Field("plate", "text", required: true, settings: new { maxLength = 8 }), Field("seats", "number", settings: new { min = 1, max = 60 }), Field("fuel", "choice", options: ["petrol", "diesel"])]);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await DefineAsync(admin, "vehicle", [Field("plate", "text")])).Status);
        var trip = await DefineAsync(admin, "trip", [Field("vehicle", "reference", required: true, reference: "vehicle")]);
        Assert.True(trip.Status == HttpStatusCode.Created, trip.Body);

        var first = await _h.PostAsync(admin, "/api/custom/vehicle", new { companyId = company, values = new { plate = "ABC-123", seats = 4, fuel = "petrol" } }, Ct);
        Assert.True(first.Status == HttpStatusCode.Created, first.Body);
        Assert.Equal("00001", first.Text("number"));
        var id = first.Json.GetProperty("id").GetGuid();
        var second = await _h.PostAsync(admin, "/api/custom/vehicle", new { companyId = company, values = new { plate = "XYZ-9" } }, Ct);
        Assert.Equal("00002", second.Text("number"));

        async Task<string> RefusedAsync(object values) => (await _h.PostAsync(admin, "/api/custom/vehicle", new { companyId = company, values }, Ct)).Body;
        Assert.Contains("errors.metadata.object_value_required", await RefusedAsync(new { seats = 4 }), StringComparison.Ordinal);
        Assert.Contains("errors.custom.", await RefusedAsync(new { plate = "TOOLONGPLATE" }), StringComparison.Ordinal);
        Assert.Contains("errors.custom.", await RefusedAsync(new { plate = "A", fuel = "coal" }), StringComparison.Ordinal);
        Assert.Contains("errors.metadata.object_value_invalid", await RefusedAsync(new { plate = "A", colour = "red" }), StringComparison.Ordinal);

        var here = await _h.PostAsync(admin, "/api/custom/trip", new { companyId = company, values = new { vehicle = id } }, Ct);
        Assert.True(here.Status == HttpStatusCode.Created, here.Body);
        var elsewhere = await _h.PostAsync(admin, "/api/custom/trip", new { companyId = other, values = new { vehicle = id } }, Ct);
        Assert.Contains("errors.metadata.object_value_invalid", elsewhere.Body, StringComparison.Ordinal);

        var changed = await _h.PutAsync(admin, $"/api/custom/vehicle/{id}", new { values = new { plate = "ABC-124" }, rowVersion = 1 }, Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(admin, $"/api/custom/vehicle/{id}", new { values = new { plate = "ABC-125" }, rowVersion = 1 }, Ct)).Status);
        // The trip still points at the vehicle, so the trip goes first (review S1.74 part c1 L4).
        Assert.Equal(HttpStatusCode.NoContent, (await _h.DeleteAsync(admin, $"/api/custom/trip/{here.Json.GetProperty("id").GetGuid()}?rowVersion=1", Ct)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await _h.DeleteAsync(admin, $"/api/custom/vehicle/{id}?rowVersion=2", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(admin, $"/api/custom/vehicle/{id}", Ct)).Status);
        var page = await _h.GetAsync(admin, $"/api/custom/vehicle?companyId={company}", Ct);
        Assert.Equal(1, page.Json.GetProperty("total").GetInt32());
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'cfg.custom_records' and entity_id = $1", Ct, id) >= 3);

        // A field that records already hold cannot be taken away or retyped.
        var retyped = await _h.PutAsync(admin, "/api/cfg/custom-objects/vehicle", new { name = new { en = "Vehicle" }, fields = new[] { Field("plate", "number") }, rowVersion = 1 }, Ct);
        Assert.Contains("errors.metadata.object_invalid", retyped.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_KRN_MET_10_an_objects_roles_narrow_who_reads_and_writes_its_records()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var plain = await _h.UserAsync(Ct, null, "business_user");
        var company = await _h.DefaultCompanyAsync(Ct);
        var made = await DefineAsync(admin, "asset_note", [Field("note", "text")], readRoles: ["tenant_admin"], writeRoles: ["tenant_admin"]);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, "/api/custom/asset_note", new { companyId = company, values = new { note = "x" } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, $"/api/custom/asset_note?companyId={company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, "/api/cfg/custom-objects", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await DefineAsync(plain, "mine", [Field("a", "text")])).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(admin, "/api/custom/asset_note", new { companyId = company, values = new { note = "x" } }, Ct)).Status);
        var bad = await DefineAsync(admin, "bad_role", [Field("a", "text")], readRoles: ["nobody_role"]);
        Assert.True(bad.Body.Contains("errors.metadata.object_invalid", StringComparison.Ordinal), bad.Status + bad.Body);
        Assert.Contains("errors.metadata.object_field_invalid", (await DefineAsync(admin, "bad_field", [Field("a", "reference", reference: "nothing")])).Body, StringComparison.Ordinal);
    }

    private static object Object(string name, object[] fields, long version, string[]? readRoles = null) => new { name = new { en = name }, fields, rowVersion = version, readRoles };

    [Fact]
    public async Task FR_KRN_MET_10_S174c_review_H1_a_record_an_objects_roles_refuse_shows_no_value_in_the_change_log_either()
    {
        const string Secret = "SECRET-VALUE-174";
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        var company = await _h.DefaultCompanyAsync(Ct);
        Assert.Equal(HttpStatusCode.Created, (await DefineAsync(admin, "secret_note", [Field("note", "text")], readRoles: ["tenant_admin"], writeRoles: ["tenant_admin"])).Status);
        var made = await _h.PostAsync(admin, "/api/custom/secret_note", new { companyId = company, values = new { note = Secret } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(auditor, $"/api/custom/secret_note/{id}", Ct)).Status);
        var history = await _h.GetAsync(auditor, $"/api/aud/history/cfg.custom_records/{id}", Ct);
        Assert.NotEqual(HttpStatusCode.OK, history.Status);
        Assert.DoesNotContain(Secret, history.Body, StringComparison.Ordinal);
        var search = await _h.GetAsync(auditor, "/api/aud/changes?entityType=cfg.custom_records", Ct);
        Assert.True(search.Status == HttpStatusCode.OK, search.Body);
        Assert.DoesNotContain(Secret, search.Body, StringComparison.Ordinal);
        Assert.Contains(id.ToString(), search.Body, StringComparison.Ordinal); // the change itself is still listed
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'cfg.custom_records' and actor_user_id = $1", Ct, auditor) >= 1);

        // Somebody the object names still reads both.
        Assert.Contains(Secret, (await _h.GetAsync(admin, $"/api/aud/history/cfg.custom_records/{id}", Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_KRN_MET_10_S174c_review_M1_a_change_that_leaves_the_role_lists_out_keeps_them()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        object[] fields = [Field("note", "text")];
        Assert.Equal(HttpStatusCode.Created, (await DefineAsync(admin, "kept", fields, readRoles: ["tenant_admin"], writeRoles: ["tenant_admin"])).Status);
        var renamed = await _h.PutAsync(admin, "/api/cfg/custom-objects/kept", Object("Renamed", fields, 1), Ct);
        Assert.True(renamed.Status == HttpStatusCode.OK, renamed.Body);
        Assert.Equal("tenant_admin", renamed.Json.GetProperty("readRoles")[0].GetString());
        Assert.Equal("tenant_admin", renamed.Json.GetProperty("writeRoles")[0].GetString());
        var opened = await _h.PutAsync(admin, "/api/cfg/custom-objects/kept", Object("Renamed", fields, 2, readRoles: []), Ct);
        Assert.Equal(0, opened.Json.GetProperty("readRoles").GetArrayLength());
    }

    [Fact]
    public async Task FR_KRN_MET_10_S174c_review_M2_field_rules_and_data_scopes_of_the_record_table_apply()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var company = await _h.DefaultCompanyAsync(Ct);
        Assert.Equal(HttpStatusCode.Created, (await DefineAsync(admin, "ruled", [Field("note", "text")])).Status);
        var id = (await _h.PostAsync(admin, "/api/custom/ruled", new { companyId = company, values = new { note = "HIDE-ME" } }, Ct)).Json.GetProperty("id").GetGuid();

        async Task<Guid> ReaderAsync(string scope, (string, string, string)[]? rules)
        {
            var role = await _h.RoleAsync(Ct, ["cfg.custom_records.read", "cfg.custom_records.write"], [("cfg.custom_records", scope)], rules);
            var user = await _h.UserAsync(Ct, null);
            await _h.AssignAsync(user, role, null, _h.Today.AddDays(-1), null, Ct);
            return user;
        }

        var hidden = await ReaderAsync("all", [("cfg.custom_records", "data", "hidden")]);
        var one = await _h.GetAsync(hidden, $"/api/custom/ruled/{id}", Ct);
        Assert.True(one.Status == HttpStatusCode.OK, one.Body);
        Assert.DoesNotContain("HIDE-ME", one.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("HIDE-ME", (await _h.GetAsync(hidden, $"/api/custom/ruled?companyId={company}", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(hidden, $"/api/custom/ruled/{id}", new { values = new { note = "x" }, rowVersion = 1 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(hidden, "/api/custom/ruled", new { companyId = company, values = new { note = "x" } }, Ct)).Status);

        var own = await ReaderAsync("own", null);
        Assert.Equal(0, (await _h.GetAsync(own, $"/api/custom/ruled?companyId={company}", Ct)).Json.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(own, $"/api/custom/ruled/{id}", Ct)).Status);
    }

    [Fact]
    public async Task FR_KRN_MET_10_S174c_review_L1_L4_bad_bodies_are_refused_and_a_referenced_record_stays()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var company = await _h.DefaultCompanyAsync(Ct);
        foreach (var fields in new[] { new object?[] { null }, [Field("a", "choice", options: ["x", "x"])], [Field("a", "choice", options: [""])] })
        {
            var refused = await _h.PostAsync(admin, "/api/cfg/custom-objects", new { code = "broken", name = new { en = "Broken" }, fields }, Ct);
            Assert.True(refused.Status == HttpStatusCode.BadRequest, refused.Status + refused.Body);
        }

        Assert.Equal(HttpStatusCode.Created, (await DefineAsync(admin, "part", [Field("a", "text")])).Status);
        Assert.Equal(HttpStatusCode.Created, (await DefineAsync(admin, "kit", [Field("part", "reference", reference: "part")])).Status);
        var part = (await _h.PostAsync(admin, "/api/custom/part", new { companyId = company, values = new { a = "1" } }, Ct)).Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(admin, "/api/custom/kit", new { companyId = company, values = new { part } }, Ct)).Status);
        var refusedDelete = await _h.DeleteAsync(admin, $"/api/custom/part/{part}?rowVersion=1", Ct);
        Assert.Contains("errors.metadata.object_record_referenced", refusedDelete.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(admin, $"/api/custom/part/{part}", Ct)).Status);
    }
}
