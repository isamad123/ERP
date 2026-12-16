using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.Kernel.Infrastructure.Entitlements;

/// <summary>
/// The customer's own licence upload (S1.74a-r1, FR-KRN-ENT-08, ruling R-1257): runs <see cref="EntitlementApplier"/> unchanged, so a file the vendor did not sign
/// (on premises: with a key built into the release, ENT-02), a lower version, another customer's file, an expired or revoked one is refused exactly as at
/// <c>entitlement apply</c>. The control plane's host cache is cleared so the next request reads the new licence. In SaaS it is refused: the vendor applies.
/// </summary>
public sealed class LicenceUpload(ControlPlaneOptions customers, ISecretStore secrets, IClock clock, MigrationSet migrations, ITenantContext tenant, ICurrentActor actor,
    ITenantConnectionProvider connections, TenantDirectory directory) : ILicenceUpload
{
    public async Task<LicenceUploadResult> UploadAsync(string signedFile, CancellationToken cancellationToken)
    {
        if (customers.DeploymentMode != DeploymentModes.OnPrem)
        {
            throw new ArgumentException("errors.licence.vendor_managed");
        }

        // Review S1.74a2 L8 (R-1257 as amended): a UAT or sandbox copy takes its licence from the live customer; an upload there is refused plainly.
        if (!string.Equals(tenant.EnvironmentType, "production", StringComparison.Ordinal))
        {
            throw new ArgumentException("errors.licence.upload_in_copy");
        }

        SignedEntitlement file;
        try
        {
            file = SignedEntitlement.Parse(signedFile);
        }
        catch (Exception e) when (e is InvalidDataException or FormatException or System.Text.Json.JsonException or InvalidOperationException)
        {
            throw new ArgumentException("errors.licence.file_invalid", e);
        }

        string email;
        await using (var c = await IdentityDb.OpenAsync(connections.DataSource, cancellationToken).ConfigureAwait(false))
        {
            email = await IdentityDb.ScalarAsync<string>(c, null, "select coalesce(email, username) from iam.users where id = $1", cancellationToken, actor.UserId).ConfigureAwait(false) ?? actor.UserId.ToString();
        }

        EntitlementApplyResult applied;
        try
        {
            applied = await new EntitlementApplier(customers, secrets, clock, migrations).ApplyAsync(EntitlementApplier.CustomerUpload(email), tenant.TenantCode, signedFile, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw new ArgumentException("errors.licence.upload_refused", e);
        }

        directory.Invalidate(); // in force from the next request (R-1257), not after the host cache's time
        await using (var c = await IdentityDb.OpenAsync(connections.DataSource, cancellationToken).ConfigureAwait(false))
        await using (var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await CustomerLicence.RecordAsync(c, tx, LicenceEvents.Uploaded, Audit.Severities.Info, new JsonObject
            {
                ["version"] = applied.Version,
                ["status"] = applied.Status,
                ["licence_id"] = file.Payload.LicenceId?.ToString(),
                ["effective_from"] = EntitlementApplier.Day(applied.EffectiveFrom),
            }, actor.UserId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return new LicenceUploadResult(applied.Version, applied.Status, applied.EffectiveFrom, applied.ModulesInstalled);
    }
}
