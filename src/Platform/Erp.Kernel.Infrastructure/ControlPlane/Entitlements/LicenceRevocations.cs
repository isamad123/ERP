using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Entitlements;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

/// <summary>One revoked licence id of a signed revocation list.</summary>
public sealed record RevokedLicence(Guid LicenceId, DateTimeOffset RevokedAt);

/// <summary>What applying a revocation list did: ids added, and the customers whose licence in force is now revoked (they become read-only).</summary>
public sealed record RevocationListApplied(DateTimeOffset IssuedAt, int Listed, int Added, IReadOnlyList<string> CustomersNowReadOnly);

/// <summary>
/// Licence revocation (S1.74a-r1, FR-KRN-ENT-10, ruling R-1259). On the vendor's control plane the issuer revokes a licence id (<c>licence revoke</c>,
/// source <c>issuer</c>) and writes a signed list of every revoked id (<c>licence revocation-list</c>, signed off-line with a key of purpose
/// <c>revocation</c>; the private key is read from a file by that command only). An installation applies a list (<c>licence revocation-list apply</c>, source
/// <c>list</c>) after checking its signature: on premises against the vendor keys built into the release, in SaaS against the registered revocation keys.
/// A revoked id is refused wherever a licence file is taken (<see cref="EntitlementVerifier"/>); a licence in force on the list gives read-only use, never
/// locked and nothing deleted, with a critical security event and an alert, until a new file is applied.
/// </summary>
public sealed class LicenceRevocations(ControlPlaneOptions options, ISecretStore secrets, IClock clock)
{
    public const string RevokedEvent = Erp.Kernel.Contracts.Entitlements.LicenceEvents.Revoked;

