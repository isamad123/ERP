using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>A line of the employee's declaration as saved: an existing pending line (<paramref name="Id"/>) or a new one; kind, declared amount and proof files.</summary>
public sealed record TaxDeclarationLineInput(Guid? Id, string? Kind, decimal? DeclaredAmount, IReadOnlyList<Guid>? FileIds);

/// <summary>The employee's declaration of a tax year as saved (the pending lines; decided lines stay as they are and are not sent).</summary>
public sealed record TaxDeclarationInput(Guid? EmploymentId, IReadOnlyList<TaxDeclarationLineInput>? Lines);

/// <summary>A verifier's decision of one line: <c>verify</c> with the verified amount (never above the declared amount) or <c>reject</c>; a reason when rejected or verified below the declared amount.</summary>
public sealed record TaxLineDecision(string? Decision, decimal? VerifiedAmount, string? Reason);

/// <summary>Previous-employer income of a tax year (slice S1.36b Build item 9): <c>add</c>, <c>change</c> or <c>remove</c> (the last two name the row).</summary>
public sealed record PreviousEmployerInput(string? Action, Guid? Id, int? TaxYear, string? EmployerName, decimal? TaxableIncome, decimal? TaxDeducted, Guid? FileId, long? RowVersion);

/// <summary>The employee's declarations (slice S1.36b Build item 8, FR-HRM-PAY-19) and HR's verification queue.</summary>
public interface ITaxDeclarationService
{
    /// <summary>The caller's own declarations, the current tax year and the credit kinds their tax rule allows.</summary>
    Task<PeopleResult> MineAsync(Guid? employmentId, CancellationToken cancellationToken);

    /// <summary>Saves the pending lines of the caller's own declaration of the current tax year (made when missing; back to draft when it was verified or rejected).</summary>
    Task<PeopleResult> SaveAsync(int taxYear, TaxDeclarationInput input, CancellationToken cancellationToken);

    /// <summary>Sends the caller's declaration for verification (document type <c>hrm.tax_declaration</c>).</summary>
    Task<PeopleResult> SubmitAsync(int taxYear, Guid? employmentId, CancellationToken cancellationToken);

    /// <summary>The declarations in the caller's scope (verifier's queue), by status and tax year.</summary>
    Task<PeopleResult> QueueAsync(string? status, int? taxYear, int page, int pageSize, CancellationToken cancellationToken);

    /// <summary>One declaration as the caller may see it.</summary>
    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A verifier decides one pending line of a submitted declaration (never their own, FR-XM-32); a verified line counts from the next run.</summary>
    Task<PeopleResult> DecideLineAsync(Guid id, Guid lineId, TaxLineDecision decision, CancellationToken cancellationToken);
}

/// <summary>HR's record of an employee's income from previous employers in a tax year (slice S1.36b Build item 9, FR-HRM-PAY-22).</summary>
public interface IPreviousEmployerService
{
    Task<PeopleResult> ListAsync(Guid employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> ChangeAsync(Guid employmentId, PreviousEmployerInput input, CancellationToken cancellationToken);
}

/// <summary>Pure rules of declarations and previous-employer income (slice S1.36b). No tax value: only shapes and limits of the data.</summary>
public static class TaxDeclarationRules
{
    /// <summary>Places of the statutory table columns: bounds and amounts <c>numeric(19,4)</c>, rates <c>numeric(19,10)</c>.</summary>
    public const int AmountPlaces = 4;

    public const int RatePlaces = 10;

    /// <summary>
    /// True when the value fits its column exactly (no more places, no more whole digits): the database would otherwise round it, and a pack would never match what it
    /// installed (review S1.36b finding 8).
    /// </summary>
    public static bool Fits(decimal? value, int places) =>
        value is not { } v || (decimal.Round(v, places) == v && Math.Abs(decimal.Truncate(v)).ToString(System.Globalization.CultureInfo.InvariantCulture).TrimStart('0').Length <= 19 - places);

    public const string Draft = "draft";
    public const string Submitted = "submitted";
    public const string Verified = "verified";
    public const string Rejected = "rejected";
    public const string Pending = "pending";

    public const int MostLines = 50;
    public const int MostFiles = 10;
    public const int ReasonLength = 500;
    public const int EmployerNameLength = 200;

    /// <summary>The largest amount a numeric(19,4) holds with room for sums.</summary>
    public const decimal MostAmount = 999_999_999_999m;

