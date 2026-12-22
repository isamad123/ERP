using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Org;

/// <summary>Setting up fiscal calendars and moving period statuses (S1.74c, FR-KRN-ORG-05); reading is the generated <c>org.fiscal_*.read</c>.</summary>
public static class FiscalCalendarPermissions
{
    public const string Manage = "org.fiscal_calendars.manage";

    public static IReadOnlyList<PermissionDefinition> All { get; } = [new(Manage, "org", "permissions.org.fiscal_calendars.manage", false)];
}
