using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Texts;

/// <summary>Master data translation (slice S1.74c, FR-KRN-LOC-05, R-1709): missing counts, one change, and the sheet out and back.</summary>
[Collection(TenancyGroup.Name)]
public sealed class TranslationTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static void Expect(HttpStatusCode expected, Erp.IntegrationTests.Identity.Answer answer) =>
        Assert.True(answer.Status == expected, $"expected {expected}, got {answer.Status}: {answer.Body}");

    private async Task<Guid> BranchCompanyUnitTypeAsync(string name)
    {
        var id = Guid.CreateVersion7();
        await using var owner = await _h.OwnerAsync(null, Ct);
        await AccessHarness.ExecAsync(owner, """
            insert into org.org_unit_types (id, code, name_i18n, is_active, created_at, created_by, updated_at, updated_by)
            select $1, $2, jsonb_build_object('en', $3::text), true, now(), created_by, now(), created_by from org.companies limit 1
            """, Ct, id, "tr_" + id.ToString("N")[^10..], name);
        return id;
    }

    private async Task<HttpResponseMessage> ImportAsync(Guid user, string csv, bool dryRun = false)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(csv));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, "file", "translations.csv");
        return await client.PostAsync(new Uri("/api/cfg/translations/import" + (dryRun ? "?dryRun=true" : string.Empty), UriKind.Relative), form, Ct);
    }

    [Fact]
    public async Task FR_KRN_LOC_05_S174c_a_name_is_translated_in_one_place_exported_and_imported_and_audited()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var first = await BranchCompanyUnitTypeAsync("Alpha type");
        var second = await BranchCompanyUnitTypeAsync("=Beta type");

        var tables = (await _h.GetAsync(admin, "/api/cfg/translations/tables", Ct)).Json.EnumerateArray().ToDictionary(t => t.GetProperty("code").GetString()!);
        Assert.True(tables["org.org_unit_types"].GetProperty("missing").GetProperty("ur").GetInt32() >= 2);
        Assert.True(tables.ContainsKey("hrm.grades"));
        Assert.DoesNotContain("hrm.policies", tables.Keys);

        async Task<JsonElement> RowAsync(Guid id) => (await _h.GetAsync(admin, "/api/cfg/translations/rows?table=org.org_unit_types&limit=200", Ct)).Json
            .GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == id);
        var version = (await RowAsync(first)).GetProperty("rowVersion").GetInt64();
        var path = $"/api/cfg/translations/rows/{first}?table=org.org_unit_types";
        Expect(HttpStatusCode.OK, await _h.PutAsync(admin, path, new { values = new { ur = "الفا" }, rowVersion = version }, Ct));
        Expect(HttpStatusCode.Conflict, await _h.PutAsync(admin, path, new { values = new { ur = "دوسرا" }, rowVersion = version }, Ct));
        Assert.Equal(("الفا", "Alpha type"), ((await RowAsync(first)).GetProperty("values").GetProperty("ur").GetString(), (await RowAsync(first)).GetProperty("values").GetProperty("en").GetString()));
        Assert.Contains("errors.translation.language_unknown", (await _h.PutAsync(admin, path, new { values = new { en = "Changed" }, rowVersion = version + 1 }, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.translation.too_long", (await _h.PutAsync(admin, path, new { values = new { ur = new string('x', 201) }, rowVersion = version + 1 }, Ct)).Body, StringComparison.Ordinal);
        Expect(HttpStatusCode.NotFound, await _h.PutAsync(admin, $"/api/cfg/translations/rows/{first}?table=hrm.policies", new { values = new { ur = "x" }, rowVersion = 1 }, Ct));

        var sheet = await _h.GetAsync(admin, "/api/cfg/translations/export?table=org.org_unit_types&format=csv", Ct);
        Expect(HttpStatusCode.OK, sheet);
        Assert.Contains("table,id,english,ur", sheet.Body, StringComparison.Ordinal);
        Assert.Contains($"{first},Alpha type,الفا", sheet.Body, StringComparison.Ordinal);
        Assert.Contains($"{second},'=Beta type", sheet.Body, StringComparison.Ordinal);

        // A dry run and a bad row change nothing; a good file changes only what differs, and an empty cell leaves a name alone.
        var good = $"table,id,english,ur\norg.org_unit_types,{second},ignored,بیٹا\norg.org_unit_types,{first},ignored,\n";
        using (var dry = await ImportAsync(admin, good, dryRun: true))
        {
            Assert.Equal(1, JsonDocument.Parse(await dry.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("changed").GetInt32());
        }

        using (var bad = await ImportAsync(admin, good + $"org.org_unit_types,{Guid.CreateVersion7()},x,y\n"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Equal(4, JsonDocument.Parse(await bad.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("problems")[0].GetProperty("row").GetInt32());
        }

        await using var owner = await _h.OwnerAsync(null, Ct);
        Task<string> Urdu(Guid id) => AccessHarness.ScalarAsync<string>(owner, "select coalesce(name_i18n->>'ur', '') from org.org_unit_types where id = $1", Ct, id);
        Assert.Equal(string.Empty, await Urdu(second));
        using (var applied = await ImportAsync(admin, good))
        {
            Assert.True(applied.StatusCode == HttpStatusCode.OK, await applied.Content.ReadAsStringAsync(Ct));
        }

        Assert.Equal(("بیٹا", "الفا"), (await Urdu(second), await Urdu(first)));
        Assert.True(await AccessHarness.ScalarAsync<long>(owner, "select count(*) from aud.change_log where entity_type = 'org.org_unit_types' and entity_id = $1", Ct, second) >= 1);

        var clerk = await _h.UserAsync(Ct, null, "business_user");
        Expect(HttpStatusCode.Forbidden, await _h.GetAsync(clerk, "/api/cfg/translations/tables", Ct));
        Expect(HttpStatusCode.Forbidden, await _h.PutAsync(clerk, path, new { values = new { ur = "x" }, rowVersion = 1 }, Ct));
        using var denied = await ImportAsync(clerk, good);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }
}
