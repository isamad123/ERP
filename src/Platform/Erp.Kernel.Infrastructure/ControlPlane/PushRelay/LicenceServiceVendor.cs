using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.PushRelay;

/// <summary>
/// The vendor's licence service (slice S1.74a2, FR-KRN-ENT-11, rulings R-1260, R-1378): <c>POST /api/licence-service/activation</c> and
/// <c>POST /api/licence-service/usage</c>, served on the console host by the relay's deployment and its own login (<c>cp_relay</c>), only where
/// <c>LicenceService:Enabled</c> is on (no default) and the relay itself is set up. Each request is authenticated exactly as a relay send: the installation key
/// registered at the relay signs it (time window, one-use nonce, revoked or retired key refused). The customer is the licence the key was registered with, never
/// a value of the request (D-02). Activation answers the newest file the vendor issued to that on-premises customer when it is newer than the version installed,
/// never a revoked one; a usage report records the month's counts in cp.usage_meters of that customer (only counts can be sent: the body is read strictly).
/// Both are written to the platform audit with the licence code and the caller's address.
/// </summary>
public sealed class LicenceServiceVendor(PushRelayOptions relay, bool enabled, IClock clock) : ILicenceServiceVendor
{
    public async Task<PushRelayAnswer> ActivateAsync(PushRelayRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (NotReady() is { } notReady)
        {
            return notReady;
        }

        var now = clock.UtcNow;
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var (caller, refused) = await AuthenticateAsync(c, request, now, cancellationToken).ConfigureAwait(false);
        if (caller is null)
        {
            return refused!;
        }

        var (asked, error) = LicenceServiceProtocol.ParseActivation(request.Body);
        if (asked is null)
        {
            return PushRelayAnswer.Refused(400, error!);
        }

        var tenantId = await OnPremCustomerAsync(c, caller.LicenceCode, cancellationToken).ConfigureAwait(false);
        if (tenantId is null)
        {
            return await AuditedAsync(c, request, "licence_service.activation", PlatformAudit.Refused, new { licence = caller.LicenceCode },
                PushRelayAnswer.Refused(404, LicenceServiceErrors.CustomerUnknown), cancellationToken).ConfigureAwait(false);
        }

        // The licence id the installation names must be one the vendor issued to this customer (a file signed before S1.74a has none: the code decides).
        if (asked.LicenceId is { } licenceId && !await PlatformDb.ScalarAsync<bool>(c, null,
                "select exists (select 1 from cp.entitlements where tenant_id = $1 and licence_id = $2)", cancellationToken, tenantId.Value, licenceId).ConfigureAwait(false))
        {
            return await AuditedAsync(c, request, "licence_service.activation", PlatformAudit.Refused, new { licence = caller.LicenceCode, licence_id = licenceId },
                PushRelayAnswer.Refused(404, LicenceServiceErrors.LicenceUnknown), cancellationToken).ConfigureAwait(false);
        }

        var newest = (await PlatformDb.ReadAsync(c, null, """
            select e.version, e.edition, e.effective_from, e.expires_at, e.claims::text, e.signature, e.signing_key_id, e.licence_id
            from cp.entitlements e
            where e.tenant_id = $1 and e.version > $2
              and (e.licence_id is null or not exists (select 1 from cp.licence_revocations r where r.licence_id = e.licence_id))
            order by e.version desc limit 1
            """, r => new SignedEntitlement(new EntitlementPayload(caller.LicenceCode, r.GetInt32(0), r.GetString(1), r.GetFieldValue<DateOnly>(2),
                    r.IsDBNull(3) ? null : r.GetFieldValue<DateOnly>(3), JsonNode.Parse(r.GetString(4))!.AsObject(), r.IsDBNull(7) ? null : r.GetGuid(7)),
                r.GetString(6), r.GetFieldValue<byte[]>(5)),
            cancellationToken, tenantId.Value, asked.Version).ConfigureAwait(false)).FirstOrDefault();
        var answer = newest is null
            ? new ActivationAnswer(null, null)
            : new ActivationAnswer(newest.ToFileJson(), newest.Payload.Version);
        return await AuditedAsync(c, request, "licence_service.activation", PlatformAudit.Success,
            new { licence = caller.LicenceCode, installed = asked.Version, answered = answer.Version }, new PushRelayAnswer(200, Body: answer), cancellationToken).ConfigureAwait(false);
    }

