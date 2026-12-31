using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using DeviceAccess = Erp.Kernel.Application.Generated.Iam.DeviceAccess;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Domain.Identity;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// The device registry's services (slice S1.61a Build items 1, 2 and 4): a person's own phones, the administrators' list (data scope of
/// <c>iam.devices.read</c>, field classes of <c>model</c> and <c>risk_signals</c>), trust (held for a second person while
/// <c>iam.device.trust_needs_second_person</c> is on; never one's own phone, FR-XM-32), block and revoke with the wipe command.
/// </summary>
public sealed class DeviceService(
    ITenantConnectionProvider database,
    KernelDbContext db,
    IDataScopeFilter scopes,
    IFieldAccess fields,
    IPermissionChecker permissions,
    IHeldChanges held,
    ICurrentActor actor,
    IClock clock) : IDeviceService
{
    private const int MaxLimit = 200;

    public async Task<IReadOnlyList<DeviceView>> ListMineAsync(Guid userId, Guid? currentDeviceId, CancellationToken cancellationToken)
    {
        var rows = await db.Set<Domain.Generated.Iam.Device>().AsNoTracking().Where(d => d.UserId == userId)
            .OrderByDescending(d => d.LastSeenAt).ThenBy(d => d.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(d => View(d, null, d.Id == currentDeviceId, null, FieldAccessMap.Unrestricted(DeviceAccess.Fields)))];
    }

    public async Task<bool> RevokeMineAsync(Guid userId, Guid deviceId, string? reason, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select 1 from iam.users where id = $1 for update", cancellationToken, userId).ConfigureAwait(false);
        await MobileDevices.LockTrustRequestsAsync(c, tx, userId, cancellationToken).ConfigureAwait(false);
        var device = await MobileDevices.FindAsync(c, tx, "id = $1 and user_id = $2", cancellationToken, deviceId, userId).ConfigureAwait(false);
        if (device is null || !await MobileDevices.RevokeAsync(c, tx, device, Reason(reason) ?? "self_revoked", userId, now, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<DevicePage> ListAsync(DeviceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        await RequireAsync(DevicePermissions.Read, cancellationToken).ConfigureAwait(false);
        var limit = Math.Clamp(filter.Limit, 1, MaxLimit);
        var query = await scopes.ApplyAsync(db.Set<Domain.Generated.Iam.Device>().AsNoTracking(), DeviceAccess.Scope, "read", null, cancellationToken).ConfigureAwait(false);
        if (filter.UserId is { } user)
        {
            query = query.Where(d => d.UserId == user);
        }

        if (filter.TrustState is { Length: > 0 } state)
        {
            query = query.Where(d => d.TrustState == state);
        }

        if (filter.Flagged == true)
        {
            query = query.Where(d => d.RiskFlaggedAt != null);
        }

        if (filter.WipeUnconfirmed == true)
        {
            query = query.Where(d => d.WipeRequestedAt != null && d.WipeConfirmedAt == null);
        }

        if (filter.After is { } after)
        {
            query = query.Where(d => d.Id.CompareTo(after) > 0);
        }

        var rows = await query.OrderBy(d => d.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        var page = rows.Take(limit).ToList();
        var access = await fields.ForEveryRowAsync(DeviceAccess.Fields, true, "read", null, cancellationToken).ConfigureAwait(false);
        var names = await NamesAsync(page.Select(d => d.UserId).Distinct().ToArray(), cancellationToken).ConfigureAwait(false);
        var pending = await PendingTrustAsync(page.Select(d => d.Id), cancellationToken).ConfigureAwait(false);
        return new DevicePage([.. page.Select(d => View(d, names.GetValueOrDefault(d.UserId), false, pending.GetValueOrDefault(d.Id), access))], rows.Count > limit ? page[^1].Id : null);
    }

    public async Task<DeviceView> GetAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        await RequireAsync(DevicePermissions.Read, cancellationToken).ConfigureAwait(false);
        var row = await InScopeAsync(deviceId, "read", cancellationToken).ConfigureAwait(false);
        var access = await fields.ForEveryRowAsync(DeviceAccess.Fields, true, "read", null, cancellationToken).ConfigureAwait(false);
        var names = await NamesAsync([row.UserId], cancellationToken).ConfigureAwait(false);
        var pending = await PendingTrustAsync([row.Id], cancellationToken).ConfigureAwait(false);
        return View(row, names.GetValueOrDefault(row.UserId), false, pending.GetValueOrDefault(row.Id), access);
    }

    public Task<DeviceDecision> TrustAsync(Guid deviceId, string? reason, CancellationToken cancellationToken) =>
        DecideAsync(deviceId, reason, async (c, tx, device, by, now, why) =>
        {
            if (!DeviceRules.MayTrust(device.TrustState))
            {
                throw new DeviceRequestException(400, DeviceRefusals.NotAllowed);
            }

            if (device.UserId == by)
            {
                throw new DeviceRequestException(403, DeviceRefusals.OwnDevice); // nobody trusts their own phone (FR-XM-32)
            }

            var settings = await DeviceSettings.ReadAsync(c, tx, null, now, cancellationToken).ConfigureAwait(false);
            if (settings.TrustNeedsSecondPerson)
            {
                var payload = new JsonObject { ["deviceId"] = device.Id.ToString(), ["reason"] = why };
                var request = await held.SubmitAsync(new HeldChangeRequest(MobileCodes.HeldTrust, "iam.devices", device.Id, payload.ToJsonString(), why), tx, cancellationToken).ConfigureAwait(false);
                return new DeviceDecision(false, request);
            }

            await MobileDevices.TrustAsync(c, tx, device, why, by, now, cancellationToken).ConfigureAwait(false);
            return DeviceDecision.Applied;
        }, cancellationToken);

    public Task<DeviceDecision> BlockAsync(Guid deviceId, string? reason, CancellationToken cancellationToken) =>
        DecideAsync(deviceId, reason, async (c, tx, device, by, now, why) =>
        {
            if (!DeviceRules.MayBlock(device.TrustState))
            {
                throw new DeviceRequestException(400, DeviceRefusals.NotAllowed);
            }

            await MobileDevices.BlockAsync(c, tx, device, why, by, now, cancellationToken).ConfigureAwait(false);
            return DeviceDecision.Applied;
        }, cancellationToken);

    public Task<DeviceDecision> RevokeAsync(Guid deviceId, string? reason, CancellationToken cancellationToken) =>
        DecideAsync(deviceId, reason, async (c, tx, device, by, now, why) =>
            await MobileDevices.RevokeAsync(c, tx, device, why, by, now, cancellationToken).ConfigureAwait(false)
                ? DeviceDecision.Applied
                : throw new DeviceRequestException(400, DeviceRefusals.NotAllowed), cancellationToken);

    /// <summary>An administrator's decision: permission, a reason, the phone inside the caller's scope for <c>manage</c>, locked in one transaction with its owner.</summary>
    private async Task<DeviceDecision> DecideAsync(Guid deviceId, string? reason, Func<NpgsqlConnection, NpgsqlTransaction, DeviceRow, Guid, DateTimeOffset, string, Task<DeviceDecision>> action, CancellationToken cancellationToken)
    {
        await RequireAsync(DevicePermissions.Manage, cancellationToken).ConfigureAwait(false);
        var why = Reason(reason) ?? throw new DeviceRequestException(400, DeviceRefusals.ReasonRequired);
        var row = await InScopeAsync(deviceId, "manage", cancellationToken).ConfigureAwait(false);
        try
        {
            return await DecideOnceAsync(row, why, action, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected)
        {
            return await DecideOnceAsync(row, why, action, cancellationToken).ConfigureAwait(false); // nothing was changed; another decision about the phone is through by now (R-3772)
        }
    }

    private async Task<DeviceDecision> DecideOnceAsync(Domain.Generated.Iam.Device row, string why, Func<NpgsqlConnection, NpgsqlTransaction, DeviceRow, Guid, DateTimeOffset, string, Task<DeviceDecision>> action,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var by = actor.UserId;
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select 1 from iam.users where id = $1 for update", cancellationToken, row.UserId).ConfigureAwait(false);
        await MobileDevices.LockTrustRequestsAsync(c, tx, row.UserId, cancellationToken).ConfigureAwait(false);
        var device = await MobileDevices.FindAsync(c, tx, "id = $1", cancellationToken, row.Id).ConfigureAwait(false)
            ?? throw new DeviceRequestException(404, DeviceRequestException.NotFound);
        var decision = await action(c, tx, device, by, now, why).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return decision;
    }

    private async Task<Domain.Generated.Iam.Device> InScopeAsync(Guid deviceId, string action, CancellationToken cancellationToken)
    {
        var query = await scopes.ApplyAsync(db.Set<Domain.Generated.Iam.Device>().AsNoTracking(), DeviceAccess.Scope, action, null, cancellationToken).ConfigureAwait(false);
        return await query.FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken).ConfigureAwait(false)
            ?? throw new DeviceRequestException(404, DeviceRequestException.NotFound);
    }

    private async Task RequireAsync(string permission, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(permission, cancellationToken).ConfigureAwait(false))
        {
            throw new DeviceRequestException(403, "errors.access.forbidden");
        }
    }

    private async Task<Dictionary<Guid, string>> NamesAsync(Guid[] users, CancellationToken cancellationToken) =>
        await db.Set<Domain.Generated.Iam.User>().AsNoTracking().Where(u => users.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken).ConfigureAwait(false);

    /// <summary>The trust requests still waiting for a second person, per phone (no content, R-233).</summary>
    private async Task<Dictionary<Guid, Guid?>> PendingTrustAsync(IEnumerable<Guid> devices, CancellationToken cancellationToken)
    {
        var found = new Dictionary<Guid, Guid?>(); // nullable: a phone without a request must answer null, never the empty id (R-3440)
        foreach (var id in devices)
        {
            var waiting = await held.PendingAsync(MobileCodes.HeldTrust, id, cancellationToken).ConfigureAwait(false);
            if (waiting.Count > 0)
            {
                found[id] = waiting[0].RequestId;
            }
        }

        return found;
    }

    internal static DeviceView View(Domain.Generated.Iam.Device d, string? userName, bool current, Guid? pending, FieldAccessMap access)
    {
        var signals = d.RiskSignals.RootElement.ValueKind == JsonValueKind.Object
            ? d.RiskSignals.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.True).Select(p => p.Name).Order(StringComparer.Ordinal).ToList()
            : [];
        var model = access.Of("model") switch
        {
            FieldAccessLevel.Hidden => null,
            FieldAccessLevel.Masked => d.Model is { Length: > 4 } m ? "••••" + m[^4..] : d.Model is null ? null : "••••",
            _ => d.Model,
        };
        return new DeviceView(d.Id, d.UserId, userName, d.Platform, d.AppVersion, d.OsVersion, model, d.Label, d.TrustState,
            access.Of("risk_signals") >= FieldAccessLevel.ReadOnly ? signals : [], d.RiskFlaggedAt, d.RegisteredAt, d.LastSeenAt, d.LastSyncAt, d.ClockSkewSeconds,
            d.TrustDecidedAt, d.RevokedAt, d.RevokedReason, d.WipeRequestedAt, d.WipeConfirmedAt, current, pending);
    }

    private static string? Reason(string? reason) => DeviceRules.Clean(reason, 500);
}

/// <summary>
/// The approval of a held phone trust (kind <see cref="MobileCodes.HeldTrust"/>, slice S1.61a Build item 2): the approver holds <c>iam.devices.manage</c> with
/// the phone in scope and is neither the asker (the kernel's rule) nor the phone's owner (FR-XM-32); the phone must still be pending or blocked.
/// </summary>
public sealed class DeviceTrustHandler(IServiceProvider services) : IHeldChangeHandler
{
    public string Kind => MobileCodes.HeldTrust;

    public string ApprovePermission => DevicePermissions.Manage;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var scopes = services.GetRequiredService<IDataScopeFilter>();
        var db = services.GetRequiredService<KernelDbContext>();
        var query = await scopes.ApplyAsync(db.Set<Domain.Generated.Iam.Device>().AsNoTracking(), DeviceAccess.Scope, "manage", null, cancellationToken).ConfigureAwait(false);
        var id = DeviceIdOf(change);
        return id is { } device && await query.AnyAsync(d => d.Id == device, cancellationToken).ConfigureAwait(false);
    }

    public async Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var tx = (NpgsqlTransaction)transaction;
        if (DeviceIdOf(change) is not { } id)
        {
            return new HeldChangeProblem(DeviceRefusals.NotAllowed);
        }

        var device = await MobileDevices.FindAsync(tx.Connection!, tx, "id = $1", cancellationToken, id).ConfigureAwait(false);
        if (device is null || !DeviceRules.MayTrust(device.TrustState))
        {
            return new HeldChangeProblem(DeviceRefusals.NotAllowed);
        }

        // X2 (R-3344): a decision about the phone made after the request stands; whoever wants the phone trusted asks again.
        if (await IdentityDb.ScalarAsync<bool>(tx.Connection!, tx, "select exists (select 1 from iam.devices d join iam.maker_checker_requests r on r.id = $2 where d.id = $1 and d.trust_decided_at > r.created_at)",
            cancellationToken, id, change.RequestId).ConfigureAwait(false))
        {
            return new HeldChangeProblem(DeviceRefusals.RequestOutdated);
        }

        return device.UserId == services.GetRequiredService<ICurrentActor>().UserId ? new HeldChangeProblem(DeviceRefusals.OwnDevice, Forbidden: true) : null;
    }

    public async Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (await CheckAsync(change, transaction, cancellationToken).ConfigureAwait(false) is { } problem)
        {
            return problem;
        }

        var tx = (NpgsqlTransaction)transaction;
        var device = (await MobileDevices.FindAsync(tx.Connection!, tx, "id = $1", cancellationToken, DeviceIdOf(change)!.Value).ConfigureAwait(false))!;
        await MobileDevices.TrustAsync(tx.Connection!, tx, device, change.Reason, services.GetRequiredService<ICurrentActor>().UserId, services.GetRequiredService<IClock>().UtcNow, cancellationToken).ConfigureAwait(false);
        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var tx = (NpgsqlTransaction)transaction;
        var text = DeviceIdOf(change) is { } id
            ? await IdentityDb.ScalarAsync<string?>(tx.Connection!, tx, "select u.display_name || ' · ' || d.platform || ' ' || d.app_version from iam.devices d join iam.users u on u.id = d.user_id where d.id = $1",
                cancellationToken, id).ConfigureAwait(false)
            : null;
        return new HeldChangeDescription(new Dictionary<string, string> { ["en"] = text ?? "?", ["ur"] = text ?? "?" },
            [new HeldChangeDetail("devices.held.trust", "text", Text: change.Reason)]);
    }

    private static Guid? DeviceIdOf(HeldChange change) =>
        Guid.TryParse((string?)JsonNode.Parse(change.Payload)?["deviceId"], out var id) ? id : null;
}

