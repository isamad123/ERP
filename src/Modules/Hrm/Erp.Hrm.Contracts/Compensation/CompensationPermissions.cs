namespace Erp.Hrm.Contracts.Compensation;

/// <summary>
/// Permissions of compensation (slice S1.44a, CR-100 S1.44a detail; FR-HRM-CMP-01, POS-06, GHR-06). Bands are written only by the band service (generated writes closed;
/// the code keeps the one the generated create had, because the data scope of an action is named by it); the generated read stays. Every amount is salary-class data:
/// a caller also needs the field class.
/// </summary>
public static class CompensationPermissions
{
    /// <summary>Read the pay ranges of the grades and the compa-ratio report.</summary>
    public const string BandsRead = "hrm.comp.bands.read";

    /// <summary>Set or revise the pay range of a grade from a date (the code the generated create had).</summary>
    public const string BandsManage = "hrm.salary_bands.create";

    public static IReadOnlyList<string> HandWritten { get; } = [BandsRead, BandsManage];
}
