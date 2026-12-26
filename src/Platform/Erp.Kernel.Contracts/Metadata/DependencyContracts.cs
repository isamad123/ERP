namespace Erp.Kernel.Contracts.Metadata;

/// <summary>The objects of the administration that can be changed or retired while something uses them (R-2192).</summary>
public static class DependencyKinds
{
    public const string Role = "role";
    public const string UserGroup = "user_group";
    public const string CustomField = "custom_field";
    public const string OptionList = "option_list";
    public const string Template = "template";
    public const string Policy = "policy";
}

/// <summary>
/// An object whose uses can be asked for (S1.74d2; FR-ADM-NAV-06, R-2192). <paramref name="Sql"/> finds it by its id (<c>$1</c>) and gives one row: its code, the table it belongs to (or null), its company (or null
/// when it is of the whole customer). <paramref name="ReadPermission"/> is what a person needs to read the object itself.
/// </summary>
public sealed record DependencyTarget(string Kind, string ReadPermission, string Sql);

/// <summary>
/// One place where such an object may be used. <paramref name="Sql"/> gets the object's id, code and table (<c>$1</c> uuid, <c>$2</c> text, <c>$3</c> text) and today (<c>$4</c> date, of the application's clock: a
/// period ends before its <c>valid_to</c>), and gives a row per use: the name of what uses it (a names
/// object, or null when it is only counted) and its company (or null). Without <paramref name="ReadPermission"/> the person learns the number, not the names.
/// </summary>
public sealed record DependencyQuery(string Target, string UsedBy, string ReadPermission, string Sql);

/// <summary>What a module knows about the uses of set-up objects, its own and the kernel's.</summary>
public interface IDependencySource
{
    IReadOnlyList<DependencyTarget> Targets { get; }

    IReadOnlyList<DependencyQuery> Queries { get; }
}

/// <summary>What uses an object, by kind: how often, and the names the person may read (at most <see cref="MostNames"/>).</summary>
public sealed record DependencyUse(string UsedBy, long Count, IReadOnlyList<IReadOnlyDictionary<string, string>> Names)
{
    public const int MostNames = 20;
}

public interface IDependencies
{
    /// <summary>Null: no such object, or not one the person may read. Kinds without a use are left out.</summary>
    Task<IReadOnlyList<DependencyUse>?> UsesAsync(string kind, Guid id, CancellationToken cancellationToken);
}
