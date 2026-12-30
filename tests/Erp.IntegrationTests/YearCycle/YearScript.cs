using System.Globalization;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>A basic salary from a date, and the day somebody enters it: entered after a month was locked, that month's difference is paid as arrears.</summary>
internal sealed record PayFrom(DateOnly From, decimal Basic, DateOnly EnteredOn)
{
    /// <summary>Not a new salary: the one of the same first day was typed wrong and is corrected (G7, R-3768).</summary>
    public bool Corrects { get; init; }
}

/// <summary>Leave asked for on a day: its first and last day (working days count), and whether the last day is a half day.</summary>
internal sealed record LeaveAsk(string Type, DateOnly AskedOn, DateOnly First, DateOnly Last, bool LastIsHalf = false);

/// <summary>A loan or advance: how it is repaid and what is asked to change on the way.</summary>
internal sealed record Borrowing(string Type, decimal Principal, int Installments, DateOnly AskedOn, DateOnly FirstMonth)
{
    /// <summary>The day the borrower asks to skip the next installment (it moves to the end), or null.</summary>
    public DateOnly? SkipAskedOn { get; init; }

    /// <summary>The day the borrower asks to settle everything left with the next pay, or null.</summary>
    public DateOnly? SettleAskedOn { get; init; }
}

/// <summary>An expense claim: when it is made, how much, and whether payroll or a payment run of its own pays it.</summary>
internal sealed record Claim(DateOnly MadeOn, decimal Amount, bool ThroughPayroll)
{
    /// <summary>The trip it belongs to: the trip's open advance is set against it.</summary>
    public string? Trip { get; init; }

    /// <summary>The line of the claim that was paid by card, and what the card statement does to it.</summary>
    public CardLine? Card { get; init; }
}

/// <summary>A salary held in a month's run and how it is released: with the next regular run's payment, or by a run of its own in the next month.</summary>
internal sealed record Hold(DateOnly Month, bool ReleasedByOwnRun);

/// <summary>Where a part of a salary goes: a bank account by its IBAN, or cash (<see cref="YearScript.Cash"/>), and its percentage; null takes what is left.</summary>
internal sealed record PayAccount(string Where, decimal? Percent);

/// <summary>The departments of the company in the script's words.</summary>
internal static class Units
{
    public const string Main = "main department";
    public const string Clock = "department of the clock";
    public const string Bonus = "department of the bonus";
    public const string Other = "other department";
}

/// <summary>A one-time amount keyed for a month's regular run (component by its script code).</summary>
internal sealed record OneTime(DateOnly Month, string Component, decimal Amount);

/// <summary>A resignation: the day it is handed in and the last working day.</summary>
internal sealed record Leaving(DateOnly HandedIn, DateOnly LastDay)
{
    /// <summary>Not a resignation: the person goes on in the second company the day after, with service, leave and loan (no final settlement here).</summary>
    public bool ToSecondCompany { get; init; }

    /// <summary>The day the final settlement is worked out and paid when that is before the month is over (gap part G24, B99): the month of the others goes on. Null: on the month's payroll day.</summary>
    public DateOnly? SettledOn { get; init; }
}

/// <summary>What happened at the employer before this one in the tax year.</summary>
internal sealed record EarlierEmployer(decimal Income, decimal Tax);

/// <summary>One person of the script. Everything the simulation does to them and everything the book expects of them follows from this record.</summary>
internal sealed record Story(string Key, string Says, DateOnly Joined, IReadOnlyList<PayFrom> Pay)
{
    /// <summary>Registered for the TEST provident fund and the TEST social contribution from joining.</summary>
    public bool Contributes { get; init; }

    /// <summary>Works by roster and punches (the TEST attendance policy applies).</summary>
    public bool Clock { get; init; }

    /// <summary>The TEST bonus policy applies.</summary>
    public bool BonusRun { get; init; }

    /// <summary>Annual and casual leave taken over from the old system on the first day (nobody who joins later has any).</summary>
    public (decimal Annual, decimal Casual) Opening { get; init; } = (2m, 1m);

    public IReadOnlyList<LeaveAsk> Leave { get; init; } = [];

    public Borrowing? Loan { get; init; }

    public IReadOnlyList<Claim> Claims { get; init; } = [];

    /// <summary>Medical bills under the benefit plans (G8).</summary>
    public IReadOnlyList<Treatment> Treatments { get; init; } = [];

