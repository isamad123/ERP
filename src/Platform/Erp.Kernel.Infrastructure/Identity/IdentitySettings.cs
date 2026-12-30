using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Domain.Identity;
using Erp.Kernel.Domain.Settings;
using Erp.Kernel.Infrastructure.Settings;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// Identity settings (slice S1.05 build items 2, 4, 5; FR-ADM-USR-20, 21, 24). Since slice S1.09a they are declared in the
/// kernel settings manifest (<c>Settings/settings.yaml</c>) with the same keys, defaults, rules and texts, registered by
/// <see cref="Settings.SettingsSetup"/>, and resolved by the one settings resolver; customers change them through the
/// settings services (screens: S1.15).
/// </summary>
public static class IdentitySettings
{
    public const string PasswordMinLength = KernelSettingKeys.IamPasswordMinLength;
    public const string PasswordMinCharacterKinds = KernelSettingKeys.IamPasswordMinCharacterKinds;
    public const string PasswordHistoryCount = KernelSettingKeys.IamPasswordHistoryCount;
    public const string PasswordExpiryDays = KernelSettingKeys.IamPasswordExpiryDays;
    public const string LockoutThreshold = KernelSettingKeys.IamLockoutThreshold;
    public const string LockoutMinutes = KernelSettingKeys.IamLockoutMinutes;
    public const string SessionIdleMinutes = KernelSettingKeys.IamSessionIdleMinutes;
    public const string SessionAbsoluteMinutes = KernelSettingKeys.IamSessionAbsoluteMinutes;
    public const string SessionMaxConcurrent = KernelSettingKeys.IamSessionMaxConcurrent;
    public const string SessionRememberDeviceDays = KernelSettingKeys.IamSessionRememberDeviceDays;
    public const string MfaRequired = KernelSettingKeys.IamMfaRequired;
    public const string MfaGraceDays = KernelSettingKeys.IamMfaGraceDays;
    public const string MfaRecoveryCodes = KernelSettingKeys.IamMfaRecoveryCodes;
    public const string MfaAllowedMethods = KernelSettingKeys.IamMfaAllowedMethods;
    public const string ActivationTokenHours = KernelSettingKeys.IamActivationTokenHours;
    public const string ChallengeMinutes = KernelSettingKeys.IamSignInChallengeMinutes;

    // Slice S1.06 (rulings Q6, Q10): privileged roles and maker-checker.
    public const string MfaRequiredForPrivileged = KernelSettingKeys.IamMfaRequiredForPrivileged;
    public const string PrivilegedPasswordMinLength = KernelSettingKeys.IamPasswordPrivilegedMinLength;
    public const string MakerCheckerSensitiveRoles = KernelSettingKeys.IamMakerCheckerSensitiveRoles;
    public const string MakerCheckerExpiryDays = KernelSettingKeys.IamMakerCheckerExpiryDays;
    public const string ReportInactiveDays = KernelSettingKeys.IamReportInactiveDays;
    public const string PasswordResetMinutes = KernelSettingKeys.IamPasswordResetMinutes;
    public const string PasswordResetPerHour = KernelSettingKeys.IamPasswordResetPerHour;
    public const string EmailCodeMinutes = KernelSettingKeys.IamEmailCodeMinutes;
    public const string EmailCodeMaxAttempts = KernelSettingKeys.IamEmailCodeMaxAttempts;

