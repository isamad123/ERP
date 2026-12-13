using Erp.Kernel.Domain.Identity;

namespace Erp.UnitTests.Identity;

/// <summary>The pure rules of the device registry (slice S1.61a): limits, trust decision table, risk signals, versions, clock skew and step-up windows.</summary>
public sealed class DeviceRulesTests
{
    [Theory]
    [Trait("Requirement", "FR-HRM-MOB-24")]
    [Trait("Requirement", "FR-KRN-SYN-12")]
    [InlineData(0, 0, RegistrationRefusal.LimitNotSet)] // no number filled in: registration refused (open point 1)
    [InlineData(5, 0, RegistrationRefusal.LimitNotSet)]
    [InlineData(0, 1, RegistrationRefusal.None)]
    [InlineData(1, 1, RegistrationRefusal.LimitReached)]
    [InlineData(2, 3, RegistrationRefusal.None)]
    [InlineData(3, 3, RegistrationRefusal.LimitReached)]
    [InlineData(4, 3, RegistrationRefusal.LimitReached)] // a limit lowered below what is held refuses new phones
    public void S161a_FR_HRM_MOB_24_device_limit(int livePhones, int limit, RegistrationRefusal expected) =>
        Assert.Equal(expected, DeviceRules.CanRegister(livePhones, limit));

    [Theory]
    [Trait("Requirement", "FR-HRM-MOB-25")]
    [InlineData("trusted", DeviceTrustStates.Trusted)]
    [InlineData("approval", DeviceTrustStates.Pending)]
    [InlineData(null, DeviceTrustStates.Pending)] // an unreadable setting never trusts more than the strict choice
    [InlineData("anything", DeviceTrustStates.Pending)]
    public void S161a_FR_HRM_MOB_25_initial_trust(string? setting, string expected) => Assert.Equal(expected, DeviceRules.InitialTrust(setting));

    /// <summary>The decision table of the gate (MOB-25, MSEC-09, IAM-19).</summary>
    [Theory]
    [Trait("Requirement", "FR-HRM-MOB-25")]
    [Trait("Requirement", "FR-KRN-IAM-19")]
    //          device, trust,     needsTrust, required, needsStepUp, fresh, expected
    [InlineData(false, null, true, true, true, false, DeviceGateOutcome.Allowed)] // a browser session is never refused here
    [InlineData(true, "pending", true, true, false, false, DeviceGateOutcome.NotTrusted)]
    [InlineData(true, "pending", true, false, false, false, DeviceGateOutcome.Allowed)] // the person's roles do not require a trusted phone
    [InlineData(true, "pending", false, true, false, false, DeviceGateOutcome.Allowed)] // the function is not listed
    [InlineData(true, "trusted", true, true, false, false, DeviceGateOutcome.Allowed)]
    [InlineData(true, "trusted", true, true, true, false, DeviceGateOutcome.StepUpRequired)]
    [InlineData(true, "trusted", true, true, true, true, DeviceGateOutcome.Allowed)]
    [InlineData(true, "pending", true, true, true, true, DeviceGateOutcome.NotTrusted)] // a step-up never replaces trust
    [InlineData(true, "pending", false, true, true, false, DeviceGateOutcome.StepUpRequired)]
    public void S161a_FR_HRM_MOB_25_gate_decision_table(bool device, string? trust, bool needsTrust, bool required, bool needsStepUp, bool fresh, DeviceGateOutcome expected) =>
        Assert.Equal(expected, DeviceRules.Gate(device, trust, needsTrust, required, needsStepUp, fresh));

