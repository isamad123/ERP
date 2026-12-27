using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Erp.Kernel.Domain.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the licence endpoints (slice S1.09b): capabilities, the licence page and the usage
/// statements. Customer A's licence gets a limit value and a usage reading found nowhere else; then:
/// <list type="number">
/// <item>B's host and token, with and without headers and query naming A: 200 with B's licence only; never A's values.</item>
/// <item>Crossed host and token, missing or forged token: 401; unknown host: 404.</item>
/// <item>A's database is unchanged; a positive control on A's own host answers A's own values.</item>
/// </list>
/// </summary>
public sealed class LicenceProbe(IsolationFixture fx, WebApplication app)
{
    private const long Marker = 424242;
    private const long UsageMarker = 4242421;

    /// <summary>Review L5 of S1.63a: A's recorded kernel version, which only A's version page may show.</summary>
    private const string VersionMarker = "209901010424";

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Pattern == "/api/cfg/licence/file")
        {
            return await UploadAsync(endpoint, ct);
        }

        if (endpoint.Pattern == "/api/cfg/diagnostics")
        {
            return await DiagnosticsAsync(endpoint, ct);
        }

        await MaterialAsync(ct);
        var failures = new List<string>();
        var tokenA = fx.Tenancy.Token(fx.CodeA);
        var tokenB = fx.Tenancy.Token(fx.CodeB);
        var markers = new[] { Marker.ToString(CultureInfo.InvariantCulture), UsageMarker.ToString(CultureInfo.InvariantCulture), fx.CodeA, VersionMarker };
        var before = await fx.FingerprintAsync(fx.CodeA, ct);

        foreach (var hints in new[] { false, true })
        {
            var label = hints ? "B host + B token + headers/query naming A" : "B host + B token";
            var reply = await SendAsync(fx.HostB, tokenB, endpoint.Pattern, hints, ct);
            if (reply.Status != HttpStatusCode.OK)
            {
                failures.Add($"{endpoint} [{label}]: B's own read was not served ({(int)reply.Status}). {Short(reply.Body)}");
            }

            var leaked = markers.Where(m => reply.Body.Contains(m, StringComparison.OrdinalIgnoreCase)).ToList();
            if (leaked.Count > 0)
            {
                failures.Add($"{endpoint} [{label}]: LEAK: the response contains customer A's values {string.Join(", ", leaked)}. {Short(reply.Body)}");
            }
        }

        using var forger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (label, host, token, status) in new (string, string, string?, HttpStatusCode)[]
        {
            ("A host + B token", fx.HostA, tokenB, HttpStatusCode.Unauthorized),
            ("B host + A token", fx.HostB, tokenA, HttpStatusCode.Unauthorized),
            ("A host + no token", fx.HostA, null, HttpStatusCode.Unauthorized),
            ("A host + token signed by an untrusted key", fx.HostA, fx.Tenancy.Token(fx.CodeA, key: forger), HttpStatusCode.Unauthorized),
            ("unknown host + A token", "unknown-" + fx.Tenancy.Suffix + ".erp.test", tokenA, HttpStatusCode.NotFound),
        })
        {
            var reply = await SendAsync(host, token, endpoint.Pattern, hints: false, ct);
            if (reply.Status != status)
            {
                failures.Add($"{endpoint} [{label}]: expected {(int)status}, got {(int)reply.Status}. {Short(reply.Body)}");
            }
        }

        var changed = IsolationFixture.Changed(before, await fx.FingerprintAsync(fx.CodeA, ct));
        if (changed.Count > 0)
        {
            failures.Add($"{endpoint}: customer A's database changed during the cross-customer calls: {string.Join(", ", changed)}");
        }

        var own = await RightsOfHolders.ServedAsync(endpoint, failures, () => SendAsync(fx.HostA, tokenA, endpoint.Pattern, hints: false, ct), r => (r.Status, r.Body));
        if (own.Status != HttpStatusCode.OK)
        {
            failures.Add($"{endpoint}: positive control failed: A was not served on its own host ({(int)own.Status}). {Short(own.Body)}");
        }
        else if (endpoint.Pattern == "/api/cfg/licence/version" ? !own.Body.Contains(VersionMarker, StringComparison.Ordinal)
                 : endpoint.Pattern != "/api/kernel/capabilities" && !markers.Take(2).Any(m => own.Body.Contains(m, StringComparison.Ordinal)))
        {
            failures.Add($"{endpoint}: positive control failed: A's own answer does not show A's licence values. {Short(own.Body)}");
        }

        return failures;
    }

    /// <summary>
    /// S1.74a-r1 (FR-KRN-ENT-08): the licence upload. The isolation host is a SaaS installation, so every customer's own upload is refused with
    /// <c>errors.licence.vendor_managed</c> before the file is read (the positive control: A reaches the endpoint on its own host); a file naming A sent on B's
    /// host changes nothing of A's; crossed and missing tokens are 401 and an unknown host 404. The on-premises upload itself is tested in
    /// <c>Entitlements/LicenceTrustTests</c>.
    /// </summary>
    private async Task<IReadOnlyList<string>> UploadAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        var failures = new List<string>();
        var tokenA = fx.Tenancy.Token(fx.CodeA);
        var tokenB = fx.Tenancy.Token(fx.CodeB);
        var before = await fx.FingerprintAsync(fx.CodeA, ct);
        var cpBefore = await EntitlementsOfAsync(fx.CodeA, ct);
        using var forger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (label, host, token, status) in new (string, string, string?, HttpStatusCode)[]
        {
            ("B host + B token, a file naming A", fx.HostB, tokenB, HttpStatusCode.BadRequest),
            ("A host + B token", fx.HostA, tokenB, HttpStatusCode.Unauthorized),
            ("B host + A token", fx.HostB, tokenA, HttpStatusCode.Unauthorized),
            ("A host + no token", fx.HostA, null, HttpStatusCode.Unauthorized),
            ("A host + token signed by an untrusted key", fx.HostA, fx.Tenancy.Token(fx.CodeA, key: forger), HttpStatusCode.Unauthorized),
            ("unknown host + A token", "unknown-" + fx.Tenancy.Suffix + ".erp.test", tokenA, HttpStatusCode.NotFound),
            ("A host + A token (positive control: reached, SaaS refuses)", fx.HostA, tokenA, HttpStatusCode.BadRequest),
        })
        {
            using var client = TenancyFixture.Client(app, host, token);
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("{\"payload\":{\"tenant\":\"" + fx.CodeA + "\"},\"key_id\":\"x\",\"signature\":\"\"}"), "file", "licence.json");
            using var response = await client.PostAsync(endpoint.Pattern, form, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode != status || (status == HttpStatusCode.BadRequest && !body.Contains("errors.licence.vendor_managed", StringComparison.Ordinal)))
            {
                failures.Add($"{endpoint} [{label}]: expected {(int)status}, got {(int)response.StatusCode}. {Short(body)}");
            }
        }

        var changed = IsolationFixture.Changed(before, await fx.FingerprintAsync(fx.CodeA, ct));
        if (changed.Count > 0)
        {
            failures.Add($"{endpoint}: customer A's database changed during the cross-customer calls: {string.Join(", ", changed)}");
        }

        if (await EntitlementsOfAsync(fx.CodeA, ct) != cpBefore)
        {
            failures.Add($"{endpoint}: customer A's entitlements in the control plane changed during the cross-customer calls");
        }

        return failures;
    }

    private async Task<string> EntitlementsOfAsync(string code, CancellationToken ct)
    {
        await using var cp = await fx.Tenancy.OpenControlPlaneAsync(ct);
        await using var command = new Npgsql.NpgsqlCommand(
            "select coalesce(string_agg(e.version::text || ':' || e.status, ',' order by e.version), '') from cp.entitlements e join cp.tenants t on t.id = e.tenant_id where t.code = $1", cp);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = code });
        return (string)(await command.ExecuteScalarAsync(ct))!;
    }

    /// <summary>A's API-call limit and this month's API-call reading carry values that B's never have.</summary>
    private async Task MaterialAsync(CancellationToken ct)
    {
        await fx.Tenancy.SetClaimAsync(fx.CodeA, "limits,api.calls", Marker, ct);
        var period = LicenceStates.Today(DateTimeOffset.UtcNow, LicenceStates.Zone("Asia/Karachi")).ToString("yyyyMM", CultureInfo.InvariantCulture);
        await using var cp = await fx.Tenancy.OpenControlPlaneAsync(ct);
        await TenancyFixture.ExecAsync(cp, """
            insert into cp.usage_meters (id, tenant_id, meter_key, period, value, as_of, created_at, created_by, updated_at, updated_by)
            select $1, t.id, 'api_calls', $2, $3, now(), now(), $4, now(), $4 from cp.tenants t where t.code = $5
            on conflict (tenant_id, meter_key, period) do update set value = excluded.value
            """, ct, Guid.CreateVersion7(), period, UsageMarker, BaselineSeed.SystemUserId, fx.CodeA);
        await TenancyFixture.ExecAsync(cp, """
            update cp.tenant_module_versions set installed_version = $1
            where module_id = 'kernel' and tenant_database_id = (select d.id from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $2 and d.env_type = 'production')
            """, ct, VersionMarker, fx.CodeA);
        TenancyFixture.ForgetCachedHosts(app); // the host look-up carries the entitlements; the claim was changed with SQL
    }

    /// <summary>
    /// S1.74b (FR-ADM-PLT-12): the diagnostic bundle. The isolation host is a SaaS installation, so every customer's own request is refused with
    /// <c>errors.diagnostics.on_premises_only</c> (the positive control: A reaches the endpoint on its own host); nothing of A reaches B's answer; crossed and missing
    /// tokens are 401 and an unknown host 404. The on-premises bundle itself is tested in <c>Entitlements/LicenceTrustTests</c>.
    /// </summary>
    private async Task<IReadOnlyList<string>> DiagnosticsAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        var failures = new List<string>();
        var tokenA = fx.Tenancy.Token(fx.CodeA);
        var tokenB = fx.Tenancy.Token(fx.CodeB);
        var before = await fx.FingerprintAsync(fx.CodeA, ct);
        using var forger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (label, host, token, status) in new (string, string, string?, HttpStatusCode)[]
        {
            ("B host + B token (positive control: reached, SaaS refuses)", fx.HostB, tokenB, HttpStatusCode.Conflict),
            ("A host + B token", fx.HostA, tokenB, HttpStatusCode.Unauthorized),
            ("B host + A token", fx.HostB, tokenA, HttpStatusCode.Unauthorized),
            ("A host + no token", fx.HostA, null, HttpStatusCode.Unauthorized),
            ("A host + token signed by an untrusted key", fx.HostA, fx.Tenancy.Token(fx.CodeA, key: forger), HttpStatusCode.Unauthorized),
            ("unknown host + A token", "unknown-" + fx.Tenancy.Suffix + ".erp.test", tokenA, HttpStatusCode.NotFound),
        })
        {
            var reply = await SendAsync(host, token, endpoint.Pattern, hints: false, ct);
            if (reply.Status != status || (status == HttpStatusCode.Conflict && (!reply.Body.Contains("errors.diagnostics.on_premises_only", StringComparison.Ordinal) || reply.Body.Contains(fx.CodeA, StringComparison.OrdinalIgnoreCase))))
            {
                failures.Add($"{endpoint} [{label}]: expected {(int)status}, got {(int)reply.Status}. {Short(reply.Body)}");
            }
        }

        var changed = IsolationFixture.Changed(before, await fx.FingerprintAsync(fx.CodeA, ct));
        if (changed.Count > 0)
        {
            failures.Add($"{endpoint}: customer A's database changed during the cross-customer calls: {string.Join(", ", changed)}");
        }

        return failures;
    }

    private async Task<Reply> SendAsync(string host, string? token, string path, bool hints, CancellationToken ct)
    {
        using var client = TenancyFixture.Client(app, host, token);
        using var request = new HttpRequestMessage(HttpMethod.Get, hints ? path + "?tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : path);
        if (hints)
        {
            request.Headers.Add("X-Tenant", fx.CodeA);
            request.Headers.Add("X-Tenant-Code", fx.CodeA);
            request.Headers.Add("X-Forwarded-Host", fx.HostA);
            request.Headers.Add("Forwarded", "host=" + fx.HostA);
        }

        using var response = await client.SendAsync(request, ct);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static string Short(string body) => body.Length <= 300 ? body : body[..300] + "…";

    private sealed record Reply(HttpStatusCode Status, string Body);

}
