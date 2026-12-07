using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Texts;

/// <summary>
/// Permissions of the text override service (slice S1.19c, CR-127). Reading uses the generated <c>cfg.text_overrides.read</c>; the generated
/// writes are closed. While <c>cfg.texts.requires_approval</c> is on, a change waits for a second person holding <see cref="Approve"/> (FR-XM-32).
/// </summary>
public static class TextPermissions
{
    public const string Read = "cfg.text_overrides.read";
    public const string Update = "cfg.text_overrides.update";
    public const string Approve = "cfg.text_overrides.approve";

    /// <summary>Hand-written codes; descriptions live in <c>texts.*.json</c>.</summary>
    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Update, "cfg", "permissions.cfg.text_overrides.update", false),
        new(Approve, "cfg", "permissions.cfg.text_overrides.approve", true),
    ];
}

/// <summary>One language of a text: the shipped wording, the customer's own (null when none) and the date a person confirmed it.</summary>
public sealed record TextLanguageValue(string? Shipped, string? Override, DateOnly? ReviewedOn, long? RowVersion);

/// <summary>A text of a shipped catalogue with both languages side by side.</summary>
public sealed record TextEntry(string Catalogue, string Key, TextLanguageValue En, TextLanguageValue Ur);

/// <summary>A page of the entries that match a search.</summary>
public sealed record TextPage(IReadOnlyList<TextEntry> Items, int Total, int Offset);

/// <summary>Counts for the Languages screen: per catalogue, the shipped texts and how many the customer has reworded or confirmed.</summary>
public sealed record TextCatalogueCount(string Catalogue, int Shipped, int OverriddenEn, int OverriddenUr, int ReviewedUr);

/// <summary>The customer's overrides to serve: the web catalogue and the server catalogue, key to text (the label catalogue joins the label overrides).</summary>
public sealed record ServedTexts(IReadOnlyDictionary<string, string> Web, IReadOnlyDictionary<string, string> Server);

/// <summary>
/// A change of one key: <paramref name="Texts"/> holds a language only when it is to change (a null or empty text resets that language to the shipped one).
/// <paramref name="ReviewedOn"/> is the date a person confirmed the new wording (a written text without one has none).
/// </summary>
public sealed record TextOverrideWrite(string Catalogue, string Key, IReadOnlyDictionary<string, string?>? Texts, DateOnly? ReviewedOn, string? Reason);

/// <summary>The entry after the change, or the request that holds it for a second person.</summary>
public sealed record TextOverrideResult(TextEntry? Entry, Guid? RequestId);

/// <summary>What an import did, or would do (a dry run changes nothing).</summary>
public sealed record TextImportResult(int Changed, int Unchanged, bool Held, Guid? RequestId, bool DryRun);

/// <summary>The sheet of the overrides in force (<c>xlsx</c> or <c>csv</c>) with its file name and media type.</summary>
public sealed record TextSheet(byte[] Content, string FileName, string ContentType);

/// <summary>A refused text change: a localization key, the field and, for the placeholder rule, the differences.</summary>
public sealed class TextRefusedException(int status, string errorKey, string? field = null, string? textKey = null, IReadOnlyList<string>? differences = null) : Exception(errorKey)
{
    public int Status { get; } = status;

    public string ErrorKey { get; } = errorKey;

    public string? Field { get; } = field;

    /// <summary>The key of the shipped text the refusal is about.</summary>
    public string? TextKey { get; } = textKey;

    public IReadOnlyList<string> Differences { get; } = differences ?? [];
}

/// <summary>The text override service behind the Languages screen's texts tab and the served catalogues (S1.19c, CR-127).</summary>
public interface ITextOverrides
{
    /// <summary>Entries by catalogue, search (key or text of either language, shipped or override) and "overridden only", a page at a time (at most 200).</summary>
    Task<TextPage> ListAsync(string? catalogue, string? search, bool overriddenOnly, int offset, int limit, CancellationToken cancellationToken);

    /// <summary>One entry; null when the shipped catalogue has no such key.</summary>
    Task<TextEntry?> GetAsync(string catalogue, string key, CancellationToken cancellationToken);

    Task<IReadOnlyList<TextCatalogueCount>> CountsAsync(CancellationToken cancellationToken);

    Task<TextOverrideResult> SetAsync(TextOverrideWrite write, CancellationToken cancellationToken);

    /// <summary>Returns the key to the shipped wording in both languages.</summary>
    Task<TextOverrideResult> ResetAsync(string catalogue, string key, string? reason, CancellationToken cancellationToken);

    /// <summary>The overrides of one language for the web shell (any signed-in person).</summary>
    Task<ServedTexts> ServedAsync(string language, CancellationToken cancellationToken);

    /// <summary>The overrides in force as a sheet (every override, both languages beside the shipped text).</summary>
    Task<TextSheet> ExportAsync(string format, bool overriddenOnly, CancellationToken cancellationToken);

    /// <summary>Applies the changed rows of a sheet in one transaction (all or nothing); <paramref name="dryRun"/> only counts.</summary>
    Task<TextImportResult> ImportAsync(byte[] file, string fileName, bool dryRun, CancellationToken cancellationToken);
}
