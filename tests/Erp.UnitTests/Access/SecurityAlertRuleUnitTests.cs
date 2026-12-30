using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;

namespace Erp.UnitTests.Access;

/// <summary>Slice S1.74a (FR-ADM-SEC-03, R-1264): the pure checks of a security alert rule and the crossing rule of repeated failures.</summary>
public sealed class SecurityAlertRuleUnitTests
{
    private static readonly Guid Person = Guid.CreateVersion7();

    [Theory]
    [InlineData(SecurityAlertKinds.RepeatedFailures, 5, 10, null)]
    [InlineData(SecurityAlertKinds.RepeatedFailures, 1, 10, "errors.security_alerts.threshold_invalid")]
    [InlineData(SecurityAlertKinds.RepeatedFailures, 5, null, "errors.security_alerts.threshold_invalid")]
    [InlineData(SecurityAlertKinds.RepeatedFailures, 5, 1441, "errors.security_alerts.threshold_invalid")]
    [InlineData(SecurityAlertKinds.BulkExport, 1000, null, null)]
    [InlineData(SecurityAlertKinds.BulkExport, 1000, 5, "errors.security_alerts.threshold_invalid")]
    [InlineData(SecurityAlertKinds.BulkExport, 50001, null, "errors.security_alerts.threshold_invalid")]
    [InlineData(SecurityAlertKinds.NewAdmin, null, null, null)]
    [InlineData(SecurityAlertKinds.NewAdmin, 3, null, "errors.security_alerts.threshold_invalid")]
    [InlineData(SecurityAlertKinds.PermissionChange, null, null, null)]
    [InlineData(SecurityAlertKinds.LicenceChange, null, null, null)]
    [InlineData(SecurityAlertKinds.EvidenceAccess, 1, null, null)]
    [InlineData(SecurityAlertKinds.EvidenceAccess, null, null, "errors.security_alerts.threshold_invalid")]
    [InlineData(SecurityAlertKinds.EvidenceAccess, 50, 60, "errors.security_alerts.threshold_invalid")]
    [InlineData("delete_everything", null, null, "errors.security_alerts.kind_invalid")]
    public void FR_ADM_SEC_03_a_rule_takes_only_the_numbers_its_kind_needs(string kind, int? threshold, int? window, string? expected) =>
        Assert.Equal(expected, SecurityAlertRuleChecks.Problem("r1", "Rule", kind, threshold, window, [Person], null));

    [Fact]
    public void FR_ADM_SEC_03_a_rule_tells_somebody_each_once_and_has_a_code_and_a_name()
    {
        Assert.Equal("errors.security_alerts.recipients_invalid", SecurityAlertRuleChecks.Problem("r1", "Rule", SecurityAlertKinds.NewAdmin, null, null, [], []));
        Assert.Equal("errors.security_alerts.recipients_invalid", SecurityAlertRuleChecks.Problem("r1", "Rule", SecurityAlertKinds.NewAdmin, null, null, [Person, Person], null));
        Assert.Equal("errors.security_alerts.recipients_invalid", SecurityAlertRuleChecks.Problem("r1", "Rule", SecurityAlertKinds.NewAdmin, null, null, null, [" "]));
        Assert.Null(SecurityAlertRuleChecks.Problem("r1", "Rule", SecurityAlertKinds.NewAdmin, null, null, null, ["tenant_admin"]));
        Assert.Equal("errors.security_alerts.code_invalid", SecurityAlertRuleChecks.Problem(" r1", "Rule", SecurityAlertKinds.NewAdmin, null, null, [Person], null));
        Assert.Equal("errors.security_alerts.name_invalid", SecurityAlertRuleChecks.Problem("r1", "", SecurityAlertKinds.NewAdmin, null, null, [Person], null));
    }

    [Fact]
    public void FR_ADM_SEC_03_repeated_failures_alert_once_when_the_count_in_the_window_reaches_the_threshold()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        DateTimeOffset At(int minutes) => t0.AddMinutes(minutes);
        var window = TimeSpan.FromMinutes(10);

        // Three failures within ten minutes: one alert at the third; a fourth and fifth in the same burst add none.
        Assert.Equal([At(4)], SecurityAlertRuleChecks.Crossings([At(0), At(2), At(4), At(5), At(6)], 3, window, t0.AddMinutes(-1)));
        // Spread out, the count never reaches three inside any window.
        Assert.Empty(SecurityAlertRuleChecks.Crossings([At(0), At(9), At(20), At(29)], 3, window, t0.AddMinutes(-1)));
        // A second burst later is a second alert.
        Assert.Equal([At(2), At(32)], SecurityAlertRuleChecks.Crossings([At(0), At(1), At(2), At(30), At(31), At(32)], 3, window, t0.AddMinutes(-1)));
        // Crossings already reported in an earlier run (at or before the checked time) are not repeated.
        Assert.Equal([At(32)], SecurityAlertRuleChecks.Crossings([At(0), At(1), At(2), At(30), At(31), At(32)], 3, window, At(10)));
    }
}
