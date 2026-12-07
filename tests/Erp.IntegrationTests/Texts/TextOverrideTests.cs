using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Infrastructure;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;

namespace Erp.IntegrationTests.Texts;

/// <summary>
/// Per-customer text overrides (slice S1.19c, CR-127, ruling R-550; FR-KRN-LOC-07, FR-ADM-LOC-01) through the real API pipeline, the real access
/// engine, the real kernel services and a real PostgreSQL: an override applies and is served, a reset restores the shipped text, a lost placeholder
/// is refused naming the key and the difference, a release keeps overrides, one customer's wording is never another's, only holders of the
/// permission change it, every change is audited, the counts reflect it, a change waits for a second person when the setting says so, and the
/// sheet round trip changes only the changed texts. Each test has a customer of its own.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TextOverrideTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Texts = "/api/cfg/texts";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(string Code, Guid Admin)> CustomerAsync(string prefix)
    {
        var code = await _h.ProvisionAsync(prefix + Guid.NewGuid().ToString("N")[..4], Ct);
        return (code, await _h.UserAsync(Ct, code, "tenant_admin"));
    }

    private async Task<long> CountAsync(string code, string sql, params object[] values)
    {
        await using var c = await _h.OwnerAsync(code, Ct);
        return await AccessHarness.ScalarAsync<long>(c, sql, Ct, values);
    }

    private static object Write(string key, string? en, string? ur, string catalogue = "web", string? reviewedOn = null) =>
        new { catalogue, key, texts = new Dictionary<string, string?> { ["en"] = en, ["ur"] = ur }, reviewedOn };

    private async Task<JsonElement> ServedAsync(Guid user, string code, string language = "en")
    {
        var served = await _h.GetAsync(user, "/api/kernel/texts?language=" + language, Ct, code);
        Assert.True(served.Status == HttpStatusCode.OK, served.Body);
        return served.Json;
    }

    private async Task EnableApprovalAsync(string code, Guid admin)
    {
        var second = await _h.UserAsync(Ct, code, "tenant_admin");
        var on = await _h.PutAsync(admin, "/api/cfg/settings/cfg.texts.requires_approval", new { layer = "tenant", value = true, reason = "four eyes" }, Ct, code);
        Assert.True(on.Status == HttpStatusCode.Accepted, on.Body); // changing the setting itself waits for a second person
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{on.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct, code)).Status);
    }

    // ------------------------------------------------------------------ Build items 9 and 11

    [Fact]
    public async Task FR_KRN_LOC_07_an_override_applies_to_the_served_texts_and_a_reset_returns_the_shipped_text()
    {
        var (code, admin) = await CustomerAsync("t");
        var before = await _h.GetAsync(admin, Texts + "?search=" + TextTestFiles.Plain, Ct, code);
        Assert.Equal(HttpStatusCode.OK, before.Status);
        var entry = before.Json.GetProperty("items")[0];
        Assert.Equal("Home", entry.GetProperty("en").GetProperty("shipped").GetString());
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("en").GetProperty("override").ValueKind);
        Assert.Empty((await ServedAsync(admin, code)).GetProperty("web").EnumerateObject());

        var saved = await _h.PutAsync(admin, Texts, Write(TextTestFiles.Plain, "Start", "آغاز", reviewedOn: "2026-12-07"), Ct, code);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        var en = await ServedAsync(admin, code);
        var ur = await ServedAsync(admin, code, "ur");
        Assert.Equal("Start", en.GetProperty("web").GetProperty(TextTestFiles.Plain).GetString());
        Assert.Equal("آغاز", ur.GetProperty("web").GetProperty(TextTestFiles.Plain).GetString());
        var after = (await _h.GetAsync(admin, Texts + "?overriddenOnly=true", Ct, code)).Json.GetProperty("items");
        Assert.Equal(1, after.GetArrayLength());
        Assert.Equal("2026-12-07", after[0].GetProperty("ur").GetProperty("reviewedOn").GetString());
        Assert.Equal("Home", after[0].GetProperty("en").GetProperty("shipped").GetString()); // the shipped text stays beside it

        var reset = await _h.PostAsync(admin, Texts + "/reset", new { catalogue = "web", key = TextTestFiles.Plain }, Ct, code);
        Assert.True(reset.Status == HttpStatusCode.OK, reset.Body);
        Assert.Empty((await ServedAsync(admin, code)).GetProperty("web").EnumerateObject());
        Assert.Equal(0, await CountAsync(code, "select count(*) from cfg.text_overrides"));
    }

    [Fact]
    public async Task FR_KRN_LOC_07_a_server_text_is_served_and_a_label_joins_the_label_overrides()
    {
        var (code, admin) = await CustomerAsync("t");
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.ServerTitle, "Trouble {code}", null, "server"), Ct, code)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.LabelName, "Full name", null, "label"), Ct, code)).Status);
        Assert.Equal("Trouble {code}", (await ServedAsync(admin, code)).GetProperty("server").GetProperty(TextTestFiles.ServerTitle).GetString());
        var labels = await _h.GetAsync(admin, "/api/kernel/labels", Ct, code);
        Assert.Equal("Full name", labels.Json.GetProperty("en").GetProperty(TextTestFiles.LabelName).GetString());
    }

    [Fact]
    public async Task FR_KRN_LOC_07_a_text_equal_to_the_shipped_one_is_no_override()
    {
        var (code, admin) = await CustomerAsync("t");
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.Plain, "Home", null), Ct, code)).Status);
        Assert.Equal(0, await CountAsync(code, "select count(*) from cfg.text_overrides"));
    }

    // ------------------------------------------------------------------ Build item 10

    [Theory]
    [InlineData("test.greet", "Hello", "The text is missing {name}")]
    [InlineData("test.greet", "Hello {who}", "The text has {who} which the shipped text does not")]
    [InlineData("test.count", "{count} tasks", "{count} is plural in the shipped text and simple in the new text")]
    [InlineData("test.mode", "{kind, select, a {A} other {C}}", "{kind} select branches differ")]
    [InlineData("test.greet", "Hello {name", "The text is not valid ICU")]
    public async Task FR_KRN_LOC_07_a_text_that_loses_a_placeholder_plural_or_select_form_is_refused_naming_the_key_and_the_difference(string key, string text, string difference)
    {
        var (code, admin) = await CustomerAsync("t");
        var refused = await _h.PutAsync(admin, Texts, Write(key, text, null), Ct, code);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal("errors.texts.placeholder_mismatch", refused.Json.GetProperty("title").GetString());
        Assert.Equal(key, refused.Json.GetProperty("key").GetString());
        Assert.Contains(refused.Json.GetProperty("differences").EnumerateArray().Select(d => d.GetString()), d => d!.StartsWith(difference, StringComparison.Ordinal));
        Assert.Equal(0, await CountAsync(code, "select count(*) from cfg.text_overrides"));
    }

    [Fact]
    public async Task FR_KRN_LOC_07_the_urdu_text_is_checked_against_the_shipped_urdu_text_and_a_server_text_against_its_braces()
    {
        var (code, admin) = await CustomerAsync("t");
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.Greet, null, "ہیلو"), Ct, code)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.Greet, null, "سلام {name}"), Ct, code)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.ServerTitle, "Problem", null, "server"), Ct, code)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.LabelName, "Name {x}", null, "label"), Ct, code)).Status);
    }

    [Fact]
    public async Task FR_KRN_LOC_07_an_unknown_key_catalogue_or_empty_request_is_refused()
    {
        var (code, admin) = await CustomerAsync("t");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(admin, Texts, Write("no.such.key", "x", null), Ct, code)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.Plain, "x", null, "nope"), Ct, code)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(admin, Texts, new { catalogue = "web", key = TextTestFiles.Plain, texts = new Dictionary<string, string?>() }, Ct, code)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(admin, "/api/kernel/texts?language=fr", Ct, code)).Status);
    }

    // ------------------------------------------------------------------ release keeps overrides

    [Fact]
    public async Task FR_KRN_LOC_07_a_release_with_a_new_migration_keeps_the_overrides()
    {
        var (code, admin) = await CustomerAsync("t");
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.Plain, "Start", "آغاز"), Ct, code)).Status);
        var folder = Directory.CreateDirectory(fx.TempFile("texts-" + Guid.NewGuid().ToString("N")[..6])).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "V209912312359__kernel__s119c_release_probe.sql"), "create table if not exists meta.s119c_release_probe (id int primary key);", Ct);
        var release = new FleetMigrator(fx.Options, fx.Secrets, fx.Clock, MigrationSet.FromRoot(MigratedDatabases.Root, [folder]));
        Assert.True(Assert.Single(await release.MigrateAsync(fx.Admin, code, Ct)).Succeeded);
        Assert.Equal(2, await CountAsync(code, "select count(*) from cfg.text_overrides"));
        Assert.Equal("Start", (await ServedAsync(admin, code)).GetProperty("web").GetProperty(TextTestFiles.Plain).GetString());
    }

    // ------------------------------------------------------------------ tenant isolation (database per customer)

    [Fact]
    public async Task FR_KRN_LOC_07_one_customers_wording_is_never_another_customers()
    {
        var (a, adminA) = await CustomerAsync("ta");
        var (b, adminB) = await CustomerAsync("tb");
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(adminA, Texts, Write(TextTestFiles.Plain, "Customer A home", null), Ct, a)).Status);
        Assert.Empty((await ServedAsync(adminB, b)).GetProperty("web").EnumerateObject());
        Assert.Equal(0, (await _h.GetAsync(adminB, Texts + "?overriddenOnly=true", Ct, b)).Json.GetProperty("items").GetArrayLength());
        Assert.Equal(0, await CountAsync(b, "select count(*) from cfg.text_overrides"));
        Assert.Equal(1, await CountAsync(a, "select count(*) from cfg.text_overrides where value = 'Customer A home'"));
    }

    // ------------------------------------------------------------------ permission

    [Fact]
    public async Task FR_KRN_LOC_07_only_holders_of_the_permissions_read_and_change_the_wording_and_everyone_signed_in_is_served()
    {
        var (code, admin) = await CustomerAsync("t");
        var business = await _h.UserAsync(Ct, code, "business_user");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(business, Texts, Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(business, Texts + "/counts", Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(business, Texts + "/export", Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(business, Texts, Write(TextTestFiles.Plain, "x", null), Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(business, Texts + "/reset", new { catalogue = "web", key = TextTestFiles.Plain }, Ct, code)).Status);
        Assert.Equal(0, await CountAsync(code, "select count(*) from cfg.text_overrides"));

        // A reader (read permission only) sees the texts but cannot change them.
        var reader = await _h.UserAsync(Ct, code);
        var role = await _h.RoleAsync(Ct, ["iam.self.manage", "cfg.text_overrides.read"], null, null, code);
        await _h.AssignAsync(reader, role, null, _h.Today.AddDays(-1), null, Ct, code);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(reader, Texts, Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(reader, Texts, Write(TextTestFiles.Plain, "x", null), Ct, code)).Status);

        // Every signed-in person is served the wording (the shell loads it for the screens they see).
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.Plain, "Start", null), Ct, code)).Status);
        Assert.Equal("Start", (await ServedAsync(business, code)).GetProperty("web").GetProperty(TextTestFiles.Plain).GetString());
    }

    // ------------------------------------------------------------------ audit and counts

    [Fact]
    public async Task FR_KRN_LOC_07_every_change_is_audited_with_the_old_and_new_text_and_the_counts_follow()
    {
        var (code, admin) = await CustomerAsync("t");
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.Plain, "Start", "آغاز", reviewedOn: "2026-12-07"), Ct, code)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.Plain, "Begin", null), Ct, code)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, Texts + "/reset", new { catalogue = "web", key = TextTestFiles.Plain, reason = "back" }, Ct, code)).Status);
        Assert.Equal(2, await CountAsync(code, "select count(*) from aud.change_log where entity_type = 'cfg.text_overrides' and action = 'create' and actor_user_id = $1", admin));
        Assert.Equal(1, await CountAsync(code, "select count(*) from aud.change_log where entity_type = 'cfg.text_overrides' and action = 'update' and actor_user_id = $1 and changes::text like '%Begin%' and changes::text like '%Start%'", admin));
        Assert.Equal(2, await CountAsync(code, "select count(*) from aud.change_log where entity_type = 'cfg.text_overrides' and action = 'delete' and actor_user_id = $1", admin));

        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.Greet, "Hi {name}", "سلام {name}", reviewedOn: "2026-12-07"), Ct, code)).Status);
        var counts = (await _h.GetAsync(admin, Texts + "/counts", Ct, code)).Json.GetProperty("items").EnumerateArray().Single(c => c.GetProperty("catalogue").GetString() == "web");
        Assert.Equal(1, counts.GetProperty("overriddenEn").GetInt32());
        Assert.Equal(1, counts.GetProperty("overriddenUr").GetInt32());
        Assert.Equal(1, counts.GetProperty("reviewedUr").GetInt32());
        Assert.Equal(5, counts.GetProperty("shipped").GetInt32());
    }

    [Fact]
    public async Task FR_KRN_LOC_07_the_database_refuses_a_second_override_of_one_key_and_language_and_an_empty_one()
    {
        var (code, admin) = await CustomerAsync("t");
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, Texts, Write(TextTestFiles.Plain, "Start", null), Ct, code)).Status);
        await using var c = await _h.OwnerAsync(code, Ct);
        await Assert.ThrowsAnyAsync<Exception>(() => AccessHarness.ExecAsync(c, "insert into cfg.text_overrides (id, catalogue, key, language, value, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'web', $1, 'en', 'dup', now(), $2, now(), $2)", Ct, TextTestFiles.Plain, admin));
        await Assert.ThrowsAnyAsync<Exception>(() => AccessHarness.ExecAsync(c, "insert into cfg.text_overrides (id, catalogue, key, language, value, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'web', 'k', 'ur', '', now(), $1, now(), $1)", Ct, admin));
        await Assert.ThrowsAnyAsync<Exception>(() => AccessHarness.ExecAsync(c, "insert into cfg.text_overrides (id, catalogue, key, language, value, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'web', 'k', 'fr', 'x', now(), $1, now(), $1)", Ct, admin));
    }

    // ------------------------------------------------------------------ held for a second person

    [Fact]
    public async Task FR_XM_32_with_approval_on_a_change_waits_for_a_second_person_who_is_not_the_requester()
    {
        var (code, admin) = await CustomerAsync("t");
        var second = await _h.UserAsync(Ct, code, "tenant_admin");
        await EnableApprovalAsync(code, admin);

        var held = await _h.PutAsync(admin, Texts, Write(TextTestFiles.Plain, "Start", null), Ct, code);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var request = held.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(0, await CountAsync(code, "select count(*) from cfg.text_overrides"));

        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(admin, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct, code)).Status);
        var approved = await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct, code);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("Start", (await ServedAsync(admin, code)).GetProperty("web").GetProperty(TextTestFiles.Plain).GetString());
        Assert.Equal(1, await CountAsync(code, "select count(*) from aud.change_log where entity_type = 'cfg.text_overrides' and actor_user_id = $1", second));

        // A reset waits as well; the held request is checked again at the approval (an unknown key never reaches the table).
        var reset = await _h.PostAsync(admin, Texts + "/reset", new { catalogue = "web", key = TextTestFiles.Plain }, Ct, code);
        Assert.Equal(HttpStatusCode.Accepted, reset.Status);
        Assert.Equal(1, await CountAsync(code, "select count(*) from cfg.text_overrides"));
    }

    // ------------------------------------------------------------------ Build item 12: the sheet

    [Fact]
    public async Task FR_KRN_LOC_07_a_sheet_round_trip_changes_only_the_texts_that_were_changed()
    {
        var (code, admin) = await CustomerAsync("t");
        var csv = await ExportAsync(admin, code, "csv");
        var text = Encoding.UTF8.GetString(csv).TrimStart('﻿');
        Assert.Contains("Catalogue,Key,English (shipped)", text, StringComparison.Ordinal);
        Assert.Contains(TextTestFiles.Plain, text, StringComparison.Ordinal);

        // Nothing changed: nothing to import.
        var same = await ImportAsync(admin, code, csv, "texts.csv", dryRun: false);
        Assert.Equal(HttpStatusCode.BadRequest, same.Status);
        Assert.Equal("errors.texts.nothing_changed", same.Json.GetProperty("title").GetString());

        // Change the English of one text and the Urdu of another; the rest stay.
        var changed = text.Replace($"web,{TextTestFiles.Plain},Home,ہوم,Home,ہوم,", $"web,{TextTestFiles.Plain},Home,ہوم,Start,ہوم,", StringComparison.Ordinal)
            .Replace($"label,{TextTestFiles.LabelName},Name,نام,Name,نام,", $"label,{TextTestFiles.LabelName},Name,نام,Name,پورا نام,2026-12-07", StringComparison.Ordinal);
        Assert.NotEqual(text, changed);
        var dry = await ImportAsync(admin, code, Encoding.UTF8.GetBytes(changed), "texts.csv", dryRun: true);
        Assert.Equal(HttpStatusCode.OK, dry.Status);
        Assert.Equal(2, dry.Json.GetProperty("changed").GetInt32());
        Assert.Equal(0, await CountAsync(code, "select count(*) from cfg.text_overrides"));

        var applied = await ImportAsync(admin, code, Encoding.UTF8.GetBytes(changed), "texts.csv", dryRun: false);
        Assert.True(applied.Status == HttpStatusCode.OK, applied.Body);
        Assert.Equal(2, applied.Json.GetProperty("changed").GetInt32());
        Assert.Equal(2, await CountAsync(code, "select count(*) from cfg.text_overrides"));
        Assert.Equal("Start", (await ServedAsync(admin, code)).GetProperty("web").GetProperty(TextTestFiles.Plain).GetString());
        Assert.Equal(1, await CountAsync(code, "select count(*) from cfg.text_overrides where catalogue = 'label' and language = 'ur' and reviewed_on = date '2026-12-07'"));
    }

    [Fact]
    public async Task FR_KRN_LOC_07_a_sheet_is_applied_all_or_nothing_and_an_xlsx_is_read_like_a_csv()
    {
        var (code, admin) = await CustomerAsync("t");
        var xlsx = await ExportAsync(admin, code, "xlsx");
        Assert.True(xlsx.Length > 100 && xlsx[0] == 'P' && xlsx[1] == 'K');
        Assert.Equal(HttpStatusCode.BadRequest, (await ImportAsync(admin, code, [1, 2, 3], "texts.xlsx", dryRun: true)).Status);

        var csv = Encoding.UTF8.GetString(await ExportAsync(admin, code, "csv")).TrimStart('﻿');
        var broken = csv.Replace($"web,{TextTestFiles.Plain},Home,ہوم,Home,ہوم,", $"web,{TextTestFiles.Plain},Home,ہوم,Start,ہوم,", StringComparison.Ordinal)
            .Replace($"web,{TextTestFiles.Greet},Hello {{name}},ہیلو {{name}},Hello {{name}},ہیلو {{name}},", $"web,{TextTestFiles.Greet},Hello {{name}},ہیلو {{name}},Hello,ہیلو {{name}},", StringComparison.Ordinal);
        var refused = await ImportAsync(admin, code, Encoding.UTF8.GetBytes(broken), "texts.csv", dryRun: false);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal(TextTestFiles.Greet, refused.Json.GetProperty("key").GetString());
        Assert.Equal(0, await CountAsync(code, "select count(*) from cfg.text_overrides")); // the good row was not applied either

        var stale = csv.Replace(TextTestFiles.Plain, "gone.key", StringComparison.Ordinal).Replace("Home,ہوم,Home", "Home,ہوم,Other", StringComparison.Ordinal);
        Assert.Equal("errors.texts.file_stale", (await ImportAsync(admin, code, Encoding.UTF8.GetBytes(stale), "texts.csv", dryRun: false)).Json.GetProperty("title").GetString());
    }

    private async Task<byte[]> ExportAsync(Guid user, string code, string format)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(code), _h.Token(user, code));
        using var response = await client.GetAsync($"{Texts}/export?format={format}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(Ct);
    }

    private async Task<Answer> ImportAsync(Guid user, string code, byte[] file, string name, bool dryRun)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(code), _h.Token(user, code));
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(content, "file", name);
        using var response = await client.PostAsync($"{Texts}/import?dryRun={(dryRun ? "true" : "false")}", form, Ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }
}
