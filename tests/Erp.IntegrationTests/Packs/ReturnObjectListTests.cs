using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Packs;
using static Erp.IntegrationTests.Packs.PackTestSupport;

namespace Erp.IntegrationTests.Packs;

/// <summary>
/// The read-only list of loaded return and tax-certificate template objects (R-582, ruling R-581; FR-HRM-CPL-02, FR-HRM-CPL-04, GHR-08, R-550, R-560): per company and version, with status, pack of origin and the
/// pack object's validation record; nothing can be written through it; another customer's objects are never shown. TEST ONLY layouts and validation records: no statutory content (AS-4, R-002).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ReturnObjectListTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string List = "/api/hrm/compliance/template-objects";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await KeyAsync(fx);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static object Return(string en) => new
    {
        name = new { en, ur = "گوشوارہ" }, kind = "return", authority = "Test authority", fileType = "csv",
        layout = new { documentTemplate = "test_layout" }, fieldSources = new { source = "run_results" },
    };

    private static object Certificate(string en) => new
    {
        name = new { en, ur = "سرٹیفکیٹ" }, kind = "certificate", fileType = "pdf",
        layout = new { documentTemplate = "test_certificate" }, fieldSources = new { source = "tax_year_totals" },
    };

    private async Task<(string Customer, Guid Admin, Guid Hr)> CustomerWithPackAsync(string id, string validatedKey, string otherKey)
    {
        var folder = Source(fx, id, "1.0.0", [new TestObject("statutory_return_template", validatedKey, Return("Validated return")), new TestObject("statutory_return_template", otherKey, Certificate("Unvalidated certificate"))]);
        var file = Directory.GetFiles(Path.Combine(folder, "objects"), "*.json", SearchOption.AllDirectories).Single(f => JsonNode.Parse(File.ReadAllText(f))!["key"]!.GetValue<string>() == validatedKey);
        var json = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        json["validation"] = new JsonObject { ["reviewer"] = "TEST reviewer", ["qualification"] = "TEST qualification", ["date"] = "2026-12-01", ["source"] = "TEST source" };
        File.WriteAllText(file, json.ToJsonString());
        await PackCatalog.PublishAsync(fx.Options.ConnectionString, fx.Admin, await SignedAsync(fx, folder), fx.Clock, CancellationToken.None);
        var code = await _h.ProvisionAsync("ro" + Guid.NewGuid().ToString("N")[..4], Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin", "hr_admin"); // installs packs and may read the templates
        var installed = await _h.PostAsync(admin, "/api/cfg/packs/install", new { packId = id }, Ct, code);
        Assert.True(installed.Status == HttpStatusCode.OK, installed.Body);
        return (code, admin, await _h.UserAsync(Ct, code, "hr_admin"));
    }

    [Fact]
    public async Task R582_FR_HRM_CPL_04_GHR_08_lists_loaded_return_and_certificate_objects_with_status_pack_and_validation_record()
    {
        var id = NewId();
        var (validated, other) = ("V_" + Code(id)[..6].ToUpperInvariant(), "C_" + Code(id)[..6].ToUpperInvariant());
        var (customer, admin, _) = await CustomerWithPackAsync(id, validated, other);

        var answer = await _h.GetAsync(admin, List, Ct, customer);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        Assert.True(answer.Json.GetProperty("packsReadable").GetBoolean());
        var items = answer.Json.GetProperty("items").EnumerateArray().ToList();
        var mine = items.Where(i => i.GetProperty("code").GetString() == validated).ToList();
        Assert.NotEmpty(mine);
        Assert.All(mine, i =>
        {
            Assert.Equal("return", i.GetProperty("kind").GetString());
            Assert.Equal("pack", i.GetProperty("source").GetString());
            Assert.Equal("active", i.GetProperty("status").GetString());
            Assert.Equal(1, i.GetProperty("versionNo").GetInt32());
            Assert.Equal(id, i.GetProperty("pack").GetProperty("packId").GetString());
            Assert.Equal("1.0.0", i.GetProperty("pack").GetProperty("packVersion").GetString());
            Assert.Equal("TEST reviewer", i.GetProperty("pack").GetProperty("validation").GetProperty("reviewer").GetString());
            Assert.Equal("test_layout", i.GetProperty("documentLayout").GetProperty("code").GetString());
            Assert.Equal(0, i.GetProperty("documentLayout").GetProperty("activeLanguages").GetArrayLength()); // the test layout has no document template: shown as missing, never as ready
        });
        var certificates = items.Where(i => i.GetProperty("code").GetString() == other).ToList();
        Assert.NotEmpty(certificates);
        Assert.All(certificates, i =>
        {
            Assert.Equal("certificate", i.GetProperty("kind").GetString());
            Assert.Equal(JsonValueKind.Null, i.GetProperty("pack").GetProperty("validation").ValueKind); // unvalidated content is plainly shown as such
        });
        Assert.DoesNotContain(items, i => i.GetProperty("kind").GetString() == "register");
    }

    [Fact]
    public async Task R582_FR_HRM_CPL_04_a_reader_without_pack_rights_gets_the_templates_without_origin_and_a_person_without_the_template_right_is_refused()
    {
        var id = NewId();
        var (validated, other) = ("V_" + Code(id)[..6].ToUpperInvariant(), "C_" + Code(id)[..6].ToUpperInvariant());
        var (customer, _, hr) = await CustomerWithPackAsync(id, validated, other);

        var hrAnswer = await _h.GetAsync(hr, List, Ct, customer);
        Assert.True(hrAnswer.Status == HttpStatusCode.OK, hrAnswer.Body);
        if (!hrAnswer.Json.GetProperty("packsReadable").GetBoolean())
        {
            Assert.All(hrAnswer.Json.GetProperty("items").EnumerateArray(), i => Assert.Equal(JsonValueKind.Null, i.GetProperty("pack").ValueKind));
        }

        var nobody = await _h.UserAsync(Ct, customer, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, List, Ct, customer)).Status);
    }

    [Fact]
    public async Task R582_FR_HRM_CPL_04_tenant_isolation_another_customers_objects_are_never_listed_and_the_list_takes_no_writes()
    {
        var idA = NewId();
        var (va, ca) = ("V_" + Code(idA)[..6].ToUpperInvariant(), "C_" + Code(idA)[..6].ToUpperInvariant());
        var (customerA, adminA, _) = await CustomerWithPackAsync(idA, va, ca);
        var idB = NewId();
        var (vb, cb) = ("V_" + Code(idB)[..6].ToUpperInvariant(), "C_" + Code(idB)[..6].ToUpperInvariant());
        var (customerB, adminB, _) = await CustomerWithPackAsync(idB, vb, cb);

        var a = (await _h.GetAsync(adminA, List, Ct, customerA)).Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()).ToList();
        var b = (await _h.GetAsync(adminB, List, Ct, customerB)).Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()).ToList();
        Assert.Contains(va, a);
        Assert.DoesNotContain(vb, a);
        Assert.Contains(vb, b);
        Assert.DoesNotContain(va, b);

        var write = await _h.PostAsync(adminA, List, new { }, Ct, customerA);
        Assert.True(write.Status is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound, write.Body);
    }
}
