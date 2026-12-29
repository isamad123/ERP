using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents.Templates;
using Erp.Kernel.Infrastructure.Metadata;

namespace Erp.IntegrationTests.Letters;

/// <summary>
/// Shipped texts reach existing customers (G9, CR-235, R-3308; FR-HRM-DOC-04, FR-KRN-DOC-05): what <c>migrate</c> does with a template and a choice-list entry nobody changed, and with one the customer changed. A customer of its own,
/// brought back to an earlier text by SQL as the release before wrote it.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-DOC-04")]
[Trait("Requirement", "FR-KRN-DOC-05")]
public sealed class ShippedTextsTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Earlier = "<p>{{ employee.full_name }}</p>";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Access = Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access");

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "shp");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Erp.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("repository root not found");
    }

    private async Task<ShippedSetupResult> TextsAsync()
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        return await TemplateSeedSetup.EnsureAsync(c, null, [Access], _h.Clock.UtcNow, Ct);
    }

    private async Task<ShippedSetupResult> ChoicesAsync()
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        return await OptionListSetup.EnsureAsync(c, null, [Access], _h.Clock.UtcNow, Ct);
    }

    private Task<string> VersionsAsync(string code) => _h.ScalarAsync<string>("""
        select string_agg(v.version || ' ' || v.status || case when v.id = t.active_version_id then '*' else '' end, ', ' order by v.version)
        from doc.templates t join doc.template_versions v on v.template_id = t.id where t.code = $1 and t.language = 'en' and t.company_id is null
        """, Ct, code);

    private Task OlderAsync(string code) => _h.ExecAsync("""
        update doc.template_versions v set body = $2 from doc.templates t where v.id = t.active_version_id and t.code = $1 and t.language = 'en' and t.company_id is null
        """, Ct, code, Earlier);

    private Task<string> BodyAsync(string code) => _h.ScalarAsync<string>("""
        select v.body from doc.templates t join doc.template_versions v on v.id = t.active_version_id where t.code = $1 and t.language = 'en' and t.company_id is null
        """, Ct, code);

    [Fact]
    public async Task G9_FR_HRM_DOC_04_R3308_migrate_gives_an_untouched_letter_its_new_text_as_the_next_version_and_leaves_a_changed_one_alone()
    {
        Assert.Equal((0, 0), (await TextsAsync()) is var first ? (first.Created, first.Updated) : default); // nothing to do in a new customer
        await OlderAsync("letter_warning");
        var updated = await TextsAsync();
        Assert.Equal((0, 1, 0), (updated.Created, updated.Updated, updated.Kept.Count));
        Assert.Contains("letter.text", await BodyAsync("letter_warning"), StringComparison.Ordinal);
        Assert.Equal("1 retired, 2 active*", await VersionsAsync("letter_warning")); // a document made from version 1 still names its text
        Assert.Equal(0, (await TextsAsync()).Updated);

        // The customer's own version, a draft of theirs, and a letter they retired: never touched. The changed one is named with what it does not print.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        async Task<Guid> IdAsync(string code) => await _h.ScalarAsync<Guid>("select id from doc.templates where code = $1 and language = 'en' and company_id is null", Ct, code);
        async Task<System.Text.Json.JsonElement> OwnAsync(string code)
        {
            var made = await _h.PostAsync(admin, $"/api/doc/templates/{await IdAsync(code)}/versions", new { body = Earlier }, Ct);
            Assert.True((int)made.Status is >= 200 and < 300, made.Body);
            return made.Json;
        }

        await OlderAsync("letter_offer");
        var version = await OwnAsync("letter_offer");
        var activated = await _h.PostAsync(admin, $"/api/doc/templates/versions/{version.GetProperty("id").GetGuid()}/activate", new { rowVersion = version.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True((int)activated.Status is >= 200 and < 300, activated.Body);
        await OlderAsync("letter_noc");
        await OwnAsync("letter_noc");
        await OlderAsync("letter_transfer");
        var retired = await _h.PostAsync(admin, $"/api/doc/templates/{await IdAsync("letter_transfer")}/retire", new { rowVersion = await _h.ScalarAsync<long>("select row_version from doc.templates where id = $1", Ct, await IdAsync("letter_transfer")) }, Ct);
        Assert.True((int)retired.Status is >= 200 and < 300, retired.Body);

        var kept = await TextsAsync();
        Assert.Equal(0, kept.Updated);
        Assert.Equal(Earlier, await BodyAsync("letter_offer"));
        Assert.Equal(Earlier, await BodyAsync("letter_noc"));
        Assert.Equal(["letter_noc (en)", "letter_offer (en)"], kept.Kept.Select(k => k.Split(':')[0]).Order(StringComparer.Ordinal));
        Assert.Contains("salary.gross", kept.Kept.Single(k => k.StartsWith("letter_offer", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    private Task<string> AttributesAsync(string code) => _h.ScalarAsync<string>("""
        select i.attributes::text from cfg.option_list_items i join cfg.option_lists l on l.id = i.list_id where l.code = 'hrm.letter_types' and i.code = $1
        """, Ct, code);

    private Task OlderTypeAsync(string code, Guid writer) => _h.ExecAsync("""
        update cfg.option_list_items i set attributes = attributes - 'salary' - 'needsText', updated_by = $2 from cfg.option_lists l where l.id = i.list_id and l.code = 'hrm.letter_types' and i.code = $1
        """, Ct, code, writer);

    [Fact]
    public async Task G9_FR_HRM_DOC_04_R3308_migrate_adds_what_an_untouched_letter_type_lacks_and_names_a_changed_one()
    {
        Assert.Equal(0, (await ChoicesAsync()) is var first ? first.Updated + first.Created : -1);
        var system = BaselineSeed.SystemUserId;
        await OlderTypeAsync("salary_certificate", system);
        var updated = await ChoicesAsync();
        Assert.Equal((0, 1, 0), (updated.Created, updated.Updated, updated.Kept.Count));
        Assert.Equal("required", JsonNode.Parse(await AttributesAsync("salary_certificate"))!["salary"]!.GetValue<string>());

        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        await OlderTypeAsync("salary_certificate", hr);
        var kept = await ChoicesAsync();
        Assert.Equal((0, "hrm.letter_types salary_certificate: salary"), (kept.Updated, Assert.Single(kept.Kept)));
        Assert.Null(JsonNode.Parse(await AttributesAsync("salary_certificate"))!["salary"]);

        // Once somebody says it on the page of letter types, "none" is an answer as well: nothing is named or added any more.
        var version = (await _h.GetAsync(hr, "/api/hrm/letter-types", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "salary_certificate").GetProperty("rowVersion").GetInt64();
        Assert.Equal(System.Net.HttpStatusCode.OK, (await _h.PutAsync(hr, "/api/hrm/letter-types/salary_certificate", new { salary = "none", rowVersion = version }, Ct)).Status);
        var said = await ChoicesAsync();
        Assert.Equal((0, 0), (said.Updated, said.Kept.Count));
        Assert.Equal("none", JsonNode.Parse(await AttributesAsync("salary_certificate"))!["salary"]!.GetValue<string>());
    }
}
