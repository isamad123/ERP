#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.MobileReports;

/// <summary>
/// The mobile administrator reports of slice S1.69d (FR-HRM-RPT-07, spec 06a section 13A.3; R-1572, R-1573) through the real API, the real access engine and a real PostgreSQL: each report counts
/// what the kernel holds (phones, receipts, sign-in attempts, messages), names nobody, is closed to a caller without <c>hrm.reports.mobile.read</c>, takes a window of whole days and exports
/// through the export engine's reader.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class MobileAdminReportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Base = "/api/hrm/mobile-reports";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "mar"); // a customer of its own: the reports count every phone and receipt of the customer, and other tests register phones in the shared one
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> PhoneAsync(Guid user, string version, string trust, DateTimeOffset seen, bool wipeOpen = false)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, trust_state, risk_signals, registered_at, last_seen_at, wipe_requested_at, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, 'android', $4, $5, '{}'::jsonb, $6, $6, $7, $6, $2, $6, $2, 1)
            """, Ct, id, user, Guid.NewGuid().ToString("N") + "00000000000000000000000000000000", version, trust, seen, wipeOpen ? seen : null);
        return id;
    }

    private async Task ReceiptAsync(Guid device, Guid user, string command, string outcome, string? error, DateTimeOffset at)
    {
        await _h.ExecAsync("""
            insert into itg.client_actions (id, device_id, user_id, idempotency_key, request_hash, command, received_at, outcome, response_status, error_code, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, 'h', $5, $6, $7, 200, $8, $6, $3, $6, $3, 1)
            """, Ct, Guid.CreateVersion7(), device, user, Guid.NewGuid().ToString("N"), command, at, outcome, error);
    }

    [Fact]
    public async Task S169d_FR_HRM_RPT_07_the_reports_count_phones_receipts_sign_ins_and_messages_and_name_nobody()
    {
        var admin = await _h.UserAsync(Ct, null, "hr_admin");
        var owner = await _h.UserAsync(Ct, null, "employee");
        var now = _h.Clock.UtcNow;
        var phoneA = await PhoneAsync(owner, "1.4.0", "trusted", now.AddDays(-1));
        await PhoneAsync(owner, "1.3.0", "revoked", now.AddDays(-3), wipeOpen: true);
        await ReceiptAsync(phoneA, owner, "hrm.attendance.mobile_punch", "accepted", null, now.AddDays(-1));
        await ReceiptAsync(phoneA, owner, "hrm.attendance.mobile_punch", "rejected", "errors.hrm.location.outside", now.AddDays(-1));
        await ReceiptAsync(phoneA, owner, "hrm.attendance.regularization", "conflict", "errors.sync.conflict", now.AddDays(-2));
        await _h.ExecAsync("insert into iam.login_attempts (id, occurred_at, username, outcome, created_at, created_by) values ($1, $2, 'someone', 'bad_password', $2, $3), ($4, $2, 'someone', 'success', $2, $3)", Ct,
            Guid.CreateVersion7(), now.AddDays(-1), owner, Guid.CreateVersion7());

        var devices = await _h.GetAsync(admin, $"{Base}/devices", Ct);
        Assert.True(devices.Status == HttpStatusCode.OK, devices.Body);
        Assert.Equal(2, devices.Json.GetProperty("summary").GetProperty("devices").GetInt32());
        Assert.Equal(1, devices.Json.GetProperty("summary").GetProperty("revoked").GetInt32());
        Assert.Equal(1, devices.Json.GetProperty("summary").GetProperty("wipeUnconfirmed").GetInt32());
        Assert.Contains(devices.Json.GetProperty("items").EnumerateArray(), r => r.GetProperty("appVersion").GetString() == "1.4.0" && r.GetProperty("trustState").GetString() == "trusted");

        var usage = await _h.GetAsync(admin, $"{Base}/usage", Ct);
        Assert.True(usage.Status == HttpStatusCode.OK, usage.Body);
        var punch = usage.Json.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("dimension").GetString() == "function" && r.GetProperty("code").GetString() == "hrm.attendance");
        Assert.Equal(1, punch.GetProperty("activeUsers").GetInt32());
        Assert.Equal(3, punch.GetProperty("actions").GetInt32());

        var signIns = await _h.GetAsync(admin, $"{Base}/sign_ins", Ct);
        Assert.Equal(1, signIns.Json.GetProperty("summary").GetProperty("success").GetInt32());
        Assert.Equal(1, signIns.Json.GetProperty("summary").GetProperty("failures").GetInt32());

        var status = await _h.GetAsync(admin, $"{Base}/sync_status", Ct);
        Assert.Equal(3, status.Json.GetProperty("summary").GetProperty("received").GetInt32());
        Assert.Equal("33.33", status.Json.GetProperty("summary").GetProperty("successRate").GetString());

        var failures = await _h.GetAsync(admin, $"{Base}/sync_failures", Ct);
        Assert.Equal(2, failures.Json.GetProperty("summary").GetProperty("events").GetInt32());
        Assert.Contains(failures.Json.GetProperty("items").EnumerateArray(), r => r.GetProperty("errorCode").GetString() == "errors.sync.conflict" && r.GetProperty("people").GetInt32() == 1);

        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(admin, $"{Base}/notifications", Ct)).Status);

        // Nobody is named: no user name, e-mail, address, installation hash or token appears in any answer.
        foreach (var body in new[] { devices.Body, usage.Body, signIns.Body, status.Body, failures.Body })
        {
            Assert.DoesNotContain("someone", body, StringComparison.Ordinal);
            Assert.DoesNotContain("installIdHash", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(owner.ToString(), body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task S169d_FR_HRM_RPT_07_the_window_is_whole_days_at_most_92_and_the_reports_are_closed_to_everyone_without_the_permission()
    {
        var admin = await _h.UserAsync(Ct, null, "hr_admin");
        var employee = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employee, $"{Base}/devices", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(admin, $"{Base}/nothing", Ct)).Status);
        var order = await _h.GetAsync(admin, $"{Base}/devices?from=2026-03-10&to=2026-03-01", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, order.Status);
        Assert.Contains("errors.hrm.report.range_order", order.Body, StringComparison.Ordinal);
        var tooLong = await _h.GetAsync(admin, $"{Base}/devices?from=2026-01-01&to=2026-06-30", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.Status);
        Assert.Contains("errors.hrm.report.range_too_long", tooLong.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(admin, $"{Base}/devices?from=2026-01-01&to=2026-03-31", Ct)).Status); // 90 days
    }

    [Fact]
    public async Task S169d_FR_HRM_RPT_07_every_report_is_in_the_catalogue_with_its_export_type_and_the_catalogue_shows_it_only_to_the_permitted()
    {
        var admin = await _h.UserAsync(Ct, null, "hr_admin");
        var employee = await _h.UserAsync(Ct, null, "employee");
        var shown = (await _h.GetAsync(admin, "/api/hrm/report-catalogue", Ct)).Json.GetProperty("entries").EnumerateArray().Where(e => e.GetProperty("code").GetString()!.StartsWith("mob.", StringComparison.Ordinal)).ToList();
        Assert.Equal(6, shown.Count);
        Assert.All(shown, e => Assert.StartsWith("hrm.rpt_mob_", e.GetProperty("exportType").GetString(), StringComparison.Ordinal));
        var other = (await _h.GetAsync(employee, "/api/hrm/report-catalogue", Ct)).Json;
        if (other.TryGetProperty("entries", out var entries))
        {
            Assert.DoesNotContain(entries.EnumerateArray(), e => e.GetProperty("code").GetString()!.StartsWith("mob.", StringComparison.Ordinal));
        }
    }
}