    private const string K = "errors.hrm.tax.";
    public const string Required = "errors.data.required";
    public const string AmountInvalid = K + "amount_invalid";
    public const string KindNotAllowed = K + "kind_not_allowed";
    public const string ProofRequired = K + "proof_required";
    public const string ProofUnknown = K + "proof_unknown";
    public const string TooManyLines = K + "too_many_lines";
    public const string LineDecided = K + "line_decided";
    public const string NoRule = K + "no_rule";
    public const string NotCurrentYear = K + "not_current_year";
    public const string Waiting = K + "declaration_waiting";
    public const string NothingToSubmit = K + "nothing_to_submit";
    public const string NotWaiting = K + "not_waiting";
    public const string OwnDeclaration = K + "own_declaration";
    public const string DecisionInvalid = K + "decision_invalid";
    public const string VerifiedAboveDeclared = K + "verified_above_declared";
    public const string ReasonRequired = K + "reason_required";
    public const string ReasonTooLong = K + "reason_too_long";
    public const string LinesPending = K + "lines_pending";
    public const string NoEmployment = K + "no_employment";
    public const string ActionInvalid = K + "action_invalid";
    public const string EmployerNameInvalid = K + "employer_name_invalid";
    public const string YearInvalid = K + "year_invalid";
    public const string Duplicate = K + "previous_duplicate";
    public const string Changed = K + "previous_changed";
    public const string AmountsHidden = K + "amounts_hidden";

    /// <summary>Every key the declaration and previous-employer services answer with (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        AmountInvalid, KindNotAllowed, ProofRequired, ProofUnknown, TooManyLines, LineDecided, NoRule, NotCurrentYear, Waiting, NothingToSubmit, NotWaiting, OwnDeclaration,
        DecisionInvalid, VerifiedAboveDeclared, ReasonRequired, ReasonTooLong, LinesPending, NoEmployment, ActionInvalid, EmployerNameInvalid, YearInvalid, Duplicate, Changed, AmountsHidden,
    ];

    /// <summary>The tax year a date falls in, by the tax year's start month: the calendar year in which that tax year starts.</summary>
    public static int TaxYearOf(DateOnly day, int startMonth) => day.Month >= startMonth ? day.Year : day.Year - 1;

    /// <summary>A positive amount within the column's range with at most two decimal places (a declared amount, an income), or null when valid.</summary>
    public static string? CheckAmount(decimal? amount, bool zeroAllowed) =>
        amount is not { } a ? Required : a < 0m || (!zeroAllowed && a == 0m) || a > MostAmount || decimal.Round(a, 2) != a ? AmountInvalid : null;

    /// <summary>A verifier's decision, or null when valid.</summary>
    public static (string Field, string Key)? CheckDecision(TaxLineDecision d, decimal declared)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (d.Reason is { Length: > ReasonLength })
        {
            return ("reason", ReasonTooLong);
        }

        switch (d.Decision)
        {
            case "verify":
                if (CheckAmount(d.VerifiedAmount, zeroAllowed: true) is { } problem)
                {
                    return ("verifiedAmount", problem);
                }

                if (d.VerifiedAmount > declared)
                {
                    return ("verifiedAmount", VerifiedAboveDeclared);
                }

                return d.VerifiedAmount < declared && string.IsNullOrWhiteSpace(d.Reason) ? ("reason", ReasonRequired) : null;
            case "reject":
                return string.IsNullOrWhiteSpace(d.Reason) ? ("reason", ReasonRequired) : null;
            default:
                return ("decision", DecisionInvalid);
        }
    }
}

/// <summary>The preview of new table or rule versions (slice S1.36b Build item 10): a calculated or locked run, the versions to substitute and, optionally, the employees.</summary>
public sealed record TaxPreviewInput(Guid? RunId, IReadOnlyList<Guid>? VersionIds, IReadOnlyList<Guid>? EmploymentIds);

/// <summary>A new statutory table version with its rows (slice S1.36b Build item 11, FR-HRM-PAY-21: the customer's override; a pack's goes through the pack handler).</summary>
public sealed record TaxTableInput(string? Code, string? Kind, Guid? CompanyId, DateOnly? ValidFrom, IReadOnlyDictionary<string, string>? Description, IReadOnlyList<TaxTableRowInput>? Rows);

/// <summary>A row of a table version: bounds, fixed amount, rate, key and the currency of the money bounds.</summary>
public sealed record TaxTableRowInput(int? Seq, decimal? LowerBound, decimal? UpperBound, decimal? FixedAmount, decimal? Rate, string? Key, string? CurrencyCode);

/// <summary>
/// The read-only tax services of slice S1.36b: the preview of a new table or tax rule version over a run's stored snapshots (GHR-08, section 17 AC; writes nothing), the
/// plain-language figures of one result's income tax, and the statutory table versions (read, and a customer's new version).
/// </summary>
public interface ITaxPreviewService
{
    Task<PeopleResult> PreviewAsync(TaxPreviewInput input, CancellationToken cancellationToken);

    Task<PeopleResult> ExplainAsync(Guid resultId, CancellationToken cancellationToken);

    Task<PeopleResult> TablesAsync(string? code, CancellationToken cancellationToken);

    Task<PeopleResult> AddTableAsync(TaxTableInput input, CancellationToken cancellationToken);
}
