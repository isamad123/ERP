using Erp.Hrm.Application.Compliance;

namespace Erp.UnitTests.Compliance;

/// <summary>The pure rules of the compliance risk dashboard (slice S1.75c item 8, FR-HRM-CPL-03).</summary>
public sealed class ComplianceRiskUnitTests
{
    [Fact]
    public void S175c_FR_HRM_CPL_03_flags_fall_in_their_categories_and_an_accepted_flag_still_counts()
    {
        Assert.Equal([ComplianceRiskRules.MinimumWage], ComplianceRiskRules.CategoriesOf(["below_minimum_wage_blocking"]));
        Assert.Equal([ComplianceRiskRules.MissingStatutoryId, ComplianceRiskRules.MissingRegistration], ComplianceRiskRules.CategoriesOf(["accepted:contribution_not_registered", "missing_tax_id"]));
        Assert.Empty(ComplianceRiskRules.CategoriesOf(["negative_net", "variance_above_threshold"]));
        Assert.Equal("minimum_wage_unknown", ComplianceRiskRules.Bare("accepted:minimum_wage_unknown"));
    }

    [Theory]
    [InlineData("2026-12-01", "active", "2026-12-02", true)]
    [InlineData("2026-12-01", "on_notice", "2026-12-02", true)]
    [InlineData("2026-12-02", "active", "2026-12-02", false)] // the end day itself is not yet past
    [InlineData("2026-12-01", "separated", "2026-12-02", false)]
    public void S175c_FR_HRM_CPL_03_a_contract_is_expired_only_after_its_end_day_while_the_employment_is_current(string end, string status, string today, bool expected) =>
        Assert.Equal(expected, ComplianceRiskRules.ContractExpired(DateOnly.Parse(end, System.Globalization.CultureInfo.InvariantCulture), status, DateOnly.Parse(today, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void S175c_FR_HRM_CPL_03_a_contract_without_an_end_is_never_expired_and_overdue_days_count_whole_days()
    {
        Assert.False(ComplianceRiskRules.ContractExpired(null, "active", new DateOnly(2026, 12, 2)));
        Assert.Equal(3, ComplianceRiskRules.DaysOverdue(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 4)));
        Assert.Equal(0, ComplianceRiskRules.DaysOverdue(new DateOnly(2026, 12, 4), new DateOnly(2026, 12, 4)));
    }

    [Theory]
    [InlineData(ComplianceRiskRules.MinimumWage, 2, true, 2, 0, ComplianceRiskRules.NotSetUp)]
    [InlineData(ComplianceRiskRules.MinimumWage, 1, true, 2, 0, ComplianceRiskRules.NotSetUpSomewhere)] // R-3498: on in one company, off in the other
    [InlineData(ComplianceRiskRules.MinimumWage, 0, true, 2, 2, ComplianceRiskRules.NotChecked)]
    [InlineData(ComplianceRiskRules.MinimumWage, 0, true, 0, 0, ComplianceRiskRules.NotChecked)] // no payroll run at all
    [InlineData(ComplianceRiskRules.MinimumWage, 0, false, 2, 1, null)]
    [InlineData(ComplianceRiskRules.MissingStatutoryId, 0, false, 2, 0, ComplianceRiskRules.TaxIdNotSetUp)]
    [InlineData(ComplianceRiskRules.MissingStatutoryId, 2, true, 2, 0, null)]
    [InlineData(ComplianceRiskRules.MissingRegistration, 2, false, 2, 0, null)]
    public void G6_FR_HRM_CPL_03_a_count_of_zero_says_why_when_nobody_looked(string category, int wageOff, bool taxIds, int groups, int left, string? expected) =>
        Assert.Equal(expected, ComplianceRiskRules.WhyUncertain(category, 2, wageOff, taxIds, groups, left));

    [Fact]
    public void G6_FR_HRM_CPL_03_a_run_counts_as_checked_once_it_was_validated_or_stopped_by_its_flags()
    {
        Assert.False(ComplianceRiskRules.Validated("calculated", ["created", "calculation_requested", "lane_done", "calculated"]));
        Assert.True(ComplianceRiskRules.Validated("calculated", ["created", "calculated", "validation_failed", "flags_resolved"]));
        Assert.True(ComplianceRiskRules.Validated("calculated", ["created", "calculated", "validated", "lock_refused"]));
        Assert.False(ComplianceRiskRules.Validated("calculated", ["created", "calculated", "validated", "recalculation_requested", "calculated", "flags_resolved"])); // R-3492: worked out again since
        Assert.True(ComplianceRiskRules.Validated("locked", []));
    }
}