    public IReadOnlyList<Hold> Holds { get; init; } = [];

    public IReadOnlyList<OneTime> OneTimes { get; init; } = [];

    public Leaving? Leaves { get; init; }

    public EarlierEmployer? Before { get; init; }

    public DateOnly? MovesUnitOn { get; init; }

    /// <summary>The month whose payroll leaves this person out: no salary of it, now or later (G29).</summary>
    public DateOnly? LeftOutOf { get; init; }

    public IReadOnlyList<Trip> Trips { get; init; } = [];

    /// <summary>The months in which a part of the salary is paid before the month is over (prepared for CR-201, R-2377).</summary>
    public IReadOnlyList<EarlyPay> Early { get; init; } = [];

    /// <summary>The whole pay is agreed in the TEST second currency (the amounts of <see cref="Pay"/> are in it): one component, no tax and no contribution.</summary>
    public bool Abroad { get; init; }

    /// <summary>What comes along from the first company of the group: the first day of the service, the leave and the rest of the loan; null for everybody hired here.</summary>
    public Brought? From { get; init; }

    /// <summary>The day the years of service count from.</summary>
    public DateOnly ServiceFrom => From?.ServiceFrom ?? Joined;

    /// <summary>The month whose result is reversed before payment and paid again by a correction run, with the basic that should have been paid.</summary>
    public (DateOnly Month, decimal Basic)? Corrected { get; init; }

    /// <summary>A fund withdrawal: the day and the amount.</summary>
    public (DateOnly On, decimal Amount)? Withdraws { get; init; }
}

/// <summary>
/// The TEST ONLY numbers of the simulation (R-2115). <b>All fictional</b>: none stands for any law, tax, fund or company rule (AS-4, R-002, R-235). The company is set up from
/// them through the API; the book reads them as a person would read the company's rule sheet.
/// </summary>
internal static class TestRules
{
    public const decimal HousePercent = 40m;
    public const decimal FuelFixed = 1_500m;
    public const decimal WelfareFixed = 100m;
    public const decimal OvertimePerHour = 250m;
    public const decimal LatePerDay = 300m;
    public const decimal PaidOutLeavePerDay = 1_500m;

    // The TEST medical plan: what it pays in a benefit year, and the month that year starts in.
    public const decimal MedicalYearLimit = 10_000m;
    public const int MedicalYearStartMonth = 7;

    // The TEST fund and social contribution.
    public const decimal FundRate = 0.10m;
    public const decimal SocialEmployee = 0.01m;
    public const decimal SocialEmployer = 0.05m;
    public const decimal SocialCeiling = 60_000m;
    public const decimal FundProfitPercent = 2.5m;

    // The TEST tax table: nothing up to the first bound, then a rate of the excess, then a fixed amount and a higher rate. The second tax year has another top rate.
    public const decimal TaxFree = 600_000m;
    public const decimal TaxMiddle = 1_200_000m;
    public const decimal TaxMiddleRate = 0.05m;
    public const decimal TaxTopFixed = 30_000m;
    public const decimal SeparateRate = 0.10m;

    public static decimal TopRate(int taxYear) => taxYear <= 2031 ? 0.15m : 0.20m;

    // The TEST leave rules.
    public const decimal AnnualPerMonth = 1.5m;
    public const decimal CasualPerYear = 10m;
    public const decimal CarryCap = 5m;
    public const int CarryMonths = 3;
    public const decimal PayOutCap = 3m;

    // The TEST attendance rules: 09:00 to 18:00, one hour break, two late days a month free, overtime one and a half times.
    public const int LateDaysFree = 2;
    public const decimal OvertimeTimes = 1.5m;

    // The TEST notice and settlement rules.
    public const int NoticeDays = 30;
    public const decimal LoanInterestPercent = 12m;
    public const decimal BonusRunPercent = 50m;

    // The TEST company fund.
    public const decimal CompanyFundRate = 0.02m;
    public const decimal CompanyFundBase = 5_000_000m;
}

/// <summary>
/// The fixed calendar and people of the year simulation (slice S1.83, CR-202 part 1; R-2110, R-2111). Pure data: no database, no product type. The simulation carries it out through
/// the API and the book works out from it what must come of it.
/// </summary>
internal sealed partial class YearScript
{
    /// <summary>The day of the next month on which a month's payroll is made (after a leaver of the first days of that month has gone).</summary>
    public const int PayrollDay = 6;

