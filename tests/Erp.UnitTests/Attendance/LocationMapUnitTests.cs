using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.Kernel.Contracts.Geo;

namespace Erp.UnitTests.Attendance;

/// <summary>
/// The pure rules of the map of attendance events and of who sees a position (slice S1.64c Build items 13, 14 and 16; FR-HRM-ATT-69, -72, -74, -80, ROL-03; R-971, R-973,
/// R-976, R-979): the days a map covers and the cap, the precision a viewer gets, the purpose, the grid cell's centre, the coarser kept copy and the scope written to the
/// access log (ids and dates only).
/// </summary>
public sealed class LocationMapUnitTests
{
    private static readonly DateOnly Today = new(2027, 3, 15);

    [Fact]
    [Trait("Requirement", "FR-HRM-ATT-74")]
    public void FR_HRM_ATT_74_a_day_or_a_range_of_at_most_31_days_and_today_by_default()
    {
        Assert.Equal((Today, Today, true, (string?)null), LocationMapRules.Range(null, null, null, Today));
        Assert.Equal((Today.AddDays(-2), Today.AddDays(-2), true, (string?)null), LocationMapRules.Range(Today.AddDays(-2), null, null, Today));
        Assert.Equal(LocationMapRules.DateAndRange, LocationMapRules.Range(Today, Today.AddDays(-1), null, Today).Error);
        Assert.Equal((Today.AddDays(-30), Today, false, (string?)null), LocationMapRules.Range(null, Today.AddDays(-30), Today, Today));
        Assert.Equal(LocationMapRules.RangeTooLong, LocationMapRules.Range(null, Today.AddDays(-31), Today, Today).Error);
        Assert.Equal(LocationMapRules.RangeOrder, LocationMapRules.Range(null, Today, Today.AddDays(-1), Today).Error);
        Assert.True(LocationMapRules.Range(null, Today.AddDays(-3), Today.AddDays(-3), Today).OneDay); // one day given as a range is a day
        Assert.Equal((Today.AddDays(-5), Today.AddDays(-5), true, (string?)null), LocationMapRules.Range(null, Today.AddDays(-5), null, Today));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ATT-72")]
    [Trait("Requirement", "FR-HRM-ROL-03")]
    public void FR_HRM_ATT_72_without_the_evidence_permission_only_the_site_and_with_it_the_grid_by_default()
    {
        Assert.Equal((LocationMapRules.PrecisionSite, (string?)null), LocationMapRules.PrecisionFor(null, evidence: false));
        Assert.Equal((LocationMapRules.PrecisionGrid, (string?)null), LocationMapRules.PrecisionFor(null, evidence: true));
        Assert.Equal((LocationMapRules.PrecisionExact, (string?)null), LocationMapRules.PrecisionFor("exact", evidence: true));
        Assert.Equal((LocationMapRules.PrecisionSite, (string?)null), LocationMapRules.PrecisionFor("site", evidence: true));
        Assert.Equal(LocationMapRules.EvidencePermission, LocationMapRules.PrecisionFor("grid", evidence: false).Error);
        Assert.Equal(LocationMapRules.EvidencePermission, LocationMapRules.PrecisionFor("exact", evidence: false).Error);
        Assert.Equal(LocationMapRules.PrecisionInvalid, LocationMapRules.PrecisionFor("street", evidence: true).Error);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ATT-72")]
    public void FR_HRM_ATT_72_a_purpose_is_trimmed_required_only_when_asked_and_bounded()
    {
        Assert.Equal(((string?)null, (string?)null), LocationMapRules.Purpose("  ", required: false));
        Assert.Equal(LocationMapRules.PurposeRequired, LocationMapRules.Purpose(null, required: true).Error);
        Assert.Equal(("Exception review", (string?)null), LocationMapRules.Purpose(" Exception review ", required: true));
        Assert.Equal(LocationMapRules.PurposeTooLong, LocationMapRules.Purpose(new string('x', 501), required: false).Error);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ATT-81")]
    public void FR_HRM_ATT_81_a_grid_cell_reads_back_as_its_centre_and_anything_else_as_nothing()
    {
        Assert.Equal(new GeoPoint(24.861m, 67.001m), LocationMapRules.CellPoint("24.861,67.001"));
        Assert.Equal(new GeoPoint(-33.87m, 151.21m), LocationMapRules.CellPoint("-33.87,151.21"));
        Assert.Null(LocationMapRules.CellPoint(null));
        Assert.Null(LocationMapRules.CellPoint("24.861"));
        Assert.Null(LocationMapRules.CellPoint("91,10"));
        Assert.Null(LocationMapRules.CellPoint("abc,def"));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ATT-80")]
    public void FR_HRM_ATT_80_the_kept_copy_is_rounded_to_the_policy_s_decimals_and_otherwise_six()
    {
        var p = new GeoPoint(24.8608765m, 67.0011235m);
        Assert.Equal(new GeoPoint(24.861m, 67.001m), LocationMapRules.Kept(p, 3));
        Assert.Equal(new GeoPoint(24.86088m, 67.00112m), LocationMapRules.Kept(p, 5));
        Assert.Equal(new GeoPoint(24.860877m, 67.001124m), LocationMapRules.Kept(p, null));
        var parsed = AttendanceLocationPolicy.Parse(JsonDocument.Parse("""
            {"mode":"C","accuracyThresholdM":50,"defaultRadiusM":100,"toleranceM":0,"allowedEventTypes":["in"],"offlineAllowed":true,"photoRequired":false,
             "reasonMandatory":false,"mockLocation":"flag","remoteWork":false,"exceptionRoutes":[],"exceptionTypes":[],"positionDecimals":4}
            """).RootElement);
        Assert.Equal(4, parsed.PositionDecimals);
        Assert.Null(AttendanceLocationPolicy.Parse(JsonDocument.Parse("""
            {"mode":"C","accuracyThresholdM":50,"defaultRadiusM":100,"toleranceM":0,"allowedEventTypes":["in"],"offlineAllowed":true,"photoRequired":false,
             "reasonMandatory":false,"mockLocation":"flag","remoteWork":false,"exceptionRoutes":[],"exceptionTypes":[]}
            """).RootElement).PositionDecimals);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ATT-72")]
    [Trait("Requirement", "FR-HRM-PRV-02")]
    public void FR_HRM_ATT_72_the_logged_scope_names_ids_dates_and_precision_only()
    {
        var company = Guid.Parse("00000000-0000-7000-8000-00000000000a");
        var site = Guid.Parse("00000000-0000-7000-8000-00000000000b");
        Assert.Equal("company=00000000-0000-7000-8000-00000000000a;from=2027-03-01;to=2027-03-15;site=00000000-0000-7000-8000-00000000000b;precision=exact",
            LocationMapRules.ViewScope(company, new DateOnly(2027, 3, 1), Today, site, null, null, LocationMapRules.PrecisionExact));
    }
}
