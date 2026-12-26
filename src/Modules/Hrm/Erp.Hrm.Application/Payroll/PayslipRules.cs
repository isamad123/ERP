using System.Globalization;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// Pure rules of payslips (slice S1.40b; FR-HRM-PAY-28): the password of a protected copy by the customer's rule, the check of a password an employee chooses, and the
/// year-to-date sums. Nothing here reads a database, a clock or a file, and no statutory value is in it (the tax year and the tax figures come from the pay results).
/// </summary>
public static class PayslipRules
{
    /// <summary>Longest password an employee may set.</summary>
    public const int MaxPasswordLength = 128;

    /// <summary>
    /// The password of the rule <c>id_digits_birth_year</c>: the last <paramref name="digits"/> digits of the national ID followed by the four-digit year of birth.
    /// Null when the ID has fewer digits than the rule needs or the year is not a plausible year (the copy is then not made: nothing is guessed).
    /// </summary>
    public static string? IdDigitsBirthYear(string? nationalId, int digits, int? birthYear)
    {
        if (string.IsNullOrWhiteSpace(nationalId) || digits < 1 || birthYear is not { } year || year < 1900 || year > 2200)
        {
            return null;
        }

        var only = new string([.. nationalId.Where(char.IsAsciiDigit)]);
        return only.Length < digits ? null : only[^digits..] + year.ToString("0000", CultureInfo.InvariantCulture);
    }

    /// <summary>Null when the password an employee chose is acceptable; otherwise the refusal's key. No control characters, no leading or trailing blanks, at least <paramref name="minLength"/> characters.</summary>
    public static string? CheckChosen(string? password, int minLength)
    {
        if (string.IsNullOrEmpty(password) || password.Length > MaxPasswordLength || password != password.Trim() || password.Any(char.IsControl))
        {
            return PayslipErrors.PasswordInvalid;
        }

        return password.Length < minLength ? PayslipErrors.PasswordTooShort : null;
    }

    /// <summary>
    /// Year-to-date totals of one employment in one tax year from its results up to and including the period of the slip: the sums of the amounts, and the tax figures of the
    /// latest result: of the latest month the one whose run was locked last, for the lock lets no run through that does not hold the others (R-2149, R-2129). They are already year-to-date figures that
    /// the statutory calculator of the run stored, never worked out here.
    /// </summary>
    public static YearToDate Ytd(IReadOnlyCollection<YtdResult> results, DateOnly upToPeriodStart)
    {
        ArgumentNullException.ThrowIfNull(results);
        var counted = results.Where(r => r.PeriodStart <= upToPeriodStart).OrderBy(r => r.PeriodStart).ThenBy(r => r.LockedAt ?? DateTimeOffset.MinValue).ThenBy(r => r.WorkedOutAt).ToList();
        var last = counted.Count == 0 ? null : counted[^1];
        return new YearToDate(
            counted.Sum(r => r.Gross), counted.Sum(r => r.Deductions), counted.Sum(r => r.Net), counted.Sum(r => r.EmployerCost),
            last?.TaxableIncomeYtd ?? 0m, last?.TaxYtd ?? 0m, counted.Count);
    }
}

/// <summary>One locked result as the year-to-date needs it; <see cref="LockedAt"/> is when its run was locked last, <see cref="WorkedOutAt"/> when it calculated the result, for runs whose log names no lock.</summary>
public sealed record YtdResult(DateOnly PeriodStart, decimal Gross, decimal Deductions, decimal Net, decimal EmployerCost, decimal TaxableIncomeYtd, decimal TaxYtd, DateTimeOffset? LockedAt, DateTimeOffset WorkedOutAt);

/// <summary>Year-to-date totals; <see cref="Periods"/> is how many results they add up.</summary>
public sealed record YearToDate(decimal Gross, decimal Deductions, decimal Net, decimal EmployerCost, decimal TaxableIncomeYtd, decimal TaxYtd, int Periods);