    /// <summary>The identity and access settings this class reads (all <c>iam.*</c> keys of the kernel manifest).</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        PasswordMinLength, PasswordMinCharacterKinds, PasswordHistoryCount, PasswordExpiryDays, LockoutThreshold, LockoutMinutes,
        SessionIdleMinutes, SessionAbsoluteMinutes, SessionMaxConcurrent, SessionRememberDeviceDays, MfaRequired, MfaGraceDays,
        MfaRecoveryCodes, MfaAllowedMethods, ActivationTokenHours, ChallengeMinutes, MfaRequiredForPrivileged, PrivilegedPasswordMinLength,
        MakerCheckerSensitiveRoles, MakerCheckerExpiryDays, PasswordResetMinutes, PasswordResetPerHour, EmailCodeMinutes, EmailCodeMaxAttempts, ReportInactiveDays,
    ];

    /// <summary>
    /// The effective values for one user, from the settings resolver (slice S1.09a): the user's value, then the customer's,
    /// then the shipped default. A stored value the setting no longer accepts (below its minimum, not a whole number) is
    /// skipped and the next layer used, so a bad stored value can never break sign-in (S1.05 review finding 10).
    /// </summary>
    /// <remarks>
    /// Whether the person needs a second factor is the box of the user (product owner, R-3417; <see cref="AuthenticatorDemand"/>): the settings <c>iam.mfa.required</c> (customer and role) and
    /// <c>iam.mfa.required_for_privileged</c> say what it starts with. Holders of a powerful role need passwords of at least <c>iam.password.privileged_min_length</c> characters, whatever the box says.
    /// </remarks>
    public static async Task<IdentityPolicy> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid? userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var definitions = await SettingsStore.DefinitionsAsync(connection, transaction, All, cancellationToken).ConfigureAwait(false);
        var stored = (await SettingsStore.ValuesAsync(connection, transaction, All, null, [], userId, cancellationToken).ConfigureAwait(false))
            .ToLookup(v => v.Key, StringComparer.Ordinal);
        var resolved = definitions.ToDictionary(d => d.Key, d => SettingResolution.Resolve(d.Value.Definition, stored[d.Key].Select(v => v.Value)), StringComparer.Ordinal);

        int Int(string key) => resolved[key].Value.GetInt32();

        var start = AuthenticatorStart.Of(definitions[MfaRequired].Definition, stored[MfaRequired].Select(v => v.Value), definitions[MfaRequiredForPrivileged].Definition, stored[MfaRequiredForPrivileged].Select(v => v.Value));
        var box = userId is { } user
            ? (await AuthenticatorDemand.OfAsync(connection, transaction, [user], start, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false)).GetValueOrDefault(user)
            : null;
        var powerful = box?.HoldsPowerfulRole ?? false;
        var minLength = powerful ? Math.Max(Int(PasswordMinLength), Int(PrivilegedPasswordMinLength)) : Int(PasswordMinLength);
        var methods = resolved[MfaAllowedMethods].Value.EnumerateArray().Select(e => e.GetString()!).ToList();
        return new IdentityPolicy(
            new PasswordPolicy(minLength, Int(PasswordMinCharacterKinds), Int(PasswordHistoryCount), Int(PasswordExpiryDays), Int(LockoutThreshold), Int(LockoutMinutes)),
            new SessionPolicy(Int(SessionIdleMinutes), Int(SessionAbsoluteMinutes), Int(SessionMaxConcurrent), Int(SessionRememberDeviceDays)),
            new MfaPolicy(box?.Required ?? start.Everybody, box is null ? start.EverybodySince : box.Since, Int(MfaGraceDays), Int(MfaRecoveryCodes), methods),
            TimeSpan.FromHours(Int(ActivationTokenHours)),
            TimeSpan.FromMinutes(Int(ChallengeMinutes)),
            new EmailLinkPolicy(TimeSpan.FromMinutes(Int(PasswordResetMinutes)), Int(PasswordResetPerHour), TimeSpan.FromMinutes(Int(EmailCodeMinutes)), Int(EmailCodeMaxAttempts)),
            PrivilegedMfa: powerful && start.Powerful);
    }

    /// <summary>Whether the user holds a powerful role (<see cref="Access.AccessDb.PowerfulSql"/>) on the date, own or through a group.</summary>
    public static Task<bool> IsPrivilegedAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid userId, DateOnly today, CancellationToken cancellationToken) =>
        IdentityDb.ScalarAsync<bool>(connection, transaction, Access.AccessSnapshot.AssignmentsCte + "select exists (select 1 from valid v where " + Access.AccessDb.PowerfulSql("v.role_id") + ")", cancellationToken, userId, today);
}

/// <summary>
/// All identity policies that apply to one user at one moment. <see cref="PrivilegedMfa"/>: the user holds a privileged role
/// and <c>iam.mfa.required_for_privileged</c> is on, so the browser is never remembered (slice S1.12a, ruling Q4).
/// </summary>
public sealed record IdentityPolicy(PasswordPolicy Password, SessionPolicy Session, MfaPolicy Mfa, TimeSpan ActivationTokenLifetime, TimeSpan ChallengeLifetime, EmailLinkPolicy Email, bool PrivilegedMfa = false)
{
    /// <summary>Days a browser may be remembered for this user now (0 = not offered).</summary>
    public int RememberDeviceDays => PrivilegedMfa ? 0 : Math.Max(0, Session.RememberDeviceDays);
}

/// <summary>
/// Reset links and e-mail codes (slice S1.11b2, ruling Q16): how long a reset link and a code stay valid, how many reset
/// e-mails one account gets in an hour, and the wrong entries after which a code stops working.
/// </summary>
public sealed record EmailLinkPolicy(TimeSpan ResetLinkLifetime, int ResetLinksPerHour, TimeSpan CodeLifetime, int CodeAttempts);

/// <summary>
/// Identity set-up of a customer database, run after its migrations (provisioning and the fleet migrator): settings
/// definitions and the customer's field key.
/// </summary>
public static class IdentitySetup
{
    /// <summary>Registers the kernel's settings (its embedded manifest, slice S1.09a) and ensures the field key.</summary>
    public static Task EnsureAsync(NpgsqlConnection owner, BuildingBlocks.Application.Tenancy.ISecretStore secrets, string tenantCode, CancellationToken cancellationToken) =>
        EnsureAsync(owner, secrets, tenantCode, [], cancellationToken);

    /// <summary>Registers the settings of the installed modules' manifests (slice S1.09a) and ensures the field key.</summary>
    public static async Task EnsureAsync(NpgsqlConnection owner, BuildingBlocks.Application.Tenancy.ISecretStore secrets, string tenantCode, IReadOnlyList<string> manifestFolders, CancellationToken cancellationToken)
    {
        await Settings.SettingsSetup.EnsureAsync(owner, null, manifestFolders, cancellationToken).ConfigureAwait(false);
        await TenantFieldKeys.EnsureAsync(secrets, tenantCode, cancellationToken).ConfigureAwait(false);
        await Documents.TenantFileKeys.EnsureAsync(secrets, tenantCode, cancellationToken).ConfigureAwait(false);
    }
}