    private YearScript(string seed, int months, IReadOnlyList<Story> people)
    {
        Seed = seed;
        Months = [.. Enumerable.Range(0, months).Select(First.AddMonths)];
        People = people;
    }

    public static DateOnly First { get; } = new(2031, 7, 1);

    public string Seed { get; }

    /// <summary>The first day of each payroll month.</summary>
    public IReadOnlyList<DateOnly> Months { get; }

    public IReadOnlyList<Story> People { get; }

    /// <summary>The month whose run is reopened after its lock, calculated again with a forgotten one-time amount, and locked again; null when none.</summary>
    public (DateOnly Month, string Person, decimal Forgotten)? Reopened { get; private init; }

    /// <summary>The second company of the group (its people's accounts and its report are its own).</summary>
    public bool IsSecond { get; private init; }

    /// <summary>The month whose bonus run pays the TEST bonus policy; null when none.</summary>
    public DateOnly? BonusRunMonth { get; private init; }

    public static DateOnly Day(int year, int month, int day) => new(year, month, day);

    public static DateOnly MonthEnd(DateOnly month) => month.AddMonths(1).AddDays(-1);

    /// <summary>The day a month's payroll is made.</summary>
    public static DateOnly PayrollOn(DateOnly month) => month.AddMonths(1).AddDays(PayrollDay - 1);

    /// <summary>The TEST tax year (July to June) of a month, named by the year it starts in.</summary>
    public static int TaxYear(DateOnly month) => month.Month >= 7 ? month.Year : month.Year - 1;

