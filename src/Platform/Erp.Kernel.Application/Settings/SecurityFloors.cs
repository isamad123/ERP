using System.Text.Json;
using Erp.Kernel.Contracts.Generated;

namespace Erp.Kernel.Application.Settings;

/// <summary>
/// Which way a security setting of the whole customer loosens (slice X2, R-3343; floor rule R-1251): a change in that direction waits for a second administrator while there is one, any other
/// change is in force at once. Every setting of an area that begins with <c>security</c> stands here or in <see cref="WithoutFloor"/> with its reason (test <c>SecurityFloorTests</c>).
/// </summary>
public static class SecurityFloors
{
    private delegate bool Rule(JsonElement before, JsonElement after);

    /// <summary>A higher number loosens.</summary>
    private static readonly Rule Raised = (before, after) => Number(after) > Number(before);

    /// <summary>A higher number loosens, and 0 switches the protection off.</summary>
    private static readonly Rule RaisedOrZero = (before, after) => Limit(after) > Limit(before);

    private static readonly Rule Lowered = (before, after) => Number(after) < Number(before);

    private static readonly Rule SwitchedOff = (before, after) => before.ValueKind == JsonValueKind.True && after.ValueKind != JsonValueKind.True;

    private static readonly Rule ItemAdded = (before, after) => Items(after).Except(Items(before), StringComparer.Ordinal).Any();

    private static readonly Rule ItemRemoved = (before, after) => Items(before).Except(Items(after), StringComparer.Ordinal).Any();

    /// <summary>The choices from the strictest to the loosest.</summary>
    private static Rule Order(params string[] choices) => (before, after) => Array.IndexOf(choices, Text(after)) is var to && (to < 0 || to > Array.IndexOf(choices, Text(before)));

    private static readonly Dictionary<string, Rule> Rules = new(StringComparer.Ordinal)
    {
        [KernelSettingKeys.IamPasswordMinLength] = Lowered,
        [KernelSettingKeys.IamPasswordMinCharacterKinds] = Lowered,
        [KernelSettingKeys.IamPasswordHistoryCount] = Lowered,
        [KernelSettingKeys.IamPasswordExpiryDays] = RaisedOrZero,
        [KernelSettingKeys.IamPasswordPrivilegedMinLength] = Lowered,
        [KernelSettingKeys.IamPasswordResetMinutes] = Raised,
        [KernelSettingKeys.IamPasswordResetPerHour] = Raised,
        [KernelSettingKeys.IamLockoutThreshold] = RaisedOrZero,
        [KernelSettingKeys.IamLockoutMinutes] = Lowered,
        [KernelSettingKeys.IamSessionIdleMinutes] = Raised,
        [KernelSettingKeys.IamSessionAbsoluteMinutes] = Raised,
        [KernelSettingKeys.IamSessionMaxConcurrent] = Raised,
        [KernelSettingKeys.IamSessionRememberDeviceDays] = Raised,
        [KernelSettingKeys.IamMfaRequired] = SwitchedOff,
        [KernelSettingKeys.IamMfaRequiredForPrivileged] = SwitchedOff,
        [KernelSettingKeys.IamMfaGraceDays] = Raised,
        [KernelSettingKeys.IamMfaRecoveryCodes] = Raised,
        [KernelSettingKeys.IamMfaAllowedMethods] = ItemAdded,
        [KernelSettingKeys.IamActivationTokenHours] = Raised,
        [KernelSettingKeys.IamSignInChallengeMinutes] = Raised,
        [KernelSettingKeys.IamEmailCodeMinutes] = Raised,
        [KernelSettingKeys.IamEmailCodeMaxAttempts] = Raised,
        [KernelSettingKeys.IamMakerCheckerSensitiveRoles] = SwitchedOff,
        [KernelSettingKeys.IamMakerCheckerExpiryDays] = Raised,
        [KernelSettingKeys.IamApiClientRotationGraceMinutes] = Raised,
        [KernelSettingKeys.IamApiClientTokenMinutes] = Raised,
        [KernelSettingKeys.IamKeysRotationDays] = Raised,
        [KernelSettingKeys.IamDeviceMaxPerUser] = Raised,
        [KernelSettingKeys.IamDeviceNewDevice] = Order("approval", "trusted"),
        [KernelSettingKeys.IamDeviceTrustNeedsSecondPerson] = SwitchedOff,
        [KernelSettingKeys.IamDeviceTrustedFunctions] = ItemRemoved,
        [KernelSettingKeys.IamDeviceTrustRequired] = SwitchedOff,
        [KernelSettingKeys.IamDeviceCompromisedAction] = Order("block", "flag", "allow"),
        [KernelSettingKeys.IamDeviceMockLocationAction] = Order("block", "flag", "allow"),
        [KernelSettingKeys.IamMobileSessionInactiveMinutes] = Raised,
        [KernelSettingKeys.IamMobileSessionAbsoluteMinutes] = Raised,
        [KernelSettingKeys.IamMobileInactivityLockMinutes] = Raised,
        [KernelSettingKeys.IamMobileBiometricUnlock] = Order("required", "optional", "off"),
        [KernelSettingKeys.IamStepUpActions] = ItemRemoved,
        [KernelSettingKeys.IamStepUpMinutes] = Raised,
        [KernelSettingKeys.IamSupportGrantMaxHours] = Raised,
        [KernelSettingKeys.AudAlertsSensitivePeoplePerHour] = Raised,
        // Security settings that stand in another area of the settings page.
        [KernelSettingKeys.DocScanMode] = Order("required", "off"),
        [KernelSettingKeys.ItgExportApprovalRows] = Raised,
        [KernelSettingKeys.ItgExportApprovalTypes] = ItemRemoved,
        [KernelSettingKeys.ItgMobileMaxOfflineHours] = Raised,
    };

    /// <summary>Settings of the security areas that protect nothing by themselves.</summary>
    public static IReadOnlyDictionary<string, string> WithoutFloor { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [KernelSettingKeys.IamApiClientExpiryNoticeDays] = "when a notice is sent",
        [KernelSettingKeys.IamReportInactiveDays] = "what a report lists",
        [KernelSettingKeys.IamDeviceWipeReminderDays] = "when a notice is sent",
        [KernelSettingKeys.IamTemporaryAccessNoticeDays] = "when a notice is sent",
        [KernelSettingKeys.AudRetentionLiveMonths] = "every change waits for a second person (requires_approval)",
    };

    public static IReadOnlyCollection<string> Keys => Rules.Keys;

    /// <summary>Whether the change of the value loosens the setting; false for a setting that is no floor, true for a value that cannot be compared.</summary>
    public static bool Loosens(string key, JsonElement before, JsonElement after)
    {
        if (!Rules.TryGetValue(key, out var rule))
        {
            return false;
        }

        try
        {
            return rule(before, after);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return true;
        }
    }

    private static decimal Number(JsonElement value) => value.GetDecimal();

    private static decimal Limit(JsonElement value) => Number(value) is > 0 and var n ? n : decimal.MaxValue;

    private static string? Text(JsonElement value) => value.GetString();

    private static IEnumerable<string> Items(JsonElement value) => value.EnumerateArray().Select(i => i.GetString() ?? string.Empty);
}
