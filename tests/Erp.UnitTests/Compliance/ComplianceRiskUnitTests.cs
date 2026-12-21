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
}
