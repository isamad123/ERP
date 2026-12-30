using Erp.Hrm.Contracts.Attendance;

namespace Erp.Hrm.Application.Attendance;

/// <summary>Pure rules of the PIN at the shared check-in screen (G21, R-3405, R-3407; FR-HRM-ATT-01). No clock and no database; a refusal never says which rule a PIN broke beyond its key.</summary>
public static class KioskPinRules
{
    public const string Invalid = "errors.hrm.attendance.kiosk_pin_invalid";
    public const string TooShort = "errors.hrm.attendance.kiosk_pin_short";
    public const string Easy = "errors.hrm.attendance.kiosk_pin_easy";

    public const int LongestPin = 12;
    public const int ShortestAllowed = 4;
    public const int StartCodeDigits = 8;
    public const int StartCodeDays = 7;
    public const int MostCodesAtOnce = 200;

    /// <summary>Why this PIN cannot be chosen; null when it can. <paramref name="numbers"/> are the person's own kiosk numbers.</summary>
    public static string? Problem(string? pin, int shortest, IReadOnlyCollection<string> numbers)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        if (string.IsNullOrEmpty(pin) || pin.Length > LongestPin || !pin.All(char.IsAsciiDigit))
        {
            return Invalid;
        }

        if (pin.Length < Math.Clamp(shortest, ShortestAllowed, LongestPin))
        {
            return TooShort;
        }

        return IsEasy(pin) || numbers.Any(n => SameNumber(pin, n)) ? Easy : null;
    }

    /// <summary>The straight lines of a keypad, also read backwards; a PIN made of such lines only is easy (147258, 2580).</summary>
    private static readonly string[] KeypadLines = ["123", "456", "789", "147", "258", "369", "159", "357", "2580"];

    /// <summary>
    /// What people choose first and strangers try first (R-3405, R-3832): the same step from digit to digit (777777, 234567, 1357; 9 and 0 are neighbours), a group of up to half the length repeated (1212, 123123), every
    /// digit at least twice in a row (112233), the same read backwards (123321), lines of the keypad (147258), one digit and zeros (500000), and four digits that read as a year from 1900 to 2099, whichever.
    /// </summary>
    public static bool IsEasy(string pin)
    {
        ArgumentException.ThrowIfNullOrEmpty(pin);
        if (Enumerable.Range(0, 10).Any(step => Run(pin, step)) || pin.Skip(1).All(c => c == '0') || Enumerable.Range(0, pin.Length).All(i => pin[i] == pin[^(i + 1)])
            || Enumerable.Range(0, pin.Length).All(i => (i > 0 && pin[i - 1] == pin[i]) || (i < pin.Length - 1 && pin[i + 1] == pin[i])) || IsKeypadLines(pin)
            || (pin.Length == 4 && (pin.StartsWith("19", StringComparison.Ordinal) || pin.StartsWith("20", StringComparison.Ordinal))))
        {
            return true;
        }

        for (var group = 1; group <= pin.Length / 2; group++)
        {
            if (Enumerable.Range(group, pin.Length - group).All(i => pin[i] == pin[i - group]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The first day on which everybody needs a PIN: so many days after the day it was switched on; the same day with 0.
    /// </summary>
    public static DateOnly RequiredFrom(DateOnly switchedOn, int changeoverDays) => switchedOn.AddDays(Math.Max(0, changeoverDays));

    /// <summary>
    /// Since when the switch has been on without a break, from its course: the value at the beginning and the value from each later time on. Null: it is off at the end.
    /// <see cref="DateTimeOffset.MinValue"/>: on for longer than the course goes back.
    /// </summary>
    public static DateTimeOffset? OnSince(bool atStart, IEnumerable<(DateTimeOffset At, bool On)> course)
    {
        ArgumentNullException.ThrowIfNull(course);
        DateTimeOffset? since = atStart ? DateTimeOffset.MinValue : null;
        foreach (var (at, on) in course)
        {
            since = on ? since ?? at : null;
        }

        return since;
    }

    public static string StateOf(bool hasPin, DateTimeOffset? codeUntil, DateTimeOffset now) =>
        hasPin ? KioskPinStates.Set : codeUntil > now ? KioskPinStates.Waiting : KioskPinStates.None;

    private static bool Run(string pin, int step) => Enumerable.Range(1, pin.Length - 1).All(i => (pin[i] - '0') == ((pin[i - 1] - '0' + step) % 10));

    private static bool IsKeypadLines(string rest) => rest.Length == 0 || KeypadLines.SelectMany(l => new[] { l, string.Concat(l.Reverse()) }).Any(l => rest.StartsWith(l, StringComparison.Ordinal) && IsKeypadLines(rest[l.Length..]));

    /// <summary>The digits of the person's number, with or without leading zeros ("K004711" is refused as 4711 and 004711).</summary>
    private static bool SameNumber(string pin, string number)
    {
        var digits = string.Concat(number.Where(char.IsAsciiDigit)).TrimStart('0');
        return digits.Length > 0 && pin.TrimStart('0') == digits;
    }
}