    public async Task<PushRelayAnswer> ReportUsageAsync(PushRelayRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (NotReady() is { } notReady)
        {
            return notReady;
        }

        var now = clock.UtcNow;
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var (caller, refused) = await AuthenticateAsync(c, request, now, cancellationToken).ConfigureAwait(false);
        if (caller is null)
        {
            return refused!;
        }

        var (report, error) = LicenceServiceProtocol.ParseUsage(request.Body);
        if (report is null)
        {
            return PushRelayAnswer.Refused(400, error!);
        }

        var tenantId = await OnPremCustomerAsync(c, caller.LicenceCode, cancellationToken).ConfigureAwait(false);
        if (tenantId is null)
        {
            return await AuditedAsync(c, request, "licence_service.usage", PlatformAudit.Refused, new { licence = caller.LicenceCode },
                PushRelayAnswer.Refused(404, LicenceServiceErrors.CustomerUnknown), cancellationToken).ConfigureAwait(false);
        }

        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (meter, value) in report.Counts)
        {
            // The installation sends the month's totals as its own meters hold them; a repeat or a late report never lowers a count.
            await PlatformDb.ExecuteAsync(c, tx, """
                insert into cp.usage_meters (id, tenant_id, meter_key, period, value, as_of, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $6, $7, $6, $7)
                on conflict (tenant_id, meter_key, period) do update set value = greatest(cp.usage_meters.value, excluded.value), as_of = excluded.as_of,
                    updated_at = excluded.updated_at, updated_by = excluded.updated_by, row_version = cp.usage_meters.row_version + 1
                """, cancellationToken, Guid.CreateVersion7(now), tenantId.Value, meter, report.Period, value, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
        }

        await PlatformAudit.WriteAsync(c, tx, clock, null, "licence_service.usage", tenantId, new { licence = caller.LicenceCode, period = report.Period, meters = report.Counts.Count },
            PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PushRelayAnswer(200, Body: new UsageAnswer(report.Period, report.Counts.Count));
    }

    private sealed record Caller(Guid InstallationId, string LicenceCode);

    private sealed record KeyRow(Guid Id, byte[] PublicKey, DateTimeOffset? RevokedAt, DateTimeOffset? RetiresAt, string Code, bool Blocked);

    /// <summary>The relay's authentication of a signed request (S1.77a): headers, time window, key, signature, key state, one-use nonce.</summary>
    private async Task<(Caller? Caller, PushRelayAnswer? Refused)> AuthenticateAsync(NpgsqlConnection c, PushRelayRequest request, DateTimeOffset now, CancellationToken ct)
    {
        if (PushRelayService.Headers(request) is not { } h)
        {
            return (null, PushRelayAnswer.Refused(401, PushRelayErrors.SignatureMissing));
        }

        if (!PushRelayRules.IsFresh(h.Time, now, relay.NonceWindowSeconds!.Value))
        {
            return (null, PushRelayAnswer.Refused(401, PushRelayErrors.TimeOutsideWindow));
        }

        var key = (await PlatformDb.ReadAsync(c, null, """
            select i.id, i.public_key, i.revoked_at, i.retires_at, l.licence_code, l.status = 'blocked'
            from cp.push_relay_installations i join cp.push_relay_licences l on l.id = i.push_relay_licence_id
            where i.key_id = $1
            """, r => new KeyRow(r.GetGuid(0), r.GetFieldValue<byte[]>(1), At(r, 2), At(r, 3), r.GetString(4), r.GetBoolean(5)), ct, h.KeyId).ConfigureAwait(false)).FirstOrDefault();
        if (key is not { } k || !PushRelayProtocol.Verify(k.PublicKey, PushRelayProtocol.StringToSign(request.Method, request.Path, h.KeyId, h.Time, h.Nonce, request.Body), h.Signature))
        {
            return (null, PushRelayAnswer.Refused(401, PushRelayErrors.SignatureInvalid)); // an unknown key answers like a wrong signature (review S1.77 L9)
        }

        if (PushRelayRules.KeyRefusal(k.RevokedAt, k.RetiresAt, now) is { } keyRefusal)
        {
            return (null, PushRelayAnswer.Refused(401, keyRefusal));
        }

        // Review S1.74a2 L5 (R-1378 as amended): a licence the vendor blocked at the relay (for abuse) neither activates nor reports, as it sends nothing.
        if (k.Blocked)
        {
            return (null, PushRelayAnswer.Refused(403, PushRelayErrors.LicenceBlocked));
        }

        return await PushRelayService.UseNonceAsync(c, null, k.Id, h.Nonce, now, ct).ConfigureAwait(false)
            ? (new Caller(k.Id, k.Code), null)
            : (null, PushRelayAnswer.Refused(401, PushRelayErrors.Replayed));
    }

    /// <summary>The vendor's record of the on-premises customer of this licence code; never a SaaS customer of this control plane.</summary>
    private static Task<Guid?> OnPremCustomerAsync(NpgsqlConnection c, string code, CancellationToken ct) =>
        PlatformDb.ScalarAsync<Guid?>(c, null, "select id from cp.tenants where code = $1 and deployment_type = 'on_prem'", ct, code);

    private async Task<PushRelayAnswer> AuditedAsync(NpgsqlConnection c, PushRelayRequest request, string action, string outcome, object details, PushRelayAnswer answer,
        CancellationToken ct)
    {
        await PlatformAudit.WriteAsync(c, null, clock, null, action, null, details, outcome, request.IpAddress, request.CorrelationId, ct).ConfigureAwait(false);
        return answer;
    }

    private PushRelayAnswer? NotReady() =>
        !enabled || !relay.Enabled || relay.ConnectionString is null || relay.NonceWindowSeconds is null
            ? PushRelayAnswer.Refused(503, LicenceServiceErrors.NotConfigured)
            : null;

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new NpgsqlConnection(relay.ConnectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        return c;
    }

    private static DateTimeOffset? At(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateTimeOffset>(i);
}