/// <summary>The policy answer of the app (slice S1.61a Build item 5).</summary>
public sealed class MobilePolicyService(ITenantConnectionProvider database, ICurrentLicence licence, IClock clock) : IMobilePolicyService
{
    public async Task<MobilePolicy> GetAsync(Guid userId, Guid? deviceId, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        var s = await DeviceSettings.ReadAsync(c, null, userId, now, cancellationToken).ConfigureAwait(false);
        string? version = null;
        string? trust = null;
        if (deviceId is { } device)
        {
            await using var command = IdentityDb.Command(c, null, "select app_version, trust_state from iam.devices where id = $1 and user_id = $2", device, userId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                version = reader.GetString(0);
                trust = reader.GetString(1);
            }
        }

        // S1.91 (R-912, R-2747): the order and hidden home cards of the person's role; without a set-up the app keeps its own.
        var home = await Views.HomeLayoutStore.ResolveAsync(c, null, userId, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);

        var claims = licence.Licence.Claims;
        IReadOnlyList<string> features = claims is null ? [] : [.. claims.Features.Concat(claims.Addons).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        return new MobilePolicy(DevicePlatforms.Android, s.MinVersion, s.CurrentVersion, s.UpdateMode, version is null ? UpdateAdvice.None : DeviceRules.Advice(version, s.MinVersion, s.CurrentVersion, s.UpdateMode),
            s.MaxOfflineHours > 0 ? s.MaxOfflineHours : null, s.BackdatingHours, s.SessionIdleMinutes, s.SessionAbsoluteMinutes, s.InactivityLockMinutes, s.BiometricUnlock,
            s.StepUpActions, s.StepUpMinutes, trust, s.TrustedFunctions, s.TrustRequired, features, now,
            new MobileSyncLimits(s.SyncPageSize, s.SyncMaxAgeDays, s.UploadChunkBytes, s.BackdatingAction), home is { Cards.Count: > 0 } ? [.. home.Cards.Where(x => x.Shown).Select(x => x.Id)] : null,
            home is { Cards.Count: > 0 } ? [.. home.Cards.Where(x => !x.Shown).Select(x => x.Id)] : null);
    }
}

/// <summary>
/// The per-request check of a device-bound session (slice S1.61a rules): one indexed read of the session and its phone. Settings come from the host's
/// settings cache (in force on every host within about a second of a change); the licence is the request's.
/// </summary>
public sealed class DeviceRequestChecker(ITenantConnectionProvider database, ISettings settings, ICurrentLicence licence, IClock clock) : IDeviceRequestChecker
{
    public async Task<DeviceRequestCheck> CheckAsync(Guid userId, Guid sessionId, Guid deviceId, CancellationToken cancellationToken)
    {
        if (!licence.Licence.IsLicensed(MobileCodes.Entitlement))
        {
            return new DeviceRequestCheck(DeviceRequestOutcome.NotLicensed);
        }

        var now = clock.UtcNow;
        var (check, last) = await ReadAsync(userId, sessionId, deviceId, now, cancellationToken).ConfigureAwait(false);
        if (last is not { } day || day >= await AccountRequestChecker.TodayAsync(settings, now, cancellationToken).ConfigureAwait(false))
        {
            return check;
        }

        // S1.94b (R-3181): the account's last day is over, on the customer's date. The account is disabled now, which revokes the phone, so this answer is the
        // erase order and does not wait for the daily job. The last tenant administrator is not disabled; their session is refused.
        return await UserDisabling.AfterLastDayAsync(database, userId, now, cancellationToken).ConfigureAwait(false) is null or UserDisableOutcome.Disabled or UserDisableOutcome.AlreadyDisabled
            ? (await ReadAsync(userId, sessionId, deviceId, now, cancellationToken).ConfigureAwait(false)).Check
            : new DeviceRequestCheck(DeviceRequestOutcome.SessionEnded);
    }

