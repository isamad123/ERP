using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Settings;

/// <summary>Settings beside each other and settings as a file (slice S1.74d2; FR-ADM-SET-05, FR-ADM-SET-09; R-2083, R-2190): it shows what differs, says what cannot be copied, refuses a damaged file and writes nothing itself.</summary>
[Collection(TenancyGroup.Name)]
public sealed class SettingsFileTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Api = "/api/cfg/settings";
    private static readonly string[] Weekend = ["friday", "sunday"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FR_ADM_SET_09_a_settings_file_is_compared_before_anything_is_written_and_a_changed_file_is_refused()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var file = (await _h.GetAsync(admin, Api + "/file", Ct)).Json;
        Assert.Equal("erp.settings/1", file.GetProperty("format").GetString());
        var keys = file.GetProperty("settings").EnumerateArray().Select(s => s.GetProperty("key").GetString()!).ToList();
        Assert.Contains("iam.session.idle_minutes", keys);
        Assert.DoesNotContain(keys, k => k is "cfg.map.tile_url" or "ntf.email.reply_to" or "ntf.email.sender_name" or "hrm.idcard.verify_base_url" or "cfg.branding.logo_file_id" or "cfg.licence.online_activation" or "hrm.trail.legal_review_by");

        // The same environment: nothing differs, though the file was written again with other spaces.
        Assert.Empty((await CompareAsync(admin, new { file = JsonNode.Parse(JsonNode.Parse(file.GetRawText())!.ToJsonString(new JsonSerializerOptions { WriteIndented = true })) })).EnumerateArray());

        var edited = JsonNode.Parse(file.GetRawText())!;
        var idle = edited["settings"]!.AsArray().Single(s => (string)s!["key"]! == "iam.session.idle_minutes")!;
        idle["value"] = 7;
        var refused = await _h.PostAsync(admin, Api + "/compare", new { file = edited }, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, "errors.settings.file_changed"), (refused.Status, refused.Text("title")));
        // Review M4: a program that reads the numbers and writes them again (7.50 as 7.5) has not changed the file. Review L2: half a character is no file of ours, and no fault of the server.
        const string Hours = "hrm.leave.hours_per_day";
        var set = await _h.PutAsync(admin, $"{Api}/{Hours}", """{"layer":"tenant","value":7.50,"reason":"as an API client writes it"}""", Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        try
        {
            var text = (await _h.GetAsync(admin, Api + "/file", Ct)).Body;
            Assert.Contains("7.50", text, StringComparison.Ordinal);
            Assert.Empty((await CompareAsync(admin, "{\"file\":" + text + "}")).EnumerateArray());
            Assert.Empty((await CompareAsync(admin, "{\"file\":" + text.Replace("7.50", "7.5", StringComparison.Ordinal) + "}")).EnumerateArray());
            var other = "{\"file\":" + text.Replace("7.50", "7.6", StringComparison.Ordinal) + "}";
            Assert.Equal("errors.settings.file_changed", (await _h.PostAsync(admin, Api + "/compare", other, Ct)).Text("title"));
        }
        finally
        {
            await _h.PostAsync(admin, $"{Api}/{Hours}/reset", new { layer = "tenant", reason = "back" }, Ct);
        }

        foreach (var broken in new[] { """{"key":"a.b","value":"\ud800"}""", """{"key":"a.b","value":{"\ud800":1}}""", """{"key":"\ud800","value":1}""" })
        {
            var half = "{\"file\":{\"format\":\"erp.settings/1\",\"madeAt\":\"2026-01-01T00:00:00Z\",\"environment\":\"uat\",\"checksum\":\"x\",\"settings\":[" + broken + "]}}";
            Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(admin, Api + "/compare", half, Ct)).Status);
        }

        edited["format"] = "erp.settings/2";
        Assert.Equal("errors.settings.file_invalid", (await _h.PostAsync(admin, Api + "/compare", new { file = edited }, Ct)).Text("title"));

        // A file of an environment that differs: here the value was changed after the file was made.
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, Api + "/iam.session.idle_minutes", new { layer = "tenant", value = 12, reason = "shorter" }, Ct)).Status);
        try
        {
            var row = Assert.Single((await CompareAsync(admin, new { file })).EnumerateArray());
            Assert.Equal(("iam.session.idle_minutes", 12, true), (row.GetProperty("key").GetString(), row.GetProperty("value").GetInt32(), row.GetProperty("canCopy").GetBoolean()));
            Assert.Equal(12, await _h.ScalarAsync<int>("select value::text::int from cfg.setting_values where setting_key = 'iam.session.idle_minutes' and layer = 'tenant'", Ct)); // compared, not written

            // Not one company's value: said, not offered.
            var forCompany = Assert.Single((await CompareAsync(admin, new { companyId = await _h.CompanyAsync(Ct), file })).EnumerateArray());
            Assert.Equal((false, "layer"), (forCompany.GetProperty("canCopy").GetBoolean(), forCompany.GetProperty("blocked").GetString()));
        }
        finally
        {
            // Set-up put back by SQL: through the page the longer time waits for a second administrator (X2, R-3343), and the 12 minutes would stay for the next case (R-3776).
            await _h.ExecAsync("delete from cfg.setting_values where setting_key = 'iam.session.idle_minutes' and layer = 'tenant'", CancellationToken.None);
            Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from cfg.setting_values where setting_key = 'iam.session.idle_minutes' and layer = 'tenant'", CancellationToken.None));
        }
    }

    [Fact]
    public async Task FR_ADM_SET_05_two_companies_are_compared_and_only_by_a_person_who_may_read_both()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var (one, two) = (await _h.CompanyAsync(Ct), await _h.CompanyAsync(Ct));
        const string Key = "org.weekly_off_days";
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, $"{Api}/{Key}", new { layer = "company", scopeId = two, value = Weekend, reason = "their weekend" }, Ct)).Status);
        var row = Assert.Single((await CompareAsync(admin, new { companyId = one, otherCompanyId = two })).EnumerateArray());
        Assert.Equal((Key, true, 2), (row.GetProperty("key").GetString(), row.GetProperty("canCopy").GetBoolean(), row.GetProperty("other").GetArrayLength()));

        foreach (var bad in new object[] { new { companyId = one }, new { companyId = one, otherCompanyId = one } })
        {
            Assert.Equal("errors.settings.compare_invalid", (await _h.PostAsync(admin, Api + "/compare", bad, Ct)).Text("title"));
        }

        var single = await _h.UserAsync(Ct);
        await _h.AssignAsync(single, await _h.RoleIdAsync("company_admin", Ct), one, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(single, Api + "/compare", new { companyId = one, otherCompanyId = two }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(single, $"{Api}/file?companyId={two}", Ct)).Status);
        var nobody = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, Api + "/file", Ct)).Status);
    }

    private async Task<JsonElement> CompareAsync(Guid user, object body)
    {
        var answer = await _h.PostAsync(user, Api + "/compare", body, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json;
    }
}
