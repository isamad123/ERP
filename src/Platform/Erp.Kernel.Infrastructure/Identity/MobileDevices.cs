using System.Text.Json;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Domain.Identity;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Settings;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>The device settings in force for one person (slice S1.61a), read in the caller's transaction.</summary>
internal sealed record DeviceSettings(
    int MaxPerUser,
    string NewDevice,
    bool TrustNeedsSecondPerson,
    IReadOnlyList<string> TrustedFunctions,
    bool TrustRequired,
    string CompromisedAction,
    string MockLocationAction,
    int WipeReminderDays,
    int SessionIdleMinutes,
    int SessionAbsoluteMinutes,
    int InactivityLockMinutes,
    string BiometricUnlock,
    IReadOnlyList<string> StepUpActions,
    int StepUpMinutes,
    string? MinVersion,
    string? CurrentVersion,
    string UpdateMode,
    int MaxOfflineHours,
    int BackdatingHours,
    string BackdatingAction,
    int SyncPageSize,
    int SyncMaxAgeDays,
    int UploadChunkBytes)
{
    public static IReadOnlyList<string> Keys { get; } =
    [
        KernelSettingKeys.IamDeviceMaxPerUser, KernelSettingKeys.IamDeviceNewDevice, KernelSettingKeys.IamDeviceTrustNeedsSecondPerson, KernelSettingKeys.IamDeviceTrustedFunctions,
        KernelSettingKeys.IamDeviceTrustRequired, KernelSettingKeys.IamDeviceCompromisedAction, KernelSettingKeys.IamDeviceMockLocationAction, KernelSettingKeys.IamDeviceWipeReminderDays,
        KernelSettingKeys.IamMobileSessionInactiveMinutes, KernelSettingKeys.IamMobileSessionAbsoluteMinutes, KernelSettingKeys.IamMobileInactivityLockMinutes, KernelSettingKeys.IamMobileBiometricUnlock,
        KernelSettingKeys.IamStepUpActions, KernelSettingKeys.IamStepUpMinutes, KernelSettingKeys.ItgMobileMinVersionAndroid, KernelSettingKeys.ItgMobileCurrentVersionAndroid,
        KernelSettingKeys.ItgMobileUpdateMode, KernelSettingKeys.ItgMobileMaxOfflineHours, KernelSettingKeys.ItgMobileBackdatingHours,
        KernelSettingKeys.ItgSyncBackdatingAction, KernelSettingKeys.ItgSyncPageSize, KernelSettingKeys.ItgSyncMaxAgeDays, KernelSettingKeys.ItgUploadChunkBytes, // S1.61b
    ];

    /// <summary>
    /// The effective values for the person (role layers of <c>iam.device.max_per_user</c> and <c>iam.device.trust_required</c> included), from the one
    /// settings resolver: a stored value the setting no longer accepts falls back to the next layer, so a bad value never opens more than the default.
    /// </summary>
    public static async Task<DeviceSettings> ReadAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid? userId, DateTimeOffset now, CancellationToken ct)
    {
        var r = await SettingsStore.ResolveAsync(c, tx, Keys.ToArray(), null, userId, DateOnly.FromDateTime(now.UtcDateTime), ct).ConfigureAwait(false);
        int Int(string key, int fallback) => r.TryGetValue(key, out var v) && v.Value.ValueKind == JsonValueKind.Number && v.Value.TryGetInt32(out var n) ? n : fallback;
        string Text(string key, string fallback) => r.TryGetValue(key, out var v) && v.Value.ValueKind == JsonValueKind.String ? v.Value.GetString() ?? fallback : fallback;
        bool Bool(string key, bool fallback) => r.TryGetValue(key, out var v) ? v.Value.ValueKind == JsonValueKind.True || (v.Value.ValueKind != JsonValueKind.False && fallback) : fallback;
        IReadOnlyList<string> List(string key) => r.TryGetValue(key, out var v) && v.Value.ValueKind == JsonValueKind.Array
            ? [.. v.Value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)]
            : [];
        string? Optional(string key) => Text(key, string.Empty) is { Length: > 0 } t ? t : null;

        return new DeviceSettings(
            Int(KernelSettingKeys.IamDeviceMaxPerUser, 0),
            Text(KernelSettingKeys.IamDeviceNewDevice, "trusted"),
            Bool(KernelSettingKeys.IamDeviceTrustNeedsSecondPerson, false),
            List(KernelSettingKeys.IamDeviceTrustedFunctions),
            Bool(KernelSettingKeys.IamDeviceTrustRequired, true),
            Text(KernelSettingKeys.IamDeviceCompromisedAction, DeviceRiskActions.Flag),
            Text(KernelSettingKeys.IamDeviceMockLocationAction, DeviceRiskActions.Flag),
            Math.Max(1, Int(KernelSettingKeys.IamDeviceWipeReminderDays, 3)),
            Math.Max(5, Int(KernelSettingKeys.IamMobileSessionInactiveMinutes, 10080)),
            Math.Max(60, Int(KernelSettingKeys.IamMobileSessionAbsoluteMinutes, 43200)),
            Math.Max(1, Int(KernelSettingKeys.IamMobileInactivityLockMinutes, 5)),
            Text(KernelSettingKeys.IamMobileBiometricUnlock, "optional"),
            List(KernelSettingKeys.IamStepUpActions),
            Math.Max(1, Int(KernelSettingKeys.IamStepUpMinutes, 5)),
            Optional(KernelSettingKeys.ItgMobileMinVersionAndroid),
            Optional(KernelSettingKeys.ItgMobileCurrentVersionAndroid),
            Text(KernelSettingKeys.ItgMobileUpdateMode, UpdateAdvice.Prompt),
            Math.Max(0, Int(KernelSettingKeys.ItgMobileMaxOfflineHours, 0)),
            Math.Max(1, Int(KernelSettingKeys.ItgMobileBackdatingHours, 72)),
            Text(KernelSettingKeys.ItgSyncBackdatingAction, "reject"),
            Math.Clamp(Int(KernelSettingKeys.ItgSyncPageSize, 200), 10, 1000),
            Math.Max(1, Int(KernelSettingKeys.ItgSyncMaxAgeDays, 90)),
            Math.Clamp(Int(KernelSettingKeys.ItgUploadChunkBytes, 262144), 65536, 4194304));
    }
}

