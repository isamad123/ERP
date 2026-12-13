namespace Erp.Kernel.Contracts.Itg;

/// <summary>A refusal of <see cref="ITabularFiles"/>: the file is not a CSV or Excel file the reader accepts (a localization key such as <c>errors.import.unsupported_file</c> or <c>errors.import.too_large</c>).</summary>
public sealed class TabularFileException(string errorKey) : Exception(errorKey)
{
    public string ErrorKey { get; } = errorKey;
}

/// <summary>The rows of a CSV or Excel file read one at a time (the header row first). Dispose it when done.</summary>
public interface ITabularFile : IDisposable
{
    /// <summary>The trimmed header texts in file order.</summary>
    IReadOnlyList<string> Headers { get; }

    /// <summary>The data rows with their row number in the file (the header is row 1); rows with no value at all are skipped.</summary>
    IEnumerable<(int RowNo, string?[] Cells)> Rows();
}

/// <summary>
/// Reads an uploaded CSV (UTF-8, comma, semicolon, tab or pipe) or Excel (.xlsx) file with the same checks as the import centre (size of the unpacked package, physical rows, cell length),
/// for a module that reads its own import file (slice S1.62a, parallel-run import; R-650). Additive; implemented next to the import engine, registered with it.
/// </summary>
public interface ITabularFiles
{
    /// <summary>The format of the content by what its first bytes say and the file name (<c>csv</c> or <c>xlsx</c>); null when it is neither.</summary>
    string? Detect(byte[] content, string fileName);

    /// <summary>Opens the file; <paramref name="delimiter"/> and <paramref name="sheet"/> are optional. Throws <see cref="TabularFileException"/> for a file that cannot be read.</summary>
    ITabularFile Open(byte[] content, string format, char? delimiter, string? sheet, long maxUploadBytes, int maxRows);
}