    /// <summary>The issuer revokes one licence id (vendor side). Idempotent: a second revocation of the same id changes nothing.</summary>
    public async Task<bool> RevokeAsync(PlatformActor actor, Guid licenceId, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var now = clock.UtcNow;
        await using var cp = new NpgsqlConnection(options.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var tenantCode = await Sql.ScalarAsync<string?>(cp, tx, "select t.code from cp.entitlements e join cp.tenants t on t.id = e.tenant_id where e.licence_id = $1", cancellationToken, licenceId).ConfigureAwait(false);
        var added = await Sql.ExecuteAsync(cp, tx, """
            insert into cp.licence_revocations (id, licence_id, tenant_code, reason, revoked_at, source, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, 'issuer', $5, $6, $5, $6) on conflict (licence_id) do nothing
            """, cancellationToken, Guid.CreateVersion7(now), licenceId, tenantCode, reason.Trim(), now, actor.Id).ConfigureAwait(false);
        if (added > 0)
        {
            await PlatformAudit.WriteAsync(cp, tx, clock, actor, "licence.revoke", null, new { licence_id = licenceId, tenant_code = tenantCode, reason = reason.Trim() }, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return added > 0;
    }

    /// <summary>Every revoked id on this control plane, as the payload of a list.</summary>
    public async Task<IReadOnlyList<RevokedLicence>> RevokedAsync(CancellationToken cancellationToken)
    {
        await using var cp = new NpgsqlConnection(options.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(cp, null, "select licence_id, revoked_at from cp.licence_revocations order by revoked_at, licence_id", []);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<RevokedLicence>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new RevokedLicence(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1)));
        }

        return rows;
    }

    /// <summary>A signed list of <paramref name="revoked"/> (ECDSA P-256 / SHA-256 over the canonical JSON of the payload, like an entitlement). Issuer side, off-line.</summary>
    public static string SignList(IReadOnlyList<RevokedLicence> revoked, DateTimeOffset issuedAt, string keyId, string privateKeyPem)
    {
        ArgumentNullException.ThrowIfNull(revoked);
        var payload = ListPayload(revoked, issuedAt);
        using var key = ECDsa.Create();
        key.ImportFromPem(privateKeyPem);
        var signature = key.SignData(CanonicalJson.Bytes(payload), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new JsonObject { ["payload"] = payload, ["key_id"] = keyId, ["signature"] = Convert.ToBase64String(signature) }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonObject ListPayload(IReadOnlyList<RevokedLicence> revoked, DateTimeOffset issuedAt) => new()
    {
        ["kind"] = "licence_revocations",
        ["issued_at"] = issuedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        ["revoked"] = new JsonArray([.. revoked.OrderBy(r => r.LicenceId).Select(r => (JsonNode)new JsonObject
        {
            ["licence_id"] = r.LicenceId.ToString(),
            ["revoked_at"] = r.RevokedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        })]),
    };

    /// <summary>
    /// Verifies and applies a signed list on this installation (customer side). The signing key must be a revocation key: built into the release on premises,
    /// registered in <c>cp.signing_keys</c> (purpose <c>revocation</c>, not revoked) in SaaS. Every listed id is recorded once; a customer whose licence in force
    /// is listed gets a critical security event and an alert, and reads as read-only from the next request.
    /// </summary>
    public async Task<RevocationListApplied> ApplyListAsync(string signedJson, CancellationToken cancellationToken)
    {
        var root = JsonNode.Parse(signedJson) as JsonObject ?? throw new InvalidDataException("A revocation list is a JSON object.");
        var payload = root["payload"] as JsonObject ?? throw new InvalidDataException("The revocation list has no payload.");
        var keyId = root["key_id"]?.GetValue<string>() ?? throw new InvalidDataException("The revocation list has no key_id.");
        var signature = Convert.FromBase64String(root["signature"]?.GetValue<string>() ?? throw new InvalidDataException("The revocation list has no signature."));
        if (payload["kind"]?.GetValue<string>() != "licence_revocations")
        {
            throw new InvalidDataException("This file is not a licence revocation list.");
        }

        var issuedAt = DateTimeOffset.Parse(payload["issued_at"]?.GetValue<string>() ?? throw new InvalidDataException("The revocation list has no issue time."), CultureInfo.InvariantCulture);
        var listed = (payload["revoked"] as JsonArray ?? throw new InvalidDataException("The revocation list has no revoked list."))
            .Select(r => new RevokedLicence(Guid.Parse(r!["licence_id"]!.GetValue<string>()), DateTimeOffset.Parse(r["revoked_at"]!.GetValue<string>(), CultureInfo.InvariantCulture)))
            .ToList();

        await using var cp = new NpgsqlConnection(options.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
        var publicKey = await RevocationKeyAsync(cp, keyId, cancellationToken).ConfigureAwait(false);
        using (var key = ECDsa.Create())
        {
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            if (!key.VerifyData(CanonicalJson.Bytes(payload), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                throw new InvalidOperationException("The revocation list's signature is not valid (the file was changed after signing, or signed with another key).");
            }
        }

        var now = clock.UtcNow;
        var added = 0;
        await using (var tx = await cp.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (var r in listed)
            {
                added += await Sql.ExecuteAsync(cp, tx, """
                    insert into cp.licence_revocations (id, licence_id, reason, revoked_at, source, list_issued_at, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, 'revocation list', $3, 'list', $4, $5, $6, $5, $6) on conflict (licence_id) do nothing
                    """, cancellationToken, Guid.CreateVersion7(now), r.LicenceId, r.RevokedAt, issuedAt, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var hit = new List<string>();
        foreach (var code in await RevokedInForceAsync(cp, cancellationToken).ConfigureAwait(false))
        {
            if (await RecordRevokedAsync(cp, code, now, cancellationToken).ConfigureAwait(false))
            {
                hit.Add(code);
            }
        }

        return new RevocationListApplied(issuedAt, listed.Count, added, hit);
    }

    private async Task<byte[]> RevocationKeyAsync(NpgsqlConnection cp, string keyId, CancellationToken cancellationToken)
    {
        if (options.LicenceTrust is { } trust)
        {
            return trust.PublicKey(keyId, "revocation")
                ?? throw new InvalidOperationException($"Key '{keyId}' is not a revocation key built into this release; on premises no other key is accepted.");
        }

        await using var command = Sql.Command(cp, null, "select public_key, revoked_at from cp.signing_keys where key_id = $1 and purpose = 'revocation'", [keyId]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Key '{keyId}' is not a registered revocation key.");
        }

        return reader.IsDBNull(1) ? reader.GetFieldValue<byte[]>(0) : throw new InvalidOperationException($"Revocation key '{keyId}' was revoked.");
    }

    /// <summary>Customers whose current entitlement's licence id is revoked.</summary>
    private static async Task<IReadOnlyList<string>> RevokedInForceAsync(NpgsqlConnection cp, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(cp, null, """
            select distinct t.code from cp.entitlements e join cp.tenants t on t.id = e.tenant_id
            join cp.licence_revocations r on r.licence_id = e.licence_id
            where e.status not in ('superseded', 'scheduled') and t.status in ('active', 'suspended', 'offboarding') order by t.code
            """, []);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var codes = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            codes.Add(reader.GetString(0));
        }

        return codes;
    }

    /// <summary>The critical security event and its alert in the customer database, once per licence id.</summary>
    private async Task<bool> RecordRevokedAsync(NpgsqlConnection cp, string code, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tenant = await TenantDirectory.FindByCodeAsync(cp, code, cancellationToken).ConfigureAwait(false);
        var revoked = tenant?.Entitlements.FirstOrDefault(e => e.Revoked && !e.IsScheduled);
        if (tenant is null || revoked?.LicenceId is not { } licenceId)
        {
            return false;
        }

        await using var customer = await TenantProvisioner.OpenTenantAsync(secrets, tenant, TenantLogins.Owner, cancellationToken).ConfigureAwait(false);
        await using var tx = await customer.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await CustomerLicence.LockCopyAsync(customer, tx, cancellationToken).ConfigureAwait(false);
        var already = await Identity.IdentityDb.ScalarAsync<bool>(customer, tx,
            "select exists (select 1 from aud.security_events where event_type = $1 and details ->> 'licence_id' = $2)", cancellationToken, RevokedEvent, licenceId.ToString()).ConfigureAwait(false);
        if (!already)
        {
            var eventId = await CustomerLicence.RecordAsync(customer, tx, RevokedEvent, Erp.Kernel.Infrastructure.Audit.Severities.Critical, new JsonObject
            {
                ["licence_id"] = licenceId.ToString(),
                ["version"] = revoked.Version,
                ["to"] = Erp.Kernel.Domain.Entitlements.LicenceStates.ReadOnly,
            }, BaselineSeed.SystemUserId, now, cancellationToken).ConfigureAwait(false);
            await Jobs.OpsAlerts.RaiseAsync(customer, tx, AlertKinds.AuditCritical, $"{AlertKinds.AuditCritical}:{eventId}", Jobs.OpsAlerts.Critical,
                new { security_event_id = eventId, event_type = RevokedEvent, severity = Jobs.OpsAlerts.Critical, occurred_at = now }, null, now, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return !already;
    }

    /// <summary>Marks a signing key revoked (vendor side, <c>signing-key revoke</c>): every file it signed is refused from then on.</summary>
    public async Task<bool> RevokeKeyAsync(PlatformActor actor, string keyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var now = clock.UtcNow;
        await using var cp = new NpgsqlConnection(options.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var changed = await Sql.ExecuteAsync(cp, tx, """
            update cp.signing_keys set revoked_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1 where key_id = $1 and revoked_at is null
            """, cancellationToken, keyId, now, actor.Id).ConfigureAwait(false);
        if (changed > 0)
        {
            await PlatformAudit.WriteAsync(cp, tx, clock, actor, "signing_key.revoke", null, new { key_id = keyId }, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed > 0;
    }
}
