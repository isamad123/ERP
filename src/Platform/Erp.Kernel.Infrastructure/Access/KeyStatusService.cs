using System.Globalization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The status of the keys that protect a customer (FR-ADM-SEC-04; slice S1.74a, R-1265): the field key of personal and salary values, the file key of stored files,
/// the signing key of sign-in tokens and the per-person audit keys. Only key ids, versions and dates are read, never key material. A key's rotation is due
/// <c>iam.keys.rotation_days</c> after it came into use. Rotation itself is the operator's (<c>auth-key rotate</c> for the signing key); rotating the field and file keys
/// from this page waits for the product owner's answer to question Q4.
/// </summary>
public sealed class KeyStatusService(ITenantConnectionProvider tenant, ITenantContext context, ISecretStore secrets, IClock clock, IPermissionChecker permissions) : IKeyStatus
{
    private const int DefaultRotationDays = 365;

    public async Task<KeysPage?> ReadAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SecurityAdminPermissions.KeysRead, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        int days;
        await using (var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            days = await AccessDb.SettingIntAsync(c, tx, KernelSettingKeys.IamKeysRotationDays, DefaultRotationDays, cancellationToken).ConfigureAwait(false);
        }

        // The customer's database and its keys are made together at provisioning; the first migration's time is when the keys came into use.
        var first = await IdentityDb.ScalarAsync<DateTime?>(c, null, "select min(created_at) from meta.schema_history", cancellationToken).ConfigureAwait(false);
        DateTimeOffset? created = first is { } f ? new DateTimeOffset(DateTime.SpecifyKind(f, DateTimeKind.Utc)) : null;
        var keys = new List<KeyStatus>();
        void Add(string purpose, string version, DateTimeOffset? since, string by, long? count = null)
        {
            var due = since?.AddDays(days);
            keys.Add(new KeyStatus(purpose, version, since, by == "not_rotated" ? null : due, due is { } d && by != "not_rotated" && d <= now, by, count));
        }

        Add("field_values", "v" + TenantFieldKeys.KeyVersion.ToString(CultureInfo.InvariantCulture),
            await secrets.GetAsync(TenantFieldKeys.Reference(context.TenantCode), cancellationToken).ConfigureAwait(false) is null ? null : created, "operator");
        Add("files", "v" + Documents.TenantFileKeys.KeyVersion.ToString(CultureInfo.InvariantCulture),
            await secrets.GetAsync(Documents.TenantFileKeys.Reference(context.TenantCode), cancellationToken).ConfigureAwait(false) is null ? null : created, "operator");
        var signing = await TokenSigningKeys.KeyIdsAsync(secrets, TokenSigningKeys.CustomerPrefix, cancellationToken).ConfigureAwait(false);
        if (signing.Count > 0)
        {
            // Key ids are tk-yyyyMMddHHmmss (auth-key rotate): the id says when the key was made.
            var since = DateTimeOffset.TryParseExact(signing[0].Replace("tk-", string.Empty, StringComparison.Ordinal), "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : (DateTimeOffset?)null;
            Add("sign_in_tokens", signing[0], since, "operator", signing.Count);
        }

        var people = await IdentityDb.ScalarAsync<long>(c, null, "select count(*) from aud.subject_keys where destroyed_at is null", cancellationToken).ConfigureAwait(false);
        Add("audit_person_keys", "per person", null, "not_rotated", people);
        return new KeysPage(now, days, keys);
    }
}
