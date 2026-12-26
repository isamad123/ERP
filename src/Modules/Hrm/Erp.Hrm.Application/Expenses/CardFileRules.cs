using System.Globalization;

namespace Erp.Hrm.Application.Expenses;

/// <summary>Which header of a statement file holds what (slice S1.75d, FR-HRM-EXP-08). Date and amount are required; the rest may be missing.</summary>
public sealed record CardFileColumns(string? Date, string? Amount, string? Currency, string? Merchant, string? Reference, string? EmployeeNo = null);

public sealed record CardFileLine(int RowNo, DateOnly Date, decimal Amount, string? CurrencyCode, string? Merchant, string? Reference, string? EmployeeNo = null);

public sealed record CardFileProblem(int RowNo, string Column, string Key);

public sealed record CardFileResult(IReadOnlyList<CardFileLine> Lines, IReadOnlyList<CardFileProblem> Problems, IReadOnlyDictionary<string, string[]> FieldErrors);

/// <summary>
/// Reading the rows of a card statement file (slice S1.75d, FR-HRM-EXP-08). Pure. A date is read only in the format the person chose (03/04 is never guessed) and an amount only with a
/// point as the decimal mark and optional commas between thousands; a cell that cannot be read is a problem with its row, never a zero or another day.
/// </summary>
public static partial class CardFileRules
{
    public const long MaxBytes = 5 * 1024 * 1024;

    public const string ColumnMissing = "errors.hrm.card.column_missing";
    public const string DateFormatRequired = "errors.hrm.card.date_format";
    public const string DateUnreadable = "errors.hrm.card.date_unreadable";
    public const string AmountUnreadable = "errors.hrm.card.amount_unreadable";

    public static IReadOnlyList<string> DateFormats { get; } = ["yyyy-MM-dd", "dd/MM/yyyy", "MM/dd/yyyy", "dd-MM-yyyy", "dd.MM.yyyy", "dd-MMM-yyyy"];

    /// <summary>Headers that name what they hold in plain words; anything else the person chooses.</summary>
    public static CardFileColumns Suggest(IReadOnlyList<string> headers)
    {
        string? Find(params string[] names) => headers.FirstOrDefault(h => names.Contains(h.Trim(), StringComparer.OrdinalIgnoreCase));
        return new CardFileColumns(Find("date", "transaction date"), Find("amount", "transaction amount"), Find("currency"), Find("merchant", "description"), Find("reference", "claim number"), Find("employee number", "employee no", "cardholder employee number"));
    }

    public static CardFileResult Read(IReadOnlyList<string> headers, IEnumerable<(int RowNo, string?[] Cells)> rows, CardFileColumns columns, string? dateFormat)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(columns);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        int At(string? name, string field, bool required)
        {
            var at = string.IsNullOrWhiteSpace(name) ? -1 : headers.ToList().FindIndex(h => string.Equals(h.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (at < 0 && (required || !string.IsNullOrWhiteSpace(name)))
            {
                errors["columns." + field] = [ColumnMissing];
            }

            return at;
        }

        var (date, amount, currency, merchant, reference, employee) = (At(columns.Date, "date", true), At(columns.Amount, "amount", true), At(columns.Currency, "currency", false),
            At(columns.Merchant, "merchant", false), At(columns.Reference, "reference", false), At(columns.EmployeeNo, "employeeNo", false));
        if (dateFormat is null || !DateFormats.Contains(dateFormat, StringComparer.Ordinal))
        {
            errors["dateFormat"] = [DateFormatRequired];
        }

        var lines = new List<CardFileLine>();
        var problems = new List<CardFileProblem>();
        if (errors.Count > 0)
        {
            return new CardFileResult(lines, problems, errors);
        }

        foreach (var (rowNo, cells) in rows)
        {
            string? Cell(int at) => at >= 0 && at < cells.Length && !string.IsNullOrWhiteSpace(cells[at]) ? cells[at]!.Trim() : null;
            var dated = DateOnly.TryParseExact(Cell(date), dateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day);
            var text = Cell(amount);
            var value = 0m;
            var valued = text is not null && Money().IsMatch(text)
                && decimal.TryParse(text.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
                && value != 0m;
            if (!dated)
            {
                problems.Add(new CardFileProblem(rowNo, "date", DateUnreadable));
            }

            if (!valued)
            {
                problems.Add(new CardFileProblem(rowNo, "amount", AmountUnreadable));
            }

            if (dated && valued)
            {
                lines.Add(new CardFileLine(rowNo, day, value, Cell(currency)?.ToUpperInvariant(), Cell(merchant), Cell(reference), Cell(employee)));
            }
        }

        return new CardFileResult(lines, problems, errors);
    }

    /// <summary>Plain digits, or groups that end in three digits (1,234,567 and 1,23,456); 12,50 with a decimal comma is not an amount here, it would be read as 1250.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^-?(\d{1,14}|\d{1,3}(,\d{2,3}){0,5},\d{3})(\.\d{1,4})?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.None)]
    private static partial System.Text.RegularExpressions.Regex Money();
}
