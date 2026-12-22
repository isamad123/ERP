using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Org;

/// <summary>Writing ownership links between legal entities (S1.74c, FR-KRN-ORG-07); reading is the generated <c>org.company_relationships.read</c>.</summary>
public static class CompanyRelationshipPermissions
{
    public const string Manage = "org.company_relationships.manage";

    public static IReadOnlyList<PermissionDefinition> All { get; } = [new(Manage, "org", "permissions.org.company_relationships.manage", false)];
}
