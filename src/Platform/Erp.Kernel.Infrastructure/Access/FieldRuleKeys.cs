using Erp.BuildingBlocks.Application.Security;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// Whether a field rule of a role still names something the product has (R-2681): a field, a class or a custom field of a known table, or a class for every table. A rule outlives its field when a later
/// version withdraws the field; it then opens and hides nothing, may be removed, and is left out of a copy or an export of the role.
/// </summary>
internal static class FieldRuleKeys
{
    public static bool IsClass(string field) =>
        field.StartsWith(RoleRules.ClassPrefix, StringComparison.Ordinal) && field[RoleRules.ClassPrefix.Length..] is "salary" or "personal" or "restricted";

    public static bool Exists(ResourceCatalog resources, string resource, string field)
    {
        ArgumentNullException.ThrowIfNull(resources);
        if (resource == RoleRules.AnyResource)
        {
            return IsClass(field);
        }

        return resources.Find(resource) is { } found
            && (IsClass(field) || found.Fields.Find(field) is not null
                || (field.StartsWith(FieldAccessMap.CustomPrefix, StringComparison.Ordinal) && field.Length > FieldAccessMap.CustomPrefix.Length && found.Fields.Find("custom") is not null));
    }
}