    /// <summary>What the phone and its session say, and the last day of the account while the phone is not revoked.</summary>
    private async Task<(DeviceRequestCheck Check, DateOnly? Last)> ReadAsync(Guid userId, Guid sessionId, Guid deviceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, null, $"""
            select s.revoked_at is null and s.expires_at > $4 and not {AccountRequestChecker.ClosedSql("u")}, d.trust_state, d.app_version, d.wipe_requested_at is not null and d.wipe_confirmed_at is null, s.step_up_at, u.access_valid_to
            from iam.sessions s join iam.devices d on d.id = s.device_id join iam.users u on u.id = s.user_id
            where s.id = $1 and s.user_id = $2 and s.device_id = $3 and d.user_id = $2
            """, sessionId, userId, deviceId, now);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return (new DeviceRequestCheck(DeviceRequestOutcome.SessionEnded), null);
        }

        var live = reader.GetBoolean(0);
        var trust = reader.GetString(1);
        var version = reader.GetString(2);
        var wipe = reader.GetBoolean(3);
        DateTimeOffset? stepUp = reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4);
        DateOnly? last = reader.IsDBNull(5) ? null : reader.GetFieldValue<DateOnly>(5);
        if (trust == DeviceTrustStates.Revoked)
        {
            return (new DeviceRequestCheck(wipe ? DeviceRequestOutcome.WipeRequired : DeviceRequestOutcome.SessionEnded), null);
        }

        if (trust == DeviceTrustStates.Blocked)
        {
            return (new DeviceRequestCheck(DeviceRequestOutcome.Blocked), last);
        }

        if (!live)
        {
            return (new DeviceRequestCheck(DeviceRequestOutcome.SessionEnded), last);
        }

        var min = (await settings.GetAsync(KernelSettingKeys.ItgMobileMinVersionAndroid, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value;
        var minimum = min.ValueKind == JsonValueKind.String ? min.GetString() : null;
        return (DeviceRules.Advice(version, minimum, null, null) == UpdateAdvice.Refused
            ? new DeviceRequestCheck(DeviceRequestOutcome.UpdateRequired, trust, stepUp, minimum)
            : new DeviceRequestCheck(DeviceRequestOutcome.Allowed, trust, stepUp), last);
    }
}

