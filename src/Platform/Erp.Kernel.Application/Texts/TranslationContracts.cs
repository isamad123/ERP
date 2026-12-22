using Erp.Kernel.Application.Access;

namespace Erp.Kernel.Application.Texts;

/// <summary>How many rows of a table miss a name in each language that is not English.</summary>
public sealed record TranslationTableView(string Code, int Rows, IReadOnlyDictionary<string, int> Missing);

/// <summary>One record's names by language.</summary>
public sealed record TranslationRowView(Guid Id, IReadOnlyDictionary<string, string> Values, long RowVersion);

public sealed record TranslationPage(IReadOnlyList<string> Languages, IReadOnlyList<TranslationRowView> Rows, int Total);

/// <summary>The names to set; a language left out stays as it is, an empty value removes it.</summary>
public sealed record TranslationChange(IReadOnlyDictionary<string, string> Values, long? RowVersion);

public sealed record TranslationSheet(byte[] Content, string FileName, string ContentType);

/// <summary>A row of an import that was refused.</summary>
public sealed record TranslationProblem(int Row, string Error);

public sealed record TranslationImportResult(AccessResult Result, int Changed, IReadOnlyList<TranslationProblem> Problems);

/// <summary>Master data translation (FR-KRN-LOC-05, R-1709). A null answer means the caller may not do it.</summary>
public interface ITranslationService
{
    Task<IReadOnlyList<TranslationTableView>?> TablesAsync(CancellationToken cancellationToken);

    Task<(AccessResult Result, TranslationPage? Page)> RowsAsync(string table, string? missing, int offset, int limit, CancellationToken cancellationToken);

    Task<AccessResult> SetAsync(string table, Guid id, TranslationChange request, CancellationToken cancellationToken);

    /// <summary>A sheet of every listed table (or one): table, id, english and one column for each other enabled language.</summary>
    Task<(AccessResult Result, TranslationSheet? Sheet)> ExportAsync(string? table, string format, CancellationToken cancellationToken);

    /// <summary>Reads a sheet back; only the language columns change, an empty cell changes nothing, and nothing is written when a row is refused.</summary>
    Task<TranslationImportResult> ImportAsync(byte[] content, string fileName, bool dryRun, CancellationToken cancellationToken);
}
