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
}