/// <summary>The registered facts of the signed-in phone (contract <see cref="ICurrentDevice"/>, slice S1.64b): one read of its own row; null for a browser.</summary>
public sealed class CurrentDevice(CurrentDeviceSession session, ITenantConnectionProvider tenant) : ICurrentDevice
{
    public async Task<CurrentDeviceFacts?> FactsAsync(CancellationToken cancellationToken)
    {
        if (session.DeviceId is not { } deviceId || session.UserId is not { } userId)
        {
            return null;
        }

        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("select platform, app_version, risk_signals::text from iam.devices where id = $1 and user_id = $2", c);
        command.Parameters.Add(new NpgsqlParameter { Value = deviceId });
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        await using var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        using var signals = JsonDocument.Parse(r.GetString(2));
        var on = signals.RootElement.ValueKind == JsonValueKind.Object
            ? signals.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.True).Select(p => p.Name).Order(StringComparer.Ordinal).ToList()
            : [];
        return new CurrentDeviceFacts(deviceId, r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), on);
    }
}

/// <summary>The module gate of a function on the signed-in request (contract <see cref="IDeviceSessionGate"/>, slice S1.61a Build items 2 and 3).</summary>
public sealed class DeviceSessionGate(CurrentDeviceSession session, ISettings settings, IClock clock) : IDeviceSessionGate
{
    public async Task<DeviceGateResult> CheckAsync(string functionCode, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(functionCode);
        if (!session.IsDeviceSession)
        {
            return DeviceGateResult.Yes;
        }

        var user = new SettingContext(null, session.UserId);
        var trustedFunctions = await ListAsync(KernelSettingKeys.IamDeviceTrustedFunctions, SettingContext.Customer, cancellationToken).ConfigureAwait(false);
        var stepUpActions = await ListAsync(KernelSettingKeys.IamStepUpActions, SettingContext.Customer, cancellationToken).ConfigureAwait(false);
        var required = (await settings.GetAsync(KernelSettingKeys.IamDeviceTrustRequired, user, cancellationToken).ConfigureAwait(false)).Value.ValueKind != JsonValueKind.False;
        var minutesValue = (await settings.GetAsync(KernelSettingKeys.IamStepUpMinutes, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value;
        var minutes = minutesValue.ValueKind == JsonValueKind.Number && minutesValue.TryGetInt32(out var m) ? m : 5;
        var outcome = DeviceRules.Gate(true, session.TrustState, trustedFunctions.Contains(functionCode, StringComparer.Ordinal), required,
            stepUpActions.Contains(functionCode, StringComparer.Ordinal), DeviceRules.StepUpFresh(session.StepUpAt, clock.UtcNow, minutes));
        return outcome switch
        {
            DeviceGateOutcome.NotTrusted => new DeviceGateResult(false, MobileCodes.ErrorNotTrusted),
            DeviceGateOutcome.StepUpRequired => new DeviceGateResult(false, MobileCodes.ErrorStepUpRequired),
            _ => DeviceGateResult.Yes,
        };
    }

    private async Task<IReadOnlyList<string>> ListAsync(string key, SettingContext context, CancellationToken ct)
    {
        var value = (await settings.GetAsync(key, context, ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)] : [];
    }
}

/// <summary>
/// The daily job <see cref="MobileCodes.WipeReminderJob"/> (slice S1.61a Build item 4): the people who manage phones are told once about each revoked phone
/// that has not confirmed its wipe within <c>iam.device.wipe_reminder_days</c>.
/// </summary>
public sealed class DeviceWipeReminderJob : IJobHandler
{
    public string Code => MobileCodes.WipeReminderJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var sp = job.Services;
        var now = sp.GetRequiredService<IClock>().UtcNow;
        await using var c = await IdentityDb.OpenAsync(sp.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var settings = await DeviceSettings.ReadAsync(c, tx, null, now, cancellationToken).ConfigureAwait(false);
        var due = await Access.ApiClientService.ReadAsync(c, tx, """
            update iam.devices d set wipe_reminded_at = $1
            where d.trust_state = 'revoked' and d.wipe_requested_at is not null and d.wipe_confirmed_at is null and d.wipe_reminded_at is null
              and d.wipe_requested_at <= $2
            returning d.id, d.user_id, d.wipe_requested_at
            """, r => (Id: r.GetGuid(0), User: r.GetGuid(1), At: r.GetFieldValue<DateTimeOffset>(2)), cancellationToken, now, now.AddDays(-settings.WipeReminderDays)).ConfigureAwait(false);
        if (due.Count > 0)
        {
            var holders = await HoldersAsync(c, tx, DevicePermissions.Manage, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
            foreach (var (id, user, at) in due)
            {
                await MobileDevices.RaiseAsync(c, tx, MobileDevices.WipeUnconfirmed, id, user, BaselineSeed.SystemUserId, now,
                    new { recipients = holders, user, revoked_on = at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), days = settings.WipeReminderDays }, cancellationToken).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", $"{due.Count} unconfirmed wipe reminder(s).", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The active users who hold the permission today, own or through a group (also the recipients of the support-grant notices, S1.63b).</summary>
    internal static async Task<Guid[]> HoldersAsync(NpgsqlConnection c, NpgsqlTransaction tx, string permission, DateOnly today, CancellationToken ct) =>
        (await Access.ApiClientService.ReadAsync(c, tx, """
            with role_ids as (
                select rp.role_id from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id and p.retired_at is null where p.code = $1)
            select u.id from iam.users u where u.status = 'active' and not u.is_deleted and (
                exists (select 1 from iam.user_roles ur where ur.user_id = u.id and ur.role_id in (select role_id from role_ids) and ur.valid_from <= $2 and (ur.valid_to is null or ur.valid_to > $2))
                or exists (select 1 from iam.user_group_members gm join iam.user_group_roles gr on gr.group_id = gm.group_id
                           where gm.user_id = u.id and gr.role_id in (select role_id from role_ids) and gr.valid_from <= $2 and (gr.valid_to is null or gr.valid_to > $2)))
            order by u.id
            """, r => r.GetGuid(0), ct, permission, today.ToDateTime(TimeOnly.MinValue)).ConfigureAwait(false)).ToArray();
}

/// <summary>Registers the device registry's services (both hosts: the worker runs the reminder job and revokes phones at separation).</summary>
public static class DeviceRegistration
{
    public static IServiceCollection AddKernelDevices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<CurrentDeviceSession>();
        services.TryAddScoped<IDeviceService, DeviceService>();
        services.TryAddScoped<IMobilePolicyService, MobilePolicyService>();
        services.TryAddScoped<IDeviceRequestChecker, DeviceRequestChecker>();
        services.TryAddScoped<IAccountRequestChecker, AccountRequestChecker>(); // S1.94b
        services.TryAddScoped<ILeaverRequestChecker, LeaverAccess>(); // G24 (R-3861)
        services.TryAddScoped<IDeviceSessionGate, DeviceSessionGate>();
        services.TryAddScoped<ICurrentDevice, CurrentDevice>();
        services.TryAddScoped<ISignInLimitLog, SignInLimitLog>();
        services.TryAddScoped<IKnownDevices, KnownDevices>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IHeldChangeHandler, DeviceTrustHandler>());
        return services;
    }
}
