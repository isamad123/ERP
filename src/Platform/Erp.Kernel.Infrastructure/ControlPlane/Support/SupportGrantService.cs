using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Settings;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Support;

/// <summary>
/// The vendor's side of support grants (slice S1.63b, Build item 10; FR-KRN-TEN-12, FR-ADM-PLT-09, finding 7): a support person asks a customer for read-only access
/// to named areas (<c>configuration</c> and installed modules) of one of its databases, for at most the customer's <c>iam.support.grant_max_hours</c>, with a
/// reason. The request is a control-plane row and, written from the control plane's signed instruction, a copy in the customer's database that its administrators
/// approve, reject or revoke there (never the vendor). An approved grant is opened by the person who asked for a support token of at most 30 minutes that only
/// the customer's host accepts and only together with the support gate. Every step is in the platform audit and in the customer's audit log.
/// </summary>
public sealed class SupportGrantService(ControlPlaneOptions options, ISecretStore secrets, IClock clock, TokenSigningKeys consoleKeys, JwtAccessTokenIssuer tokens) : IPlatformSupport
{
    /// <summary>Areas a grant may name besides installed modules.</summary>
    public static readonly IReadOnlyList<string> FixedAreas = [SupportGrantCodes.Configuration];

    public async Task<IReadOnlyList<PlatformSupportGrantRow>> ListAsync(PlatformCaller caller, string? customerCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var rows = await PlatformDb.ReadAsync(c, null, Select + " where ($1::text is null or t.code = $1) order by g.requested_at desc limit 500", Row, cancellationToken, customerCode?.Trim().ToLowerInvariant()).ConfigureAwait(false);
        return [.. rows.Select(Shown)];
    }