    [Theory]
    [Trait("Requirement", "FR-HRM-MSEC-05")]
    [Trait("Requirement", "FR-HRM-MSEC-06")]
    [InlineData("", "block", "block", RiskOutcome.Allow)] // nothing reported
    [InlineData("rooted", "flag", "allow", RiskOutcome.Flag)]
    [InlineData("rooted", "block", "allow", RiskOutcome.Block)]
    [InlineData("emulator", "block", "allow", RiskOutcome.Block)]
    [InlineData("rooted", "allow", "block", RiskOutcome.Allow)]
    [InlineData("mock_location_seen", "allow", "block", RiskOutcome.Block)]
    [InlineData("mock_location_seen", "block", "flag", RiskOutcome.Flag)]
    [InlineData("rooted,mock_location_seen", "flag", "block", RiskOutcome.Block)] // the strictest wins
    [InlineData("rooted", "nonsense", "allow", RiskOutcome.Flag)] // an unknown action counts as the shipped default
    public void S161a_FR_HRM_MSEC_05_risk_decision_table(string reported, string compromised, string mock, RiskOutcome expected)
    {
        var signals = DeviceRules.NormalizeSignals(reported.Split(',', StringSplitOptions.RemoveEmptyEntries).ToDictionary(s => s, _ => true));
        Assert.Equal(expected, DeviceRules.DecideRisk(signals, compromised, mock));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-05")]
    public void S161a_FR_HRM_MSEC_05_only_known_signals_reported_true_are_kept()
    {
        var kept = DeviceRules.NormalizeSignals(new Dictionary<string, bool> { ["rooted"] = true, ["emulator"] = false, ["serial_number"] = true, ["mock_location_seen"] = true });
        Assert.Equal(["mock_location_seen", "rooted"], kept.Keys);
        Assert.Empty(DeviceRules.NormalizeSignals(null));
    }

    [Theory]
    [Trait("Requirement", "FR-KRN-SYN-09")]
    [Trait("Requirement", "FR-HRM-MOB-08")]
    [InlineData("1.4.0", null, null, "prompt", UpdateAdvice.None)]
    [InlineData("1.4.0", "1.4.0", "1.4.0", "prompt", UpdateAdvice.None)]
    [InlineData("1.3.9", "1.4.0", null, "prompt", UpdateAdvice.Refused)]
    [InlineData("1.9.0", "1.10.0", null, "prompt", UpdateAdvice.Refused)] // number by number, not as text
    [InlineData("1.10.0", "1.9.0", "2.0.0", "prompt", UpdateAdvice.Prompt)]
    [InlineData("1.10.0", "1.9.0", "2.0.0", "force", UpdateAdvice.Force)]
    [InlineData("2.0.0", "1.9.0", "2.0.0", "force", UpdateAdvice.None)]
    [InlineData("not-a-version", "1.0.0", null, "prompt", UpdateAdvice.Refused)] // with a minimum, an unreadable version is refused
    [InlineData("not-a-version", "", null, "prompt", UpdateAdvice.None)]
    [InlineData("1.0", "1.0.0", null, "prompt", UpdateAdvice.Refused)]
    public void S161a_FR_KRN_SYN_09_version_advice(string app, string? minimum, string? current, string mode, string expected) =>
        Assert.Equal(expected, DeviceRules.Advice(app, minimum, current, mode));

    [Theory]
    [Trait("Requirement", "FR-KRN-SYN-09")]
    [InlineData("1.2.3", true)]
    [InlineData("0.0.0", true)]
    [InlineData("9999.9999.9999", true)]
    [InlineData("10000.0.0", false)]
    [InlineData("1.2", false)]
    [InlineData("1.2.3.4", false)]
    [InlineData("1.-2.3", false)]
    [InlineData(" 1.2.3", true)]
    [InlineData("١.٢.٣", false)] // only ASCII digits
    [InlineData(null, false)]
    public void S161a_app_version_parsing(string? text, bool valid) => Assert.Equal(valid, AppVersion.TryParse(text, out _));

    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-10")]
    public void S161a_FR_KRN_SYN_10_clock_skew_is_device_minus_server_in_whole_seconds()
    {
        var server = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        Assert.Null(DeviceRules.ClockSkewSeconds(null, server));
        Assert.Equal(90, DeviceRules.ClockSkewSeconds(server.AddSeconds(90.4), server));
        Assert.Equal(-3601, DeviceRules.ClockSkewSeconds(server.AddSeconds(-3600.5), server));
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-19")]
    public void S161a_FR_KRN_IAM_19_step_up_window()
    {
        var at = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        Assert.True(DeviceRules.StepUpFresh(at, at, 5));
        Assert.True(DeviceRules.StepUpFresh(at, at.AddMinutes(4).AddSeconds(59), 5));
        Assert.False(DeviceRules.StepUpFresh(at, at.AddMinutes(5), 5));
        Assert.False(DeviceRules.StepUpFresh(null, at, 5));
        Assert.False(DeviceRules.StepUpFresh(at.AddMinutes(1), at, 5)); // a step-up in the future (moved clock) is not trusted
        Assert.False(DeviceRules.StepUpFresh(at, at, 0));
    }

    [Theory]
    [Trait("Requirement", "FR-HRM-MOB-28")]
    [InlineData(DeviceTrustStates.Pending, true, true, true, true)]
    [InlineData(DeviceTrustStates.Trusted, false, true, true, true)]
    [InlineData(DeviceTrustStates.Blocked, true, false, true, false)]
    [InlineData(DeviceTrustStates.Revoked, false, false, false, false)] // revoked is final
    public void S161a_FR_HRM_MOB_28_trust_transitions(string state, bool mayTrust, bool mayBlock, bool mayRevoke, bool maySignIn)
    {
        Assert.Equal(mayTrust, DeviceRules.MayTrust(state));
        Assert.Equal(mayBlock, DeviceRules.MayBlock(state));
        Assert.Equal(mayRevoke, DeviceRules.MayRevoke(state));
        Assert.Equal(maySignIn, DeviceRules.MaySignIn(state));
    }

    [Theory]
    [Trait("Requirement", "FR-HRM-MOB-24")]
    [InlineData("0123456789abcdef", true)]
    [InlineData("short", false)]
    [InlineData("0123456789abcdeé", false)]
    [InlineData("0123456789 abcdef", false)]
    [InlineData(null, false)]
    public void S161a_installation_identifier_shape(string? install, bool valid) => Assert.Equal(valid, DeviceRules.ValidInstallId(install));
}
