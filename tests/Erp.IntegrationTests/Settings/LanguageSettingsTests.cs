#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Settings;

/// <summary>
/// Slice S1.19a Build item 1 (FR-ADM-LOC-01, FR-KRN-LOC-02, CR-075, ruling Q5 and Q6): the customer's enabled languages, default and
/// fallback are settings; English cannot be switched off; the default and fallback must be enabled; the session context carries
/// them so a customer that switched Urdu off shows English only; first day of week and date style are company settings.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LanguageSettingsTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Api = "/api/cfg/settings";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static object Tenant(object? value) => new { layer = "tenant", scopeId = (Guid?)null, value, reason = "language test" };

    private async Task ResetAsync(Guid admin)
    {
        // Put the customer back to the product values so the order of tests does not matter.
        await _h.PutAsync(admin, $"{Api}/loc.languages.enabled", Tenant(new[] { "en", "ur" }), Ct);
        await _h.PutAsync(admin, $"{Api}/loc.language.default", Tenant("en"), Ct);
        await _h.PutAsync(admin, $"{Api}/loc.language.fallback", Tenant("en"), Ct);
    }

    [Fact]
    public async Task FR_ADM_LOC_01_a_new_customer_offers_english_and_urdu_with_english_as_default_and_fallback()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await ResetAsync(admin);
        var me = (await _h.GetAsync(admin, "/api/kernel/me", Ct)).Json.GetProperty("languages");
        Assert.Equal(["en", "ur"], me.GetProperty("enabled").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.Equal("en", me.GetProperty("default").GetString());
        Assert.Equal("en", me.GetProperty("fallback").GetString());
    }

    [Fact]
    public async Task FR_ADM_LOC_01_english_cannot_be_switched_off_and_a_language_outside_the_catalogue_is_refused()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await ResetAsync(admin);
        var off = await _h.PutAsync(admin, $"{Api}/loc.languages.enabled", Tenant(new[] { "ur" }), Ct);
        Assert.Equal("errors.cfg.language.english_required", off.Text("title"));
        var unknown = await _h.PutAsync(admin, $"{Api}/loc.languages.enabled", Tenant(new[] { "en", "fr" }), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.Status);
        var me = (await _h.GetAsync(admin, "/api/kernel/me", Ct)).Json.GetProperty("languages");
        Assert.Equal(2, me.GetProperty("enabled").GetArrayLength());
    }

    [Fact]
    public async Task FR_ADM_LOC_01_default_and_fallback_must_be_enabled_and_an_enabled_language_in_use_cannot_be_switched_off()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await ResetAsync(admin);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, $"{Api}/loc.language.default", Tenant("ur"), Ct)).Status);

        // Urdu is the default now: it cannot be switched off until the default moves.
        var blocked = await _h.PutAsync(admin, $"{Api}/loc.languages.enabled", Tenant(new[] { "en" }), Ct);
        Assert.Equal("errors.cfg.language.in_use", blocked.Text("title"));

        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, $"{Api}/loc.language.default", Tenant("en"), Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, $"{Api}/loc.languages.enabled", Tenant(new[] { "en" }), Ct)).Status);

        // With Urdu off, neither default nor fallback may be Urdu, and the session shows English only.
        Assert.Equal("errors.cfg.language.not_enabled", (await _h.PutAsync(admin, $"{Api}/loc.language.default", Tenant("ur"), Ct)).Text("title"));
        Assert.Equal("errors.cfg.language.not_enabled", (await _h.PutAsync(admin, $"{Api}/loc.language.fallback", Tenant("ur"), Ct)).Text("title"));
        var me = (await _h.GetAsync(admin, "/api/kernel/me", Ct)).Json.GetProperty("languages");
        Assert.Equal(["en"], me.GetProperty("enabled").EnumerateArray().Select(x => x.GetString()).ToArray());
        await ResetAsync(admin);
    }

    [Fact]
    public async Task FR_KRN_LOC_02_first_day_of_week_and_date_style_are_company_settings_with_the_agreed_defaults()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var company = await _h.CompanyAsync(Ct);
        var week = (await _h.GetAsync(admin, $"{Api}/loc.week.first_day?companyId={company}", Ct)).Json.GetProperty("setting");
        Assert.Equal("monday", week.GetProperty("value").GetString());
        var style = (await _h.GetAsync(admin, $"{Api}/loc.date.style?companyId={company}", Ct)).Json.GetProperty("setting");
        Assert.Equal("day_month_name_year", style.GetProperty("value").GetString());

        var set = await _h.PutAsync(admin, $"{Api}/loc.week.first_day", new { layer = "company", scopeId = company, value = "saturday", reason = "language test" }, Ct);
        Assert.Equal(HttpStatusCode.OK, set.Status);
        var after = (await _h.GetAsync(admin, $"{Api}/loc.week.first_day?companyId={company}", Ct)).Json.GetProperty("setting");
        Assert.Equal(("saturday", "company"), (after.GetProperty("value").GetString(), after.GetProperty("source").GetString()));
        var refused = await _h.PutAsync(admin, $"{Api}/loc.week.first_day", new { layer = "company", scopeId = company, value = "someday", reason = "language test" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
    }
}
