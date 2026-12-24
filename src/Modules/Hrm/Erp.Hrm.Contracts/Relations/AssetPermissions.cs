namespace Erp.Hrm.Contracts.Relations;

/// <summary>The permissions of asset custody, bookable resources and consumables (slice S1.72d; FR-HRM-AST-01 to -06).</summary>
public static class AssetPermissions
{
    /// <summary>Sets up types, registers and retires assets and resources, sets consumable entitlements, imports and exports.</summary>
    public const string Manage = "hrm.assets.manage";

    /// <summary>Issues assets and consumables to people and receives returns.</summary>
    public const string Issue = "hrm.assets.issue";

    /// <summary>Reads the sealed serial number and the recovery value of an asset (every read is logged).</summary>
    public const string ReadValue = "hrm.assets.read_value";

    /// <summary>Reads one's own assets, bookings and consumables and acknowledges receipt (baseline: every employee).</summary>
    public const string ReadOwn = "hrm.assets.read_own";

    /// <summary>Books a resource for oneself (baseline: every employee).</summary>
    public const string Book = "hrm.resources.book";

    public static IReadOnlyList<string> HandWritten { get; } = [Manage, Issue, ReadValue, ReadOwn, Book];
}

/// <summary>Names assets share with the kernel and the web (slice S1.72d).</summary>
public static class AssetNames
{
    public const string SerialPurpose = "hrm.assets.serial";
    public const string AggregateType = "hrm.asset_issues";

    /// <summary>An asset was issued to the person and waits for their acknowledgement (type and link only).</summary>
    public const string IssuedEvent = "hrm.asset.issued";

    /// <summary>The employee asked to give an issued asset back; told to the person who issued it (slice S1.71c).</summary>
    public const string ReturnRequestedEvent = "hrm.asset.return_requested";

    /// <summary>The clearance source of unreturned assets (distinct from the settlement's manual <c>assets</c> source).</summary>
    public const string ClearanceSource = "asset_custody";
}