/// <summary>A registered phone as the sign-in, refresh and administrator actions read it (locked for update where they change it).</summary>
internal sealed record DeviceRow(Guid Id, Guid UserId, string TrustState, string AppVersion, DateTimeOffset? WipeRequestedAt, DateTimeOffset? WipeConfirmedAt);

/// <summary>
/// The SQL of the device registry (slice S1.61a Build items 1 to 4): registration at mobile sign-in, the checks of a refresh, trust, block, revoke with the wipe
/// command, the wipe confirmation and the revoke of every phone of a user who is disabled. Every change is a security event (FR-HRM-MSEC-13); the installation
/// identifier is hashed before anything else and never written, logged or answered.
/// </summary>
internal static class MobileDevices
{
    public const string Registered = "iam.device.registered";
    public const string Trusted = "iam.device.trusted";
    public const string BlockedEvent = PhoneSessionEvents.DeviceBlocked;
    public const string RevokedEvent = PhoneSessionEvents.DeviceRevoked;
    public const string RiskFlagged = "iam.device.risk_flagged";
    public const string SignInRefused = "iam.device.sign_in_refused";
    public const string WipeConfirmed = "iam.device.wipe_confirmed";
    public const string WipeUnconfirmed = "iam.device.wipe_unconfirmed";
    public const string StepUpGranted = "iam.step_up_granted";

    /// <summary>Session revoke reasons of the device registry.</summary>
    public const string ReasonDeviceRevoked = "device_revoked";
    public const string ReasonDeviceBlocked = "device_blocked";
    public const string ReasonDeviceReplaced = "device_new_session";

    /// <summary>A refresh of a device-bound session from another installation, or naming none (review S1.61a M2): the session ends, the answer is a plain failure.</summary>
    public const string ReasonDeviceMismatch = "device_mismatch";
    public const string BindingMismatch = "iam.device.binding_mismatch";

    /// <summary>The checks of a phone's details that need no database: a usable installation identifier, a known platform and a readable version.</summary>
    public static bool Valid(MobileDeviceInfo? info) =>
        info is not null && DeviceRules.ValidInstallId(info.InstallId) && DevicePlatforms.All.Contains(info.Platform, StringComparer.Ordinal) && AppVersion.TryParse(info.AppVersion, out _);