    public static string Name(DateOnly month) => month.ToString("MMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>Fourteen months, everybody.</summary>
    public static YearScript Full(string seed) => new(seed, 14, [.. Stories(), .. PartTwo(), .. EarlySalary(), .. Crowd(seed, 6), .. Medical(), .. Corrections(), .. SettledWithinTheMonth(), .. LeftOut()])
    {
        Reopened = (Day(2031, 7, 1), "CROWD-1", 2_500m),
        BonusRunMonth = Day(2032, 4, 1),
    };

    /// <summary>Two months and four people for the normal suite (R-2119).</summary>
    public static YearScript Small(string seed) => new(seed, 2, [.. Stories().Where(s => s.Key is "STEADY" or "UNPAID" or "LEAVE"), .. Crowd(seed, 1)]);

    private static PayFrom Since(DateOnly joined, decimal basic) => new(joined, basic, joined);

    private static IEnumerable<Story> Stories()
    {
        var old = Day(2029, 1, 15);
        yield return new Story("STEADY", "Same pay all year; flat-interest loan; withdraws from the fund", old, [Since(old, 100_000m)])
        {
            Contributes = true,
            Opening = (3m, 5m),
            Loan = new Borrowing("flat", 60_000m, 12, Day(2031, 7, 14), Day(2031, 8, 1)),
            Withdraws = (Day(2032, 1, 19), 40_000m),
        };
        yield return new Story("RAISE", "A raise on time, one two months late, one in the middle of a paid month", old,
        [
            Since(old, 80_000m),
            new PayFrom(Day(2031, 10, 1), 90_000m, Day(2031, 9, 25)),
            new PayFrom(Day(2031, 11, 1), 96_000m, Day(2032, 1, 12)),
            new PayFrom(Day(2032, 3, 16), 104_000m, Day(2032, 4, 12)),
        ]);
        yield return new Story("JOINER", "Joins on 16 September; half a month's pay falls on an exact half", Day(2031, 9, 16), [Since(Day(2031, 9, 16), 70_000.05m)]) { Contributes = true };
        yield return new Story("SECONDJOB", "Joins in November with an earlier employer's income and tax", Day(2031, 11, 1), [Since(Day(2031, 11, 1), 150_000m)])
        {
            Before = new EarlierEmployer(500_000m, 10_000m),
        };
        yield return new Story("LEAVER-MID", "Resigns, last day 14 March, a loan still open: final settlement", Day(2028, 2, 1), [Since(Day(2028, 2, 1), 60_000m)])
        {
            Contributes = true,
            Opening = (4m, 2m),
            Loan = new Borrowing("plain", 40_000m, 10, Day(2031, 11, 17), Day(2031, 12, 1)),
            Leaves = new Leaving(Day(2032, 2, 20), Day(2032, 3, 14)),
        };
        yield return new Story("LEAVER-NEXT", "Last day 4 May: April is paid after he left, May by the final settlement", Day(2029, 5, 10), [Since(Day(2029, 5, 10), 55_000m)])
        {
            Leaves = new Leaving(Day(2032, 4, 1), Day(2032, 5, 4)),
        };
        yield return new Story("MOVER", "Moves to another unit on 16 January", old, [Since(old, 65_000m)]) { MovesUnitOn = Day(2032, 1, 16) };
        yield return new Story("REDUCING", "Reducing-balance loan, one installment skipped, settled early", old, [Since(old, 90_000m)])
        {
            Loan = new Borrowing("reducing", 100_000m, 12, Day(2031, 7, 21), Day(2031, 8, 1)) { SkipAskedOn = Day(2031, 11, 10), SettleAskedOn = Day(2032, 2, 10) },
        };
        yield return new Story("ADVANCE", "Salary advance, taken back over three months", old, [Since(old, 50_000m)])
        {
            Loan = new Borrowing("advance", 30_000m, 3, Day(2031, 9, 8), Day(2031, 10, 1)),
        };
        yield return new Story("UNPAID", "Unpaid whole and half days, also in the month of a raise", old, [Since(old, 75_000m), new PayFrom(Day(2031, 12, 16), 81_000m, Day(2031, 12, 5))])
        {
            Contributes = true,
            Leave =
            [
                new LeaveAsk("LWP", Day(2031, 7, 28), Day(2031, 8, 4), Day(2031, 8, 6)),
                new LeaveAsk("LWP", Day(2031, 12, 5), Day(2031, 12, 10), Day(2031, 12, 11)),
                new LeaveAsk("LWP", Day(2031, 12, 5), Day(2031, 12, 22), Day(2031, 12, 22), LastIsHalf: true),
                new LeaveAsk("LWP", Day(2032, 2, 16), Day(2032, 2, 26), Day(2032, 2, 27)),
            ],
        };
        yield return new Story("LEAVE", "Paid leave, carried leave used before and after it expires", old, [Since(old, 61_000m)])
        {
            Opening = (6m, 5m),
            Leave =
            [
                new LeaveAsk("ANNUAL", Day(2031, 8, 4), Day(2031, 8, 11), Day(2031, 8, 13)),
                new LeaveAsk("CASUAL", Day(2031, 10, 6), Day(2031, 10, 8), Day(2031, 10, 9)),
                new LeaveAsk("ANNUAL", Day(2032, 2, 9), Day(2032, 2, 16), Day(2032, 2, 17)),
                new LeaveAsk("ANNUAL", Day(2032, 5, 10), Day(2032, 5, 17), Day(2032, 5, 18)),
            ],
        };
        yield return new Story("CLOCK", "Roster and punches: overtime and late days; a tenth of the pay falls on an exact half", old, [Since(old, 52_000.05m)]) { Contributes = true, Clock = true };
        yield return new Story("CLAIMS", "Expense claims through payroll and through a payment run", old, [Since(old, 58_000m)])
        {
            Claims = [new Claim(Day(2031, 10, 13), 4_250.75m, true), new Claim(Day(2031, 11, 11), 3_100.50m, false)],
        };
        yield return new Story("HELD", "Salary held twice, released with the next month and by a run of its own", old, [Since(old, 62_000m)])
        {
            Holds = [new Hold(Day(2031, 9, 1), false), new Hold(Day(2032, 3, 1), true)],
        };
        yield return new Story("CORRECTED", "October paid wrong, reversed before payment and paid again", old, [Since(old, 71_000m)]) { Corrected = (Day(2031, 10, 1), 74_000m) };
        yield return new Story("BONUS", "An averaged bonus in December and a separately taxed one in April", old, [Since(old, 120_000m)])
        {
            BonusRun = true,
            OneTimes = [new OneTime(Day(2031, 12, 1), "AWARD", 100_000m)],
        };
    }

    /// <summary>Somebody who left in the middle of a month and is settled while it goes on (gap part G24, B99). Last in the list: the place decides where the pay of those after it goes.</summary>
    private static IEnumerable<Story> SettledWithinTheMonth()
    {
        yield return new Story("LEAVER-SOON", "Last day 12 November, settled and paid on the 17th while the month of the others goes on", Day(2028, 6, 1), [Since(Day(2028, 6, 1), 64_000m)])
        {
            Contributes = true,
            Opening = (4m, 2m),
            Loan = new Borrowing("plain", 24_000m, 8, Day(2031, 8, 11), Day(2031, 9, 1)),
            Leaves = new Leaving(Day(2031, 10, 20), Day(2031, 11, 12)) { SettledOn = Day(2031, 11, 17) },
        };
    }

    /// <summary>People whose pay, joining date and unpaid days come from the seed; the same seed always gives the same people.</summary>
    private static IEnumerable<Story> Crowd(string seed, int count)
    {
        for (var n = 1; n <= count; n++)
        {
            var dice = new Dice($"{seed}/{n}");
            var joined = Day(2027 + dice.Next(4), 1 + dice.Next(12), 1 + dice.Next(28));
            var basic = 30_000m + (dice.Next(1_400) * 100m);
            var month = First.AddMonths(1 + dice.Next(10));
            var day = Working(month.AddDays(dice.Next(20)));
            yield return new Story($"CROWD-{n}", "Seeded pay, joining date and unpaid day", joined, [Since(joined, basic)])
            {
                Contributes = n % 2 == 1,
                Opening = (1m + dice.Next(5), 1m + dice.Next(4)),
                Leave = [new LeaveAsk("LWP", day, day, day)],
            };
        }
    }

    public const string Cash = "cash";

    /// <summary>Where a person's pay goes: every fifth is paid in cash, every third in two parts (sixty percent and the rest), the others to one account. Each account is the person's own.</summary>
    public IReadOnlyList<PayAccount> AccountsOf(string person)
    {
        var n = People.Select(p => p.Key).ToList().IndexOf(person) + 1;
        string Account(int part) => Iban((8_300_000_000_000_000L + (IsSecond ? 5_000 : 0) + (n * 10) + part).ToString(CultureInfo.InvariantCulture));
        return n % 5 == 0 ? [new(Cash, null)] : n % 3 == 0 ? [new(Account(1), 60m), new(Account(2), null)] : [new(Account(1), null)];
    }

    /// <summary>An IBAN of a TEST bank: two check digits that make the whole number leave one when divided by 97 (letters count from 10).</summary>
    private static string Iban(string account)
    {
        var rest = 0;
        foreach (var c in "SCBL" + account + "PK00")
        {
            rest = char.IsLetter(c) ? ((rest * 100) + c - 'A' + 10) % 97 : ((rest * 10) + c - '0') % 97;
        }

        return $"PK{98 - rest:00}SCBL{account}";
    }

    /// <summary>The department a person is in on a day.</summary>
    public static string UnitOn(Story s, DateOnly day) => s.Clock ? Units.Clock : s.BonusRun ? Units.Bonus : s.MovesUnitOn <= day ? Units.Other : Units.Main;

    /// <summary>The day itself, or the Monday after a weekend.</summary>
    public static DateOnly Working(DateOnly day)
    {
        while (IsWeekend(day))
        {
            day = day.AddDays(1);
        }

        return day;
    }

    public static bool IsWeekend(DateOnly day) => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    /// <summary>The working days from one day to another, both included.</summary>
    public static IEnumerable<DateOnly> WorkingDays(DateOnly first, DateOnly last)
    {
        for (var d = first; d <= last; d = d.AddDays(1))
        {
            if (!IsWeekend(d))
            {
                yield return d;
            }
        }
    }

    /// <summary>How CLOCK works in a month: the days late (25 minutes) and the days that end two hours after the shift. Fixed by the month, never by chance.</summary>
    public static (IReadOnlyList<DateOnly> Late, IReadOnlyList<DateOnly> Overtime) ClockMonth(DateOnly month)
    {
        var days = WorkingDays(month, MonthEnd(month)).ToList();
        var late = 1 + (month.Month % 4); // one to four late days: some months are within the free ones
        var overtime = month.Month % 3;
        return ([.. days.Skip(2).Take(late)], [.. days.Skip(10).Take(overtime)]);
    }

    /// <summary>A small deterministic number source (SHA-256 of the name and a counter): the same name always gives the same numbers, on every machine and runtime.</summary>
    internal sealed class Dice(string name)
    {
        private int _count;

        public int Next(int below)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name + "#" + _count++.ToString(CultureInfo.InvariantCulture)));
            return (int)(BitConverter.ToUInt32(hash, 0) % (uint)below);
        }
    }
}
