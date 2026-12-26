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
/// <c>iam.keys.rotation_days</c> after it came into use. The signing key is the operator's (<c>auth-key rotate</c>). S1.74a2 (R-1265, R-1380): on premises the
/// tenant administrator asks for a field-key rotation and a second person approves it; the page shows the current version, the rotation's state and progress
/// and, when it is finished, how many values were encrypted again and how many stay under an older version. In SaaS the page shows status only.
/// </summary>
public sealed class KeyStatusService(ITenantConnectionProvider tenant, ITenantContext context, ISecretStore secrets, IClock clock, IPermissionChecker permissions, IServiceProvider services)
    : IKeyStatus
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

        // S1.74a2: the version new values use; a rotated key came into use when its rotation switched to it.
        var index = await TenantFieldKeys.IndexAsync(secrets, context.TenantCode, cancellationToken).ConfigureAwait(false);
        var rotation = await RotationAsync(c, cancellationToken).ConfigureAwait(false);
        var fieldSince = index.Current == TenantFieldKeys.KeyVersion ? created : rotation.SwitchedAt ?? created;
        var rotatedBy = FieldKeyRotationRules.Allowed(services) ? "tenant_admin" : "operator";
        Add("field_values", "v" + index.Current.ToString(CultureInfo.InvariantCulture),
            await secrets.GetAsync(TenantFieldKeys.Reference(context.TenantCode), cancellationToken).ConfigureAwait(false) is null ? null : fieldSince, rotatedBy, index.Readable.Count);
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
        return new KeysPage(now, days, keys) { FieldKeyRotationAllowed = FieldKeyRotationRules.Allowed(services), FieldKeyRotation = rotation.View };
    }

    /// <summary>A run's error is a text key when the job itself stopped, else the words of a fault, which only the job centre shows.</summary>
    private static string KeyOf(string error) => error.StartsWith("errors.", StringComparison.Ordinal) && !error.Contains(' ', StringComparison.Ordinal) ? error : "errors.keys.rotation_stopped";

    /// <summary>The latest rotation: its held request, and the job run that request queued with the run's checkpoint (counts, versions).</summary>
    private static async Task<(FieldKeyRotationView? View, DateTimeOffset? SwitchedAt)> RotationAsync(Npgsql.NpgsqlConnection c, CancellationToken ct)
    {
        var request = (await ApiClientService.ReadAsync(c, null, """
            select id, status, requested_by, decided_by, created_at from iam.maker_checker_requests where action_type = $1 order by created_at desc limit 1
            """, r => (Id: r.GetGuid(0), Status: r.GetString(1), By: r.GetGuid(2), DecidedBy: r.IsDBNull(3) ? (Guid?)null : r.GetGuid(3), At: r.GetFieldValue<DateTimeOffset>(4)),
            ct, FieldKeyRotationNames.Kind).ConfigureAwait(false)).Cast<(Guid Id, string Status, Guid By, Guid? DecidedBy, DateTimeOffset At)?>().FirstOrDefault();
        if (request is not { } q)
        {
            return (null, null);
        }

        var run = (await ApiClientService.ReadAsync(c, null, """
            select r.status, r.progress_pct, r.checkpoint::text, r.error, r.next_attempt_at from job.runs r join job.definitions d on d.id = r.definition_id
            where d.code = $1 and r.parameters ->> 'request_id' = $2 order by r.created_at desc limit 1
            """, r => (Status: r.GetString(0), Progress: r.IsDBNull(1) ? (decimal?)null : r.GetDecimal(1), Checkpoint: r.IsDBNull(2) ? null : r.GetString(2), Error: r.IsDBNull(3) ? null : r.GetString(3),
                NextTry: r.IsDBNull(4) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(4)),
            ct, FieldKeyRotationNames.Job, q.Id.ToString("D")).ConfigureAwait(false)).Cast<(string Status, decimal? Progress, string? Checkpoint, string? Error, DateTimeOffset? NextTry)?>().FirstOrDefault();
        var state = run?.Checkpoint is { } text ? System.Text.Json.JsonSerializer.Deserialize<FieldKeyRotationJob.RotationState>(text) : null;
        var view = new FieldKeyRotationView(q.Id, q.Status, q.By, q.DecidedBy, q.At, run?.Status, run?.Progress, state?.From, state?.To, state?.Reencrypted, state?.KeptLocked,
            state?.KeptUnreadable, state?.NotCovered ?? [], run is { Status: "queued" or "failed", Error: { } error } ? KeyOf(error) : null, run is { Status: "queued" } ? run.Value.NextTry : null);
        return (view, state?.SwitchedAt);
    }
}
