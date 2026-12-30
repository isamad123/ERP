using Erp.IntegrationTests.Recruitment;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of the shared check-in screen (S1.27a) and its PINs (slice G21): A's number of the probe's own employment. For the PIN's routes the PIN is switched on in both customers, so the other customer is
/// refused for A's ids and not for the switch; for the check-in itself it is switched off again, as shipped. A start code is made as HR makes it, through the API.
/// </summary>
public sealed partial class HrmProbe
{
    private const string KioskBase = "/api/hrm/attendance/";

    private static bool KioskPinRoute(string pattern) => pattern.StartsWith(KioskBase + "kiosk", StringComparison.Ordinal) || pattern == KioskBase + "my-kiosk-pin";

    private async Task<(string Path, string? Body, List<string> Markers)> KioskPinSetupAsync(Material a, ApiEndpoint endpoint, CancellationToken ct)
    {
        var by = BaselineSeed.SystemUserId;
        var punching = endpoint.Pattern == KioskBase + "kiosk/punch";
        foreach (var code in new[] { fx.CodeA, fx.CodeB })
        {
            await using var db = await fx.OpenAdminAsync(code, ct);
            await CareersSupport.ExecAsync(db, """
                insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), 'hrm.att.kiosk_pin_enabled', 'company', id, $2::text::jsonb, now(), $1, now(), $1 from org.companies on conflict (setting_key, layer, scope_id) do update set value = excluded.value
                """, ct, by, punching ? "false" : "true");
        }

        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        var company = a.Org.Company;
        // Somebody who is not the token's own user, with a number of their own: HR gives nobody a start code for themselves.
        var number = "81" + Random.Shared.NextInt64(1_000_000, 9_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var employeeNo = await CareersSupport.ScalarAsync<string>(c, "select employee_no from hrm.employments where id = $1", ct, a.Employment);
        await CareersSupport.ExecAsync(c, """
            insert into hrm.device_user_maps (id, company_id, device_user_no, employment_id, valid_from, created_at, created_by, updated_at, updated_by)
            values (gen_random_uuid(), $1, $2, $3, '2024-01-01', now(), $4, now(), $4)
            """, ct, company, number, a.Employment, by);
        List<string> markers = [number, a.Employment.ToString()];
        switch (endpoint.Method + " " + endpoint.Pattern)
        {
            case "POST " + KioskBase + "kiosk/punch":
                return (KioskBase + "kiosk/punch", Json(new { companyId = company, badgeNo = a.Badge, direction = "in", idempotencyKey = "probe-kiosk-" + a.Punching }), []);
            case "GET " + KioskBase + "kiosk":
                return ($"{KioskBase}kiosk?companyId={company}", null, []);
            case "POST " + KioskBase + "kiosk/pin":
                const string startCode = "50317264";
                var key = await CareersSupport.KeyedHashAsync(fx.Tenancy, fx.CodeA, $"{a.Employment:D}|{startCode}", "hrm.kiosk_pins.start_code_hash", ct);
                await CareersSupport.ExecAsync(c, """
                    with given as (insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
                        select x.id, 'giver' || x.id, x.id || '@probe.test', 'Giver', 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3 from (select gen_random_uuid() as id) x returning id)
                    insert into hrm.kiosk_pins (id, employment_id, start_code_hash, start_code_until, start_code_by, created_at, created_by, updated_at, updated_by)
                    values (gen_random_uuid(), $1, $2, now() + interval '1 day', (select id from given), now(), $3, now(), $3) -- given by somebody else: no screen signed in as the giver takes it (R-3827)
                    on conflict (employment_id) do update set pin_hash = null, hash_algorithm = null, set_at = null, set_via = null, start_code_hash = excluded.start_code_hash, start_code_until = excluded.start_code_until, start_code_by = excluded.start_code_by
                    """, ct, a.Employment, key, by);
                return (KioskBase + "kiosk/pin", Json(new { companyId = company, badgeNo = number, startCode, pin = "739154" }), markers);
            case "GET " + KioskBase + "my-kiosk-pin":
                return ($"{KioskBase}my-kiosk-pin?companyId={company}", null, []);
            case "POST " + KioskBase + "my-kiosk-pin":
                return (KioskBase + "my-kiosk-pin", Json(new { companyId = company, pin = "739154" }), []);
            case "GET " + KioskBase + "kiosk-pins":
                return ($"{KioskBase}kiosk-pins?companyId={company}&search={number}", null, [a.Employment.ToString(), employeeNo]);
            case "POST " + KioskBase + "kiosk-pins/start-codes":
                return (KioskBase + "kiosk-pins/start-codes", Json(new { employmentIds = new[] { a.Employment } }), [number, employeeNo]);
            default:
                throw new InvalidOperationException($"no kiosk material for {endpoint}");
        }
    }
}