    public async Task<PlatformSupportResult> RequestAsync(PlatformCaller caller, string customerCode, PlatformSupportBody body, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(request);
        var code = customerCode.Trim().ToLowerInvariant();
        var env = string.IsNullOrWhiteSpace(body.Environment) ? EnvironmentTypes.Production : body.Environment.Trim().ToLowerInvariant();
        var runtime = EnvironmentCodes.Of(code, env);
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var tenant = env is EnvironmentTypes.Production or EnvironmentTypes.Uat or EnvironmentTypes.Sandbox ? await TenantDirectory.FindByCodeAsync(c, runtime, cancellationToken).ConfigureAwait(false) : null;
        if (tenant is null || tenant.Status != "active" || tenant.DatabaseStatus != "ready")
        {
            await AuditAsync(c, caller, "platform.support.request", tenant?.TenantId, new { code = runtime, error = PlatformErrors.TenantUnknown }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return new PlatformSupportResult(false, NotFound: true);
        }

        var areas = (body.Areas ?? []).Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var reason = body.Reason?.Trim();
        var minutes = body.DurationMinutes ?? 0;
        var error = areas.Count == 0 || areas.Any(a => !FixedAreas.Contains(a) && !tenant.InstalledModules.Contains(a)) || string.IsNullOrEmpty(reason) || reason.Length > 500 || minutes < 15
            ? PlatformSupportErrors.Invalid
            : null;
        int maxHours = 0;
        if (error is null)
        {
            try
            {
                maxHours = await MaxHoursAsync(tenant, cancellationToken).ConfigureAwait(false);
            }
            catch (NpgsqlException)
            {
                error = PlatformSupportErrors.Unreachable;
            }
        }

        if (error is null && minutes > maxHours * 60)
        {
            error = PlatformSupportErrors.TooLong;
        }

        if (error is not null)
        {
            await AuditAsync(c, caller, "platform.support.request", tenant.TenantId, new { code = runtime, areas, minutes, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return new PlatformSupportResult(false, Error: error);
        }

        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        var instruction = SupportInstructions.Sign(consoleKeys, id, runtime, caller.UserId, caller.DisplayName, areas, reason!, minutes, now);

        // The customer's copy first (its database may be down: then nothing is recorded anywhere), then the control-plane row.
        await using (var customer = await TenantProvisioner.OpenTenantAsync(secrets, tenant, TenantLogins.ReadWrite, cancellationToken).ConfigureAwait(false))
        await using (var tx = await customer.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await Sql.ExecuteAsync(customer, tx, """
                insert into iam.support_grant_mirrors (id, grant_ref, platform_user_ref, platform_user_name, scope, reason, duration_minutes, requested_at, instruction, status,
                    created_at, created_by, updated_at, updated_by)
                values ($1, $1, $2, $3, $4, $5, $6, $7, $8, 'requested', $7, $9, $7, $9)
                """, cancellationToken, id, caller.UserId.ToString(), caller.DisplayName, new JsonPayload(JsonSerializer.Serialize(new { areas })), reason, minutes, now, instruction,
                BaselineSeed.SystemUserId).ConfigureAwait(false);
            var recipients = await Identity.DeviceWipeReminderJob.HoldersAsync(customer, tx, SupportGrantPermissions.Decide, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
            await IdentityDb.RaiseAsync(customer, tx, SupportGrantCodes.EventRequested, id, BaselineSeed.SystemUserId, now,
                new { recipients, grant_id = id, vendor = caller.DisplayName, reason, hours = Hours(minutes), areas = string.Join(", ", areas) }, cancellationToken, "iam.support_grant").ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await Sql.ExecuteAsync(c, tx, """
                insert into cp.support_grants (id, tenant_id, tenant_database_id, platform_user_id, scope, reason, duration_minutes, requested_at, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $8, 'requested', $8, $4, $8, $4)
                """, cancellationToken, id, tenant.TenantId, tenant.TenantDatabaseId, caller.UserId, new JsonPayload(JsonSerializer.Serialize(new { areas })), reason, minutes, now).ConfigureAwait(false);
            await AuditAsync(c, caller, "platform.support.request", tenant.TenantId, new { code = runtime, grant = id, areas, minutes }, PlatformAudit.Success, request, cancellationToken, tx).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return new PlatformSupportResult(true, Grant: await OneAsync(c, id, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PlatformSupportResult> OpenAsync(PlatformCaller caller, Guid grantId, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var grant = await OneAsync(c, grantId, cancellationToken).ConfigureAwait(false);
        if (grant is null)
        {
            return new PlatformSupportResult(false, NotFound: true);
        }

        var now = clock.UtcNow;
        var error = grant.PlatformUserId != caller.UserId ? PlatformSupportErrors.NotYours
            : grant.Status != "approved" || grant.RevokedAt is not null || grant.ExpiresAt is not { } ends || ends <= now ? PlatformSupportErrors.NotApproved
            : null;
        var tenantId = await PlatformDb.ScalarAsync<Guid>(c, null, "select tenant_id from cp.support_grants where id = $1", cancellationToken, grantId).ConfigureAwait(false);
        if (error is not null)
        {
            await AuditAsync(c, caller, "platform.support.open", tenantId, new { grant = grantId, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return new PlatformSupportResult(false, Error: error);
        }

        var host = await TenantHosts.PrimaryAsync(options, grant.Code, cancellationToken).ConfigureAwait(false);
        if (host is null)
        {
            return new PlatformSupportResult(false, Error: PlatformSupportErrors.Unreachable);
        }

        var (token, expires) = tokens.IssueSupport(grantId, grant.Code, now, grant.ExpiresAt!.Value);
        await AuditAsync(c, caller, "platform.support.open", tenantId, new { grant = grantId, code = grant.Code, until = expires }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        return new PlatformSupportResult(true, Grant: grant, Token: new PlatformSupportToken(token, host, expires));
    }

    public async Task<PlatformSupportResult> WithdrawAsync(PlatformCaller caller, Guid grantId, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var grant = await OneAsync(c, grantId, cancellationToken).ConfigureAwait(false);
        if (grant is null)
        {
            return new PlatformSupportResult(false, NotFound: true);
        }

        var tenantId = await PlatformDb.ScalarAsync<Guid>(c, null, "select tenant_id from cp.support_grants where id = $1", cancellationToken, grantId).ConfigureAwait(false);
        if (grant.PlatformUserId != caller.UserId || grant.Status is not ("requested" or "approved"))
        {
            var error = grant.PlatformUserId != caller.UserId ? PlatformSupportErrors.NotYours : PlatformSupportErrors.State;
            await AuditAsync(c, caller, "platform.support.withdraw", tenantId, new { grant = grantId, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return new PlatformSupportResult(false, Error: error);
        }

        var now = clock.UtcNow;
        await Sql.ExecuteAsync(c, null, """
            update cp.support_grants set status = 'withdrawn', revoked_at = $2, revoked_by = $3, updated_at = $2, updated_by = $4, row_version = row_version + 1
            where id = $1 and status in ('requested', 'approved')
            """, cancellationToken, grantId, now, "platform:" + caller.UserId, caller.UserId).ConfigureAwait(false);
        await AuditAsync(c, caller, "platform.support.withdraw", tenantId, new { grant = grantId }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);

        // The customer's copy follows; the control plane already decides (a request under the grant is refused from now on).
        if (await TenantDirectory.FindByCodeAsync(c, grant.Code, cancellationToken).ConfigureAwait(false) is { } tenant)
        {
            try
            {
                await using var customer = await TenantProvisioner.OpenTenantAsync(secrets, tenant, TenantLogins.ReadWrite, cancellationToken).ConfigureAwait(false);
                await Sql.ExecuteAsync(customer, null, """
                    update iam.support_grant_mirrors set status = 'withdrawn', revoked_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1
                    where grant_ref = $1 and status in ('requested', 'approved')
                    """, cancellationToken, grantId, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
            }
            catch (NpgsqlException)
            {
                // The customer's copy says "approved" until its reminder job sees the control plane's answer; the gate already refuses.
            }
        }

        return new PlatformSupportResult(true, Grant: await OneAsync(c, grantId, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The customer's longest grant (<c>iam.support.grant_max_hours</c>; 8 hours when the setting cannot be read as a number).</summary>
    private async Task<int> MaxHoursAsync(ResolvedTenant tenant, CancellationToken ct)
    {
        await using var customer = await TenantProvisioner.OpenTenantAsync(secrets, tenant, TenantLogins.ReadWrite, ct).ConfigureAwait(false);
        var values = await SettingsStore.ResolveAsync(customer, null, [KernelSettingKeys.IamSupportGrantMaxHours], null, null, DateOnly.FromDateTime(clock.UtcNow.UtcDateTime), ct).ConfigureAwait(false);
        return values.TryGetValue(KernelSettingKeys.IamSupportGrantMaxHours, out var v) && v.Value.ValueKind == JsonValueKind.Number && v.Value.TryGetInt32(out var hours) && hours > 0 ? hours : 8;
    }

    private static string Hours(int minutes) => (minutes / 60m).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private Task AuditAsync(NpgsqlConnection c, PlatformCaller caller, string action, Guid? tenantId, object details, string outcome, PlatformRequestInfo request, CancellationToken ct, NpgsqlTransaction? tx = null) =>
        PlatformAudit.WriteAsync(c, tx, clock, caller.UserId, action, tenantId, details, outcome, request.IpAddress, request.CorrelationId, ct);

    private const string Select = """
        select g.id, t.code, case when d.env_type = 'production' then t.code else t.code || '-' || d.env_type end, d.env_type, g.platform_user_id, u.display_name,
               g.scope::text, g.reason, g.duration_minutes, g.requested_at, g.status, g.decided_at, g.expires_at, g.revoked_at, g.last_used_at
        from cp.support_grants g join cp.tenants t on t.id = g.tenant_id join cp.tenant_databases d on d.id = g.tenant_database_id
        join cp.platform_users u on u.id = g.platform_user_id
        """;

    private async Task<PlatformSupportGrantRow?> OneAsync(NpgsqlConnection c, Guid id, CancellationToken ct) =>
        (await PlatformDb.ReadAsync(c, null, Select + " where g.id = $1", Row, ct, id).ConfigureAwait(false)).Select(Shown).FirstOrDefault();

    /// <summary>An approved grant past its end shows as <c>expired</c> on the injected clock (the reminder job also marks the row; R-765).</summary>
    private PlatformSupportGrantRow Shown(PlatformSupportGrantRow row) =>
        row.Status == "approved" && row.ExpiresAt is { } end && end <= clock.UtcNow ? row with { Status = "expired" } : row;

    private static PlatformSupportGrantRow Row(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetGuid(4), r.GetString(5), Areas(r.GetString(6)), r.GetString(7), r.GetInt32(8),
        r.GetFieldValue<DateTimeOffset>(9), r.GetString(10), r.IsDBNull(11) ? null : r.GetFieldValue<DateTimeOffset>(11), r.IsDBNull(12) ? null : r.GetFieldValue<DateTimeOffset>(12),
        r.IsDBNull(13) ? null : r.GetFieldValue<DateTimeOffset>(13), r.IsDBNull(14) ? null : r.GetFieldValue<DateTimeOffset>(14));

    /// <summary>The areas of a stored scope (<c>{areas: [...]}</c>).</summary>
    public static IReadOnlyList<string> Areas(string scope)
    {
        using var document = JsonDocument.Parse(scope);
        return document.RootElement.TryGetProperty("areas", out var areas) && areas.ValueKind == JsonValueKind.Array
            ? [.. areas.EnumerateArray().Select(a => a.GetString() ?? string.Empty).Where(a => a.Length > 0)]
            : [];
    }
}
