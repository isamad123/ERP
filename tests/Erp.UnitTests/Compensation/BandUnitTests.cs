using Erp.Hrm.Application.Compensation;

namespace Erp.UnitTests.Compensation;

/// <summary>Pure band rules (slice S1.44a, FR-HRM-CMP-01): hand-computed values, decimal only.</summary>
public sealed class BandUnitTests
{
    [Theory]
    [InlineData(150000, 150000, 1.0000)]
    [InlineData(120000, 150000, 0.8)]
    [InlineData(100000, 300000, 0.3333)]
    [InlineData(200000, 300000, 0.6667)]
    public void FR_HRM_CMP_01_compa_ratio_is_salary_over_midpoint(double salary, double midpoint, double expected) =>
        Assert.Equal((decimal)expected, BandRules.CompaRatio((decimal)salary, (decimal)midpoint));

    [Theory]
    [InlineData(150000, 100000, 200000, 0.5)]
    [InlineData(100000, 100000, 200000, 0)]
    [InlineData(200000, 100000, 200000, 1)]
    [InlineData(130000, 100000, 200000, 0.3)]
    [InlineData(80000, 100000, 200000, -0.2)]
    [InlineData(230000, 100000, 200000, 1.3)]
    public void FR_HRM_CMP_01_range_penetration_is_distance_into_the_range(double salary, double min, double max, double expected) =>
        Assert.Equal((decimal)expected, BandRules.RangePenetration((decimal)salary, (decimal)min, (decimal)max));

    [Fact]
    public void FR_HRM_CMP_01_a_band_without_width_or_midpoint_gives_no_figure_never_a_guess()
    {
        Assert.Null(BandRules.CompaRatio(100m, 0m));
        Assert.Null(BandRules.RangePenetration(100m, 100m, 100m));
    }

    [Fact]
    public void FR_HRM_CMP_01_position_has_the_ends_inside_and_the_checks_name_the_failure()
    {
        Assert.Equal(BandRules.Below, BandRules.Position(99.99m, 100m, 200m));
        Assert.Equal(BandRules.Inside, BandRules.Position(100m, 100m, 200m));
        Assert.Equal(BandRules.Inside, BandRules.Position(200m, 100m, 200m));
        Assert.Equal(BandRules.Above, BandRules.Position(200.01m, 100m, 200m));
        Assert.Null(BandRules.Check(100m, 150m, 200m));
        Assert.Equal("errors.hrm.comp.band_order", BandRules.Check(100m, 90m, 200m));
        Assert.Equal("errors.hrm.comp.band_order", BandRules.Check(100m, 250m, 200m));
        Assert.Equal("errors.hrm.comp.band_negative", BandRules.Check(-1m, 150m, 200m));
    }
}
