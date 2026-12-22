using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Texts;

/// <summary>
/// A table of master data whose <c>name_i18n</c> (or <see cref="Column"/>) a translator may fill in (S1.74c, FR-KRN-LOC-05, R-1709). A module registers its own
/// tables; only values of this list ever reach SQL. Versioned or immutable records are not listed.
/// </summary>
public sealed record TranslatableTable(string Code, bool SoftDeleted = false, string Column = "name_i18n");

/// <summary>Translating master data names (S1.74c, FR-KRN-LOC-05): every language but English, which stays with the screen that owns the record.</summary>
public static class TranslationPermissions
{
    public const string Read = "cfg.translations.read";
    public const string Update = "cfg.translations.update";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Read, "cfg", "permissions.cfg.translations.read", false),
        new(Update, "cfg", "permissions.cfg.translations.update", false),
    ];
}