    /// <summary>
    /// Finds or registers the phone of a mobile sign-in whose password (and second factor) are proven (Build item 1, MOB-24). Returns the phone's id, or the
    /// refusal key. Re-signing in on a registered phone refreshes its details and is never refused by the limit; a new phone needs the limit set and not reached.
    /// The user row is locked first (the order of every identity transaction), so two sign-ins of one person cannot both take the last place.
    /// </summary>
    public static async Task<(Guid? DeviceId, string? Refusal)> BindAtSignInAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, MobileDeviceInfo info, DeviceSettings settings, DateTimeOffset now, CancellationToken ct)
    {
        await IdentityDb.ExecuteAsync(c, tx, "select 1 from iam.users where id = $1 for update", ct, userId).ConfigureAwait(false);
        var hash = OpaqueTokens.Hash(info.InstallId!);
        var signals = DeviceRules.NormalizeSignals(info.RiskSignals);
        var risk = DeviceRules.DecideRisk(signals, settings.CompromisedAction, settings.MockLocationAction);
        var existing = await FindAsync(c, tx, "user_id = $1 and install_id_hash = $2", ct, userId, hash).ConfigureAwait(false);
        if (existing?.TrustState is not (DeviceTrustStates.Revoked or DeviceTrustStates.Blocked) && await LeaverAccess.LimitedAsync(c, tx, userId, ct).ConfigureAwait(false))
        {
            return await RefuseAsync(c, tx, userId, existing?.Id, ILeaverRequestChecker.BrowserOnly, signals, now, ct).ConfigureAwait(false); // G24 (R-3862): the limited sign-in of a leaver is for a browser; a phone they had learns of the erase first
        }

        if (existing is not null)
        {
            if (existing.TrustState == DeviceTrustStates.Revoked)
            {
                return await RefuseAsync(c, tx, userId, existing.Id, existing.WipeConfirmedAt is null ? DeviceRefusals.WipeRequired : DeviceRefusals.Revoked, signals, now, ct).ConfigureAwait(false);
            }

            if (existing.TrustState == DeviceTrustStates.Blocked)
            {
                return await RefuseAsync(c, tx, userId, existing.Id, DeviceRefusals.Blocked, signals, now, ct).ConfigureAwait(false);
            }

            await ReportAsync(c, tx, existing.Id, userId, info, signals, risk, now, ct).ConfigureAwait(false);
            return risk == RiskOutcome.Block
                ? await RefuseAsync(c, tx, userId, existing.Id, DeviceRefusals.RiskBlocked, signals, now, ct).ConfigureAwait(false)
                : (existing.Id, null);
        }

        var live = (int)(await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from iam.devices where user_id = $1 and trust_state <> 'revoked'", ct, userId).ConfigureAwait(false));
        switch (DeviceRules.CanRegister(live, settings.MaxPerUser))
        {
            case RegistrationRefusal.LimitNotSet:
                return await RefuseAsync(c, tx, userId, null, DeviceRefusals.LimitNotSet, signals, now, ct).ConfigureAwait(false);
            case RegistrationRefusal.LimitReached:
                return await RefuseAsync(c, tx, userId, null, DeviceRefusals.LimitReached, signals, now, ct).ConfigureAwait(false);
        }

        if (risk == RiskOutcome.Block)
        {
            return await RefuseAsync(c, tx, userId, null, DeviceRefusals.RiskBlocked, signals, now, ct).ConfigureAwait(false);
        }

        var trust = DeviceRules.InitialTrust(settings.NewDevice);
        var id = Guid.CreateVersion7(now);
        var system = BaselineSeed.SystemUserId;
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, os_version, model, label, trust_state, risk_signals, risk_flagged_at,
                registered_at, last_seen_at, clock_skew_seconds, trust_decided_at, trust_decided_by, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, $7, $7, $8, $9, $10, $11, $11, $12, $13, $14, $11, $2, $11, $2)
            """, ct, id, userId, hash, info.Platform, AppVersion.TryParse(info.AppVersion, out var v) ? v.ToString() : info.AppVersion,
            DeviceRules.Clean(info.OsVersion, DeviceRules.MaxOsVersionLength), DeviceRules.Clean(info.Model, DeviceRules.MaxTextLength), trust,
            new JsonPayload(JsonSerializer.Serialize(signals)), risk == RiskOutcome.Flag ? now : null, now, DeviceRules.ClockSkewSeconds(info.DeviceTime, now),
            trust == DeviceTrustStates.Trusted ? now : null, trust == DeviceTrustStates.Trusted ? system : null).ConfigureAwait(false);
        await RaiseAsync(c, tx, Registered, id, userId, userId, now, new { user = userId, platform = info.Platform, app_version = v.ToString(), trust_state = trust, risk_signals = signals.Keys }, ct).ConfigureAwait(false);
        if (risk == RiskOutcome.Flag)
        {
            await RaiseAsync(c, tx, RiskFlagged, id, userId, userId, now, new { user = userId, risk_signals = signals.Keys }, ct).ConfigureAwait(false);
        }

        return (id, null);
    }

    /// <summary>
    /// The checks of a refresh of a device-bound session (Build item 3): the phone is the session's, not revoked or blocked, and not reporting a signal the
    /// customer refuses; the app's newly reported details are recorded. Null when the refresh may go on, else the refusal key.
    /// </summary>
    public static async Task<string?> CheckAtRefreshAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid deviceId, Guid userId, MobileDeviceInfo? info, DeviceSettings settings, DateTimeOffset now, CancellationToken ct)
    {
        var device = await FindAsync(c, tx, "id = $1 and user_id = $2", ct, deviceId, userId).ConfigureAwait(false);
        if (device is null)
        {
            return DeviceRefusals.SessionEnded;
        }

        // The session lives on one installation (review S1.61a M2): a refresh names the installation and it must be the one the phone was registered with,
        // compared on the hashes in fixed time; anything else ends the session before a reported detail is written. The caller ends it.
        var registered = await IdentityDb.ScalarAsync<string?>(c, tx, "select install_id_hash from iam.devices where id = $1", ct, device.Id).ConfigureAwait(false);
        if (info is null || !DeviceRules.ValidInstallId(info.InstallId) || registered is null
            || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(registered), System.Text.Encoding.ASCII.GetBytes(OpaqueTokens.Hash(info.InstallId!))))
        {
            await RaiseAsync(c, tx, BindingMismatch, device.Id, userId, userId, now, new { user = userId, reason = info is null ? "no_device" : "other_installation" }, ct).ConfigureAwait(false);
            return ReasonDeviceMismatch;
        }

        if (device.TrustState == DeviceTrustStates.Revoked)
        {
            return DeviceRefusals.WipeRequired;
        }

        if (device.TrustState == DeviceTrustStates.Blocked)
        {
            return DeviceRefusals.Blocked;
        }

        var signals = DeviceRules.NormalizeSignals(info.RiskSignals);
        var risk = info.RiskSignals is null ? RiskOutcome.Allow : DeviceRules.DecideRisk(signals, settings.CompromisedAction, settings.MockLocationAction);
        await ReportAsync(c, tx, device.Id, userId, info, signals, risk, now, ct).ConfigureAwait(false);

        if (risk == RiskOutcome.Block)
        {
            await RaiseAsync(c, tx, SignInRefused, device.Id, userId, userId, now, new { user = userId, reason = DeviceRefusals.RiskBlocked, risk_signals = signals.Keys }, ct).ConfigureAwait(false);
            return DeviceRefusals.RiskBlocked;
        }

        var version = info.AppVersion ?? device.AppVersion;
        return DeviceRules.Advice(version, settings.MinVersion, settings.CurrentVersion, settings.UpdateMode) == UpdateAdvice.Refused ? DeviceRefusals.UpdateRequired : null;
    }

    /// <summary>Ends the other live sessions of the phone: one phone holds one session (a new sign-in on it replaces the old one).</summary>
    public static Task<int> EndOtherSessionsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid deviceId, Guid keep, DateTimeOffset now, CancellationToken ct) =>
        IdentityDb.ExecuteAsync(c, tx, "update iam.sessions set revoked_at = $3, revoked_reason = $4 where device_id = $1 and id <> $2 and revoked_at is null", ct, deviceId, keep, now, ReasonDeviceReplaced);

    /// <summary>
    /// Revokes the phone for good (Build item 4, MOB-28, OFF-12): trust <c>revoked</c>, the wipe command, and every session of it ended. False when it was already
    /// revoked. The caller has locked the phone row.
    /// </summary>
    public static async Task<bool> RevokeAsync(NpgsqlConnection c, NpgsqlTransaction tx, DeviceRow device, string reason, Guid by, DateTimeOffset now, CancellationToken ct)
    {
        if (!DeviceRules.MayRevoke(device.TrustState))
        {
            return false;
        }

        // A blocked phone's sessions were ended by its block: they become the revoke's own, so the phone still learns of the wipe and can confirm it
        // (re-check of review S1.61a, R1). Only the current block's (the phone is blocked now, ended at or after that decision); sessions that ended for any
        // other reason stay excluded. Done before the phone's decision time is overwritten below.
        await IdentityDb.ExecuteAsync(c, tx, """
            update iam.sessions s set revoked_reason = $2
            from iam.devices d
            where d.id = $1 and s.device_id = d.id and d.trust_state = 'blocked' and s.revoked_reason = $3 and s.revoked_at >= d.trust_decided_at
            """, ct, device.Id, ReasonDeviceRevoked, ReasonDeviceBlocked).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, """
            update iam.devices set trust_state = 'revoked', revoked_at = $2, revoked_reason = $3, wipe_requested_at = coalesce(wipe_requested_at, $2),
                trust_decided_at = $2, trust_decided_by = $4, updated_at = $2, updated_by = $4, row_version = row_version + 1
            where id = $1
            """, ct, device.Id, now, Truncate(reason, 500), by).ConfigureAwait(false);
        var ended = await IdentityDb.ExecuteAsync(c, tx, "update iam.sessions set revoked_at = $2, revoked_reason = $3 where device_id = $1 and revoked_at is null", ct, device.Id, now, ReasonDeviceRevoked).ConfigureAwait(false);
        await EndTrustRequestsAsync(c, tx, device.Id, by, now, ct).ConfigureAwait(false);
        await Sync.PushTokenRows.EndForDeviceAsync(c, tx, device.Id, Sync.PushTokenRows.DeviceRevoked, by, now, ct).ConfigureAwait(false); // S1.61b, FR-HRM-NTF-15
        await RaiseAsync(c, tx, RevokedEvent, device.Id, device.UserId, by, now, new { user = device.UserId, from = device.TrustState, to = DeviceTrustStates.Revoked, reason, sessions_revoked = ended, wipe_requested = true }, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Every live phone of a user who is disabled or archived, or leaves (Build item 4: deprovisioning revokes every device, with the wipe command). Called before
    /// the user's other sessions are ended, so the phones' sessions are the revoke's own and can learn of the wipe (review S1.61a M3). Answers the number of
    /// live sessions it ended.
    /// </summary>
    public static async Task<int> RevokeAllAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, string reason, Guid by, DateTimeOffset now, CancellationToken ct)
    {
        await LockTrustRequestsAsync(c, tx, userId, ct).ConfigureAwait(false);
        var devices = await ReadAsync(c, tx, "select id, user_id, trust_state, app_version, wipe_requested_at, wipe_confirmed_at from iam.devices where user_id = $1 and trust_state <> 'revoked' order by id for update",
            ct, userId).ConfigureAwait(false);
        var sessions = await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from iam.sessions s join iam.devices d on d.id = s.device_id where s.user_id = $1 and s.revoked_at is null and d.trust_state <> 'revoked'",
            ct, userId).ConfigureAwait(false);
        foreach (var device in devices)
        {
            await RevokeAsync(c, tx, device, reason, by, now, ct).ConfigureAwait(false);
        }

        return (int)sessions;
    }

    /// <summary>Trusts a pending or blocked phone (the administrator's decision, or the approval of a held one).</summary>
    public static async Task TrustAsync(NpgsqlConnection c, NpgsqlTransaction tx, DeviceRow device, string? reason, Guid by, DateTimeOffset now, CancellationToken ct)
    {
        await IdentityDb.ExecuteAsync(c, tx, """
            update iam.devices set trust_state = 'trusted', trust_decided_at = $2, trust_decided_by = $3, updated_at = $2, updated_by = $3, row_version = row_version + 1
            where id = $1
            """, ct, device.Id, now, by).ConfigureAwait(false);
        await RaiseAsync(c, tx, Trusted, device.Id, device.UserId, by, now, new { user = device.UserId, from = device.TrustState, to = DeviceTrustStates.Trusted, reason }, ct).ConfigureAwait(false);
    }

    /// <summary>Blocks a phone: its sessions end, it can be trusted again later.</summary>
    public static async Task BlockAsync(NpgsqlConnection c, NpgsqlTransaction tx, DeviceRow device, string reason, Guid by, DateTimeOffset now, CancellationToken ct)
    {
        await IdentityDb.ExecuteAsync(c, tx, """
            update iam.devices set trust_state = 'blocked', trust_decided_at = $2, trust_decided_by = $3, updated_at = $2, updated_by = $3, row_version = row_version + 1
            where id = $1
            """, ct, device.Id, now, by).ConfigureAwait(false);
        var ended = await IdentityDb.ExecuteAsync(c, tx, "update iam.sessions set revoked_at = $2, revoked_reason = $3 where device_id = $1 and revoked_at is null", ct, device.Id, now, ReasonDeviceBlocked).ConfigureAwait(false);
        await EndTrustRequestsAsync(c, tx, device.Id, by, now, ct).ConfigureAwait(false);
        await Sync.PushTokenRows.EndForDeviceAsync(c, tx, device.Id, Sync.PushTokenRows.DeviceBlocked, by, now, ct).ConfigureAwait(false); // S1.61b, FR-HRM-NTF-15
        await RaiseAsync(c, tx, BlockedEvent, device.Id, device.UserId, by, now, new { user = device.UserId, from = device.TrustState, to = DeviceTrustStates.Blocked, reason, sessions_revoked = ended }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The requests to trust one of the person's phones that wait for a second person, before the phones themselves: the approval of such a request locks in this order, and so does whoever
    /// decides about a phone (R-3772).
    /// </summary>
    public static Task LockTrustRequestsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, CancellationToken ct) =>
        IdentityDb.ExecuteAsync(c, tx, """
            select 1 from iam.maker_checker_requests r where r.action_type = $1 and r.status = 'pending' and r.subject_id in (select d.id from iam.devices d where d.user_id = $2)
            order by r.id for update of r
            """, ct, MobileCodes.HeldTrust, userId);

    /// <summary>X2 (R-3344): a block or a revoke ends the requests to trust the phone that still wait for a second person.</summary>
    private static async Task EndTrustRequestsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid deviceId, Guid by, DateTimeOffset now, CancellationToken ct)
    {
        List<Guid> ended;
        await using (var command = IdentityDb.Command(c, tx, """
            update iam.maker_checker_requests set status = 'expired', updated_at = $3, updated_by = $4, row_version = row_version + 1
            where action_type = $1 and subject_id = $2 and status = 'pending' returning id
            """, MobileCodes.HeldTrust, deviceId, now, by))
        {
            ended = await Access.AccessDb.IdsAsync(command, ct).ConfigureAwait(false);
        }

        foreach (var id in ended)
        {
            await Access.AccessDb.RaiseAsync(c, tx, Contracts.Access.AccessEvents.ChangeExpired, "iam.maker_checker_request", id, by, now, new { device = deviceId }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The phone confirms its wipe with the refresh token of a session the revoke ended (Build item 4): recorded once; the token's hashes are cleared so it can
    /// never be used again. False for any other token, also the token of a session of the phone that had ended before the revoke (a later sign-in, a timeout,
    /// a refresh reuse: review S1.61a M3): only sessions the revoke itself ended carry the reason <c>device_revoked</c> (a phone is revoked once).
    /// </summary>
    public static async Task<bool> ConfirmWipeAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid sessionId, string presentedHash, DateTimeOffset now, CancellationToken ct)
    {
        var row = await IdentityDb.ScalarAsync<string?>(c, tx, """
            select s.device_id::text || '|' || s.user_id::text || '|' || coalesce(s.refresh_token_hash, '')
            from iam.sessions s join iam.devices d on d.id = s.device_id
            where s.id = $1 and s.revoked_at is not null and d.trust_state = 'revoked' and d.wipe_requested_at is not null
              and s.revoked_reason = 'device_revoked'
            for update of s, d
            """, ct, sessionId).ConfigureAwait(false);
        if (row?.Split('|') is not [var device, var user, var hash] || hash.Length == 0
            || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(hash), System.Text.Encoding.ASCII.GetBytes(presentedHash)))
        {
            return false;
        }

        var deviceId = Guid.Parse(device);
        var userId = Guid.Parse(user);
        await IdentityDb.ExecuteAsync(c, tx, "update iam.sessions set refresh_token_hash = null, previous_refresh_hash = null where id = $1", ct, sessionId).ConfigureAwait(false);
        var first = await IdentityDb.ExecuteAsync(c, tx, "update iam.devices set wipe_confirmed_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and wipe_confirmed_at is null",
            ct, deviceId, now, userId).ConfigureAwait(false);
        if (first == 1)
        {
            await RaiseAsync(c, tx, WipeConfirmed, deviceId, userId, userId, now, new { user = userId, session = sessionId }, ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>One phone locked for an update (null when the condition finds none).</summary>
    public static async Task<DeviceRow?> FindAsync(NpgsqlConnection c, NpgsqlTransaction tx, string where, CancellationToken ct, params object?[] values) =>
        (await ReadAsync(c, tx, $"select id, user_id, trust_state, app_version, wipe_requested_at, wipe_confirmed_at from iam.devices where {where} for update", ct, values).ConfigureAwait(false))
            .FirstOrDefault();

    /// <summary>A security event of the registry, recorded on the phone's history (aggregate <c>iam.device</c>); the owner is in the payload.</summary>
    public static Task RaiseAsync(NpgsqlConnection c, NpgsqlTransaction tx, string eventType, Guid? deviceId, Guid userId, Guid actor, DateTimeOffset now, object payload, CancellationToken ct) =>
        deviceId is { } id
            ? IdentityDb.RaiseAsync(c, tx, eventType, id, actor, now, payload, ct, "iam.device")
            : IdentityDb.RaiseAsync(c, tx, eventType, userId, actor, now, payload, ct);

    private static async Task<List<DeviceRow>> ReadAsync(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params object?[] values)
    {
        await using var command = IdentityDb.Command(c, tx, sql, values);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<DeviceRow>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new DeviceRow(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4), reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return list;
    }

    /// <summary>The app's newly reported details: versions, model, signals (flagged when the settings say so), clock skew and the time it was seen.</summary>
    private static async Task ReportAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid deviceId, Guid userId, MobileDeviceInfo info, IReadOnlyDictionary<string, bool> signals, RiskOutcome risk, DateTimeOffset now, CancellationToken ct)
    {
        var flaggedNow = risk == RiskOutcome.Flag
            && await IdentityDb.ScalarAsync<bool>(c, tx, "select not (risk_signals @> $2) from iam.devices where id = $1", ct, deviceId, new JsonPayload(JsonSerializer.Serialize(signals))).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, """
            update iam.devices set app_version = coalesce($2, app_version), os_version = coalesce($3, os_version), model = coalesce($4, model),
                risk_signals = case when $9 then $5 else risk_signals end, risk_flagged_at = case when $6 then $7 else risk_flagged_at end,
                clock_skew_seconds = coalesce($8, clock_skew_seconds), last_seen_at = $7
            where id = $1
            """, ct, deviceId, AppVersion.TryParse(info.AppVersion, out var v) ? v.ToString() : null, DeviceRules.Clean(info.OsVersion, DeviceRules.MaxOsVersionLength),
            DeviceRules.Clean(info.Model, DeviceRules.MaxTextLength), new JsonPayload(JsonSerializer.Serialize(signals)), flaggedNow, now, DeviceRules.ClockSkewSeconds(info.DeviceTime, now),
            info.RiskSignals is not null).ConfigureAwait(false);
        if (flaggedNow)
        {
            await RaiseAsync(c, tx, RiskFlagged, deviceId, userId, userId, now, new { user = userId, risk_signals = signals.Keys }, ct).ConfigureAwait(false);
        }
    }

    private static async Task<(Guid?, string?)> RefuseAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, Guid? deviceId, string reason, IReadOnlyDictionary<string, bool> signals, DateTimeOffset now, CancellationToken ct)
    {
        await RaiseAsync(c, tx, SignInRefused, deviceId, userId, userId, now, new { user = userId, reason, risk_signals = signals.Keys }, ct).ConfigureAwait(false);
        return (null, reason);
    }

    private static string? Truncate(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];
}
