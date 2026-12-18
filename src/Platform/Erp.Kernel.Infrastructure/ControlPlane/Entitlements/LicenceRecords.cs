using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

/// <summary>What <c>licence record</c> did: the customer record made or found, the version stored, or that the same file was already there.</summary>
public sealed record LicenceRecordResult(string Code, bool CustomerAdded, int Version, string Status, bool AlreadyRecorded);

/// <summary>
/// The vendor's record of an on-premises customer's licences (review S1.74a2 M2, R-1387). The vendor's control plane runs as SaaS and never provisions or applies an
/// on-premises licence (a SaaS customer's rules, R-1253); this records the issued file only: a customer row of deployment type <c>on_prem</c> with no database, and the
/// signed file verified with the vendor's own keys exactly as an apply verifies it. The licence service (ENT-11) then serves the newest such file to the installation,
/// counts its usage reports against it, and <c>licence revoke</c> can name the customer. A SaaS customer's code is refused; a lower version than the one recorded is
/// refused; the same file again changes nothing. Written to the platform audit.
/// </summary>
public sealed class LicenceRecords(ControlPlaneOptions options, IClock clock)
{
    public async Task<LicenceRecordResult> RecordAsync(PlatformActor actor, string code, string? name, string? country, string? region, string? size, string signedJson,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var file = SignedEntitlement.Parse(signedJson);
        if (!string.Equals(file.Payload.Tenant, code, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The file is for customer {file.Payload.Tenant}, not {code}.");
        }

        if (file.Payload.Claims["deployment"]?.GetValue<string>() != DeploymentModes.OnPrem)
        {
            throw new InvalidOperationException("Only an on-premises licence (deployment on_prem) is recorded this way; a SaaS customer's licence is applied.");
        }

        var now = clock.UtcNow;
        await using var cp = new NpgsqlConnection(options.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // The vendor's keys verify it (registered, valid, not revoked), as at apply.
        await EntitlementVerifier.VerifyAsync(cp, tx, file, now, cancellationToken).ConfigureAwait(false);
        if (file.Payload.LicenceId is { } licenceId && await Sql.ScalarAsync<bool>(cp, tx, "select exists (select 1 from cp.licence_revocations where licence_id = $1)", cancellationToken,
                licenceId).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Licence {licenceId} is revoked.");
        }

        await Sql.ExecuteAsync(cp, tx, "select pg_advisory_xact_lock(hashtext('licence.record:' || $1))", cancellationToken, code).ConfigureAwait(false);
        var existing = (await PlatformDb.ReadAsync(cp, tx, "select id, deployment_type from cp.tenants where code = $1", r => (Id: r.GetGuid(0), Deployment: r.GetString(1)), cancellationToken, code)
            .ConfigureAwait(false)).Cast<(Guid Id, string Deployment)?>().FirstOrDefault();
        var added = false;
        Guid tenantId;
        if (existing is { } row)
        {
            if (row.Deployment != DeploymentModes.OnPrem)
            {
                throw new InvalidOperationException($"Customer {code} is a SaaS customer of this control plane; its licence is applied, not recorded.");
            }

            tenantId = row.Id;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(name) || country is not { Length: 2 } || string.IsNullOrWhiteSpace(region) || size is not ("micro" or "sme" or "mid" or "enterprise"))
            {
                throw new ArgumentException("A first record of a customer needs --name, --country (two letters), --region and --size (micro, sme, mid or enterprise).");
            }

            tenantId = Guid.CreateVersion7(now);
            await Sql.ExecuteAsync(cp, tx, """
                insert into cp.tenants (id, code, name, region_code, deployment_type, country_code, size_profile, legal_hold, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, 'on_prem', $5, $6, false, 'active', $7, $8, $7, $8)
                """, cancellationToken, tenantId, code, name.Trim(), region.Trim(), country.ToUpperInvariant(), size, now, actor.Id).ConfigureAwait(false);
            added = true;
        }

        var newest = await Sql.ScalarAsync<int?>(cp, tx, "select max(version) from cp.entitlements where tenant_id = $1", cancellationToken, tenantId).ConfigureAwait(false);
        if (newest is { } recorded && file.Payload.Version <= recorded)
        {
            var same = await Sql.ScalarAsync<bool>(cp, tx, "select exists (select 1 from cp.entitlements where tenant_id = $1 and version = $2 and signature = $3)", cancellationToken,
                tenantId, file.Payload.Version, file.Signature).ConfigureAwait(false);
            if (!same)
            {
                throw new InvalidOperationException($"Version {file.Payload.Version} is not newer than the recorded version {recorded}.");
            }

            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new LicenceRecordResult(code, false, file.Payload.Version, "unchanged", true);
        }

        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var status = file.Payload.EffectiveFrom > today ? "scheduled" : "active";
        if (status == "active")
        {
            await Sql.ExecuteAsync(cp, tx, """
                update cp.entitlements set status = 'superseded', state_since = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1
                where tenant_id = $1 and status not in ('superseded', 'scheduled')
                """, cancellationToken, tenantId, now, actor.Id).ConfigureAwait(false);
        }

        await Sql.ExecuteAsync(cp, tx, """
            insert into cp.entitlements (id, tenant_id, version, edition, claims, signature, signing_key_id, effective_from, expires_at, state_since, status, created_at, created_by, updated_at, updated_by, licence_id)
            values ($1, $2, $3, $4, $5::jsonb, $6, $7, $8, $9, $10, $11, $10, $12, $10, $12, $13)
            """, cancellationToken, Guid.CreateVersion7(now), tenantId, file.Payload.Version, file.Payload.Edition, file.Payload.Claims.ToJsonString(), file.Signature, file.KeyId,
            file.Payload.EffectiveFrom, file.Payload.ExpiresAt, now, status, actor.Id, file.Payload.LicenceId).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(cp, tx, clock, actor.Id, "licence.recorded", tenantId,
            new { code, version = file.Payload.Version, licence_id = file.Payload.LicenceId, customer_added = added, status }, PlatformAudit.Success, null, null, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new LicenceRecordResult(code, added, file.Payload.Version, status, false);
    }
}
