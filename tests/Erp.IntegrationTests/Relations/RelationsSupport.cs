using System.Globalization;
using System.Text;
using Erp.IntegrationTests.Recruitment;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.IntegrationTests.Relations;

/// <summary>
/// Helpers of the public anonymous-report tests and probes (slice S1.72b Build item 10): switch a customer's report page on as an administrator would (in its database,
/// within each setting's allowed range), and mint a form token as the service mints it (a token must be a few seconds old, so a probe mints one with an earlier issue
/// time instead of waiting).
/// </summary>
public static class RelationsSupport
{
    public const string Base = "/api/public/relations";
    public const string NoticeEn = "Your report reaches the company's case team. We never store who you are. TEST notice.";
    public const string NoticeUr = "آپ کی رپورٹ کمپنی کی ٹیم تک پہنچتی ہے۔";

    /// <summary>Opens (or closes) the report page: the switch, both notices and both call limits (at most 1,000 per address and 10,000 per customer, the settings' range).</summary>
    public static async Task EnableAsync(NpgsqlConnection c, CancellationToken ct, bool enabled = true, int perAddress = 1_000, int perCustomer = 10_000)
    {
        ArgumentNullException.ThrowIfNull(c);
        foreach (var (key, json) in new[]
        {
            ("hrm.erl.anonymous_reporting_enabled", enabled ? "true" : "false"),
            ("hrm.erl.anonymous_address_rate_per_minute", perAddress.ToString(CultureInfo.InvariantCulture)),
            ("hrm.erl.anonymous_rate_per_minute", perCustomer.ToString(CultureInfo.InvariantCulture)),
            ("hrm.erl.anonymous_notice_en", System.Text.Json.JsonSerializer.Serialize(NoticeEn)),
            ("hrm.erl.anonymous_notice_ur", System.Text.Json.JsonSerializer.Serialize(NoticeUr)),
        })
        {
            await CareersSupport.SetAsync(c, key, json, ct);
        }
    }

    /// <summary>A form token of the report page issued at <paramref name="issued"/>, made with the customer's key exactly as the service makes it.</summary>
    public static async Task<string> FormTokenAsync(TenancyFixture fx, string tenant, DateTimeOffset issued, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fx);
        var key = await fx.Secrets.GetAsync(TenantFieldKeys.Reference(tenant), ct) ?? throw new InvalidOperationException("no field key for " + tenant);
        var unix = issued.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var hash = new AesGcmFieldEncryptor(Convert.FromBase64String(key), TenantFieldKeys.KeyVersion)
            .BlindIndex(Encoding.UTF8.GetBytes("relations-report|" + unix), "hrm.case_anonymous_reporters.form_token");
        return unix + "." + Convert.ToBase64String(hash[..18]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
