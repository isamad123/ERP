using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Security;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance;

/// <summary>
/// Choosing a PIN and HR's view of who has one (G21, CR-241, R-3403, R-3407, R-3408; FR-HRM-ATT-01). A person chooses their own PIN, signed in on their own page or at the shared screen with a start code. HR hands out
/// start codes and sees who has none yet; it never sees, chooses or changes a PIN. No answer here carries a PIN, its length or how often it was typed wrong.
/// </summary>
internal sealed class KioskPinService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    IDataScopeFilter scope,
    EmploymentApplier applier,
    KioskGuard kiosk,
    KioskPins pins) : IKioskPinService
{
    /// <summary>The one answer for everything that does not fit at a screen that asks for a PIN (R-3406).</summary>
    public const string Refused = "errors.hrm.attendance.kiosk_refused";
    public const string PinRequired = "errors.hrm.attendance.kiosk_pin_required";
    public const string SwitchedOff = "errors.hrm.attendance.kiosk_pin_off";
    public const string NoNumber = "errors.hrm.attendance.kiosk_pin_no_number";
    public const string OwnCode = "errors.hrm.attendance.kiosk_pin_own_code";
    public const string Nobody = "errors.hrm.attendance.kiosk_pin_nobody";
    public const string Unknown = "errors.hrm.attendance.kiosk_pin_unknown";
    public const string ScreenBusy = "errors.hrm.attendance.kiosk_busy";

    private const int LongestNumber = 40;

    public static PeopleResult Busy { get; } = new(PeopleOutcome.TooMany, ScreenBusy, Extensions: new Dictionary<string, object?> { ["retryAfterSeconds"] = 5 });

    private DbContextScopeSource Source => new(db);

    // ================================================================== at the screen

    public async Task<PeopleResult> KioskAsync(Guid companyId, CancellationToken cancellationToken)
    {
        if (!await MayUseScreenAsync(companyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rule = await pins.RuleAsync(companyId, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { pin = rule.Mode, pinNeededFrom = rule.RequiredFrom, shortest = await pins.ShortestAsync(companyId, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> KioskChoosePinAsync(KioskPinChoiceRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CompanyId is not { } companyId || !await MayUseScreenAsync(companyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!(await pins.RuleAsync(companyId, cancellationToken).ConfigureAwait(false)).Asks)
        {
            return PeopleResult.Invalid(SwitchedOff);
        }

        var number = request.BadgeNo?.Trim();
        if (string.IsNullOrEmpty(number) || number.Length > LongestNumber)
        {
            return PeopleResult.Invalid(AttendanceCaptureService.BadgeRequired);
        }

        // The new PIN is judged by what was typed here only, before anything is looked up: this answer says nothing about the number.
        var pin = request.Pin?.Trim();
        if (await ProblemAsync(pin, companyId, [number], cancellationToken).ConfigureAwait(false) is { } problem)
        {
            return problem;
        }

        var code = string.Concat((request.StartCode ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '-').Take(KioskPinRules.StartCodeDigits + 1));
        var today = await applier.TodayAsync(companyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        try
        {
            var (wait, person) = await kiosk.TryAsync(companyId, async (at, screen) =>
            {
                var found = await pins.FindAsync(companyId, number, today, cancellationToken).ConfigureAwait(false);
                await pins.LockAsync(found?.Id ?? Guid.Empty, cancellationToken).ConfigureAwait(false); // one code makes one PIN
                var (fits, counts) = await pins.StartCodeFitsAsync(new KioskTry(companyId, number, found, at, screen), code, cancellationToken).ConfigureAwait(false);
                if (!fits)
                {
                    return new KioskLook(null, counts);
                }

                await pins.ChooseAsync(found!, pin!, KioskPinPlaces.SharedScreen, cancellationToken).ConfigureAwait(false);
                return new KioskLook(found);
            }, cancellationToken).ConfigureAwait(false);
            if (wait is { } seconds)
            {
                return new PeopleResult(PeopleOutcome.TooMany, AttendanceCaptureService.KioskPaused, Extensions: new Dictionary<string, object?> { ["retryAfterSeconds"] = seconds });
            }

            return person is null ? PeopleResult.NotFound with { Error = Refused } : new PeopleResult(PeopleOutcome.Done, Body: new { chosen = true });
        }
        catch (SlowHashesBusyException)
        {
            db.ChangeTracker.Clear();
            return Busy;
        }
    }

    private async Task<bool> MayUseScreenAsync(Guid companyId, CancellationToken ct) =>
        await permissions.HasPermissionAsync(AttendancePermissions.Kiosk, ct).ConfigureAwait(false)
        && await caller.CoversCompanyAsync(AttendancePermissions.Kiosk, companyId, ct).ConfigureAwait(false);

    private async Task<PeopleResult?> ProblemAsync(string? pin, Guid companyId, IReadOnlyCollection<string> numbers, CancellationToken ct)
    {
        var shortest = await pins.ShortestAsync(companyId, ct).ConfigureAwait(false);
        return KioskPinRules.Problem(pin, shortest, numbers) is { } key ? new PeopleResult(PeopleOutcome.Invalid, key, Extensions: new Dictionary<string, object?> { ["shortest"] = shortest }) : null;
    }

    // ================================================================== one's own page

    public async Task<PeopleResult> OwnAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(AttendancePermissions.Punch, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (employment, _) = await OwnEmploymentAsync(companyId, cancellationToken).ConfigureAwait(false);
        var rule = employment is null ? null : await pins.RuleAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        if (employment is null || rule is not { Asks: true } || (await OwnNumbersAsync(employment, cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { applies = false, hasPin = false, chosenAt = (DateTimeOffset?)null, needed = false, neededFrom = (DateOnly?)null, shortest = (int?)null });
        }

        var row = await db.Set<KioskPin>().AsNoTracking().Where(p => p.EmploymentId == employment.Id).Select(p => new { HasPin = p.PinHash != null, p.SetAt }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var ended = row is { HasPin: false, SetAt: not null }; // the PIN ended with a start code: the number alone is not enough again, in the changeover either (R-3828)
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            applies = true,
            hasPin = row?.HasPin == true,
            chosenAt = row?.HasPin == true ? row.SetAt : null,
            needed = ended || rule.Mode == KioskPinModes.Required,
            neededFrom = ended ? null : rule.RequiredFrom,
            shortest = (int?)await pins.ShortestAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false),
        });
    }

    public async Task<PeopleResult> ChooseOwnAsync(OwnKioskPinRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(AttendancePermissions.Punch, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (employment, failure) = await OwnEmploymentAsync(request.CompanyId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return PeopleResult.Invalid(failure!);
        }

        if (!(await pins.RuleAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false)).Asks)
        {
            return PeopleResult.Invalid(SwitchedOff);
        }

        var numbers = await OwnNumbersAsync(employment, cancellationToken).ConfigureAwait(false);
        if (numbers.Count == 0)
        {
            return PeopleResult.Invalid(NoNumber);
        }

        var pin = request.Pin?.Trim();
        if (await ProblemAsync(pin, employment.CompanyId, numbers, cancellationToken).ConfigureAwait(false) is { } problem)
        {
            return problem;
        }

        try
        {
            await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
            await pins.LockAsync(employment.Id, cancellationToken).ConfigureAwait(false);
            await pins.ChooseAsync(employment, pin!, KioskPinPlaces.OwnPage, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SlowHashesBusyException)
        {
            db.ChangeTracker.Clear();
            return Busy;
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { chosen = true });
    }

    private async Task<(Employment? Employment, string? Failure)> OwnEmploymentAsync(Guid? companyId, CancellationToken ct)
    {
        var found = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && KioskPins.CurrentStatuses.Contains(e.Status) && (companyId == null || e.CompanyId == companyId))
            .OrderBy(e => e.EmployeeNo).Take(2).ToListAsync(ct).ConfigureAwait(false);
        return found.Count switch
        {
            0 => (null, AttendanceCaptureService.NoEmployment),
            1 => (found[0], null),
            _ => (null, AttendanceCaptureService.CompanyRequired),
        };
    }

    private async Task<List<string>> OwnNumbersAsync(Employment employment, CancellationToken ct)
    {
        var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        return await pins.Numbers(employment.CompanyId, today).Where(m => m.EmploymentId == employment.Id).Select(m => m.DeviceUserNo).ToListAsync(ct).ConfigureAwait(false);
    }

    // ================================================================== HR

    public async Task<PeopleResult> ListAsync(Guid companyId, string? state, string? search, int? limit, int? offset, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(KioskPinPermissions.Manage, cancellationToken).ConfigureAwait(false)
            || !await caller.CoversCompanyAsync(KioskPinPermissions.Manage, companyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(companyId, now, cancellationToken).ConfigureAwait(false);
        var rule = await pins.RuleAsync(companyId, cancellationToken).ConfigureAwait(false);
        var numbers = pins.Numbers(companyId, today);
        var people = await scope.ApplyActionAsync(db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == companyId && KioskPins.CurrentStatuses.Contains(e.Status) && numbers.Any(m => m.EmploymentId == e.Id)),
            EmploymentAccess.Scope, KioskPinPermissions.Manage, Source, cancellationToken).ConfigureAwait(false);
        var rows = db.Set<KioskPin>().AsNoTracking();
        var set = people.Where(e => rows.Any(p => p.EmploymentId == e.Id && p.PinHash != null));
        var waiting = people.Where(e => rows.Any(p => p.EmploymentId == e.Id && p.PinHash == null && p.StartCodeUntil > now));
        var none = people.Where(e => !rows.Any(p => p.EmploymentId == e.Id && (p.PinHash != null || p.StartCodeUntil > now)));
        var counts = new
        {
            set = await set.CountAsync(cancellationToken).ConfigureAwait(false),
            waiting = await waiting.CountAsync(cancellationToken).ConfigureAwait(false),
            none = await none.CountAsync(cancellationToken).ConfigureAwait(false),
        };

        var chosen = state switch { KioskPinStates.Set => set, KioskPinStates.Waiting => waiting, KioskPinStates.None => none, _ => people };
        if (search?.Trim() is { Length: > 0 } text)
        {
            var like = "%" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            chosen = chosen.Where(e => EF.Functions.ILike(e.EmployeeNo, like, "\\") || numbers.Any(m => m.EmploymentId == e.Id && EF.Functions.ILike(m.DeviceUserNo, like, "\\")));
        }

        var total = await chosen.CountAsync(cancellationToken).ConfigureAwait(false);
        var page = await chosen.OrderBy(e => e.EmployeeNo).ThenBy(e => e.Id).Skip(Math.Max(0, offset ?? 0)).Take(Math.Clamp(limit ?? 50, 1, KioskPinRules.MostCodesAtOnce))
            .Select(e => new { e.Id, e.EmployeeNo }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = page.ConvertAll(e => e.Id);
        var theirs = (await numbers.Where(m => ids.Contains(m.EmploymentId)).Select(m => new { m.EmploymentId, m.DeviceUserNo }).ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(m => m.EmploymentId, m => m.DeviceUserNo);
        var states = await rows.Where(p => ids.Contains(p.EmploymentId)).Select(p => new { p.EmploymentId, HasPin = p.PinHash != null, p.SetAt, p.StartCodeUntil }).ToDictionaryAsync(p => p.EmploymentId, cancellationToken).ConfigureAwait(false);
        var own = await OwnEmployment.IdsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            pin = rule.Mode,
            pinNeededFrom = rule.RequiredFrom,
            counts,
            total,
            items = page.Select(e =>
            {
                var row = states.GetValueOrDefault(e.Id);
                var word = KioskPinRules.StateOf(row?.HasPin == true, row?.StartCodeUntil, now);
                return new
                {
                    employmentId = e.Id,
                    employeeNo = e.EmployeeNo,
                    numbers = theirs[e.Id].Order(StringComparer.Ordinal),
                    state = word,
                    chosenAt = word == KioskPinStates.Set ? row!.SetAt : null,
                    codeUntil = word == KioskPinStates.Waiting ? row!.StartCodeUntil : null,
                    isOwn = own.Contains(e.Id),
                };
            }),
        });
    }

    public async Task<PeopleResult> GiveStartCodesAsync(KioskStartCodesRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(KioskPinPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var ids = (request.EmploymentIds ?? []).Distinct().Order().ToList(); // in order: two calls at once never wait for each other in a circle
        if (ids.Count is 0 or > KioskPinRules.MostCodesAtOnce)
        {
            return PeopleResult.Invalid(Nobody);
        }

        var own = await OwnEmployment.IdsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        var found = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id) && KioskPins.CurrentStatuses.Contains(e.Status)).ToDictionaryAsync(e => e.Id, cancellationToken).ConfigureAwait(false);
        var numbers = new Dictionary<Guid, List<string>>();
        var asks = new Dictionary<Guid, bool>();
        var refused = new List<object>();
        var people = new List<Employment>();
        var within = 0;
        foreach (var id in ids)
        {
            var person = found.GetValueOrDefault(id);
            if (person is null || !await scope.AllowsActionAsync(person, EmploymentAccess.Scope, KioskPinPermissions.Manage, Source, cancellationToken).ConfigureAwait(false))
            {
                refused.Add(new { employmentId = id, error = Unknown });
                continue;
            }

            within++;
            if (own.Contains(id))
            {
                refused.Add(new { employmentId = id, error = OwnCode });
                continue;
            }

            if (!asks.TryGetValue(person.CompanyId, out var on))
            {
                asks[person.CompanyId] = on = (await pins.RuleAsync(person.CompanyId, cancellationToken).ConfigureAwait(false)).Asks;
            }

            if (!on)
            {
                refused.Add(new { employmentId = id, error = SwitchedOff });
                continue;
            }

            numbers[id] = await OwnNumbersAsync(person, cancellationToken).ConfigureAwait(false);
            if (numbers[id].Count == 0)
            {
                refused.Add(new { employmentId = id, error = Unknown });
                continue;
            }

            people.Add(person);
        }

        if (within == 0)
        {
            return new PeopleResult(PeopleOutcome.NotFound, Unknown); // nobody the caller may give a code to: the same as for somebody who does not exist
        }

        var codes = new List<object>();
        await using (var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false))
        {
            // Everybody's lock first, in order, before the first code is written: a person who is choosing a PIN holds their own and then waits for the change log, which the first code would hold (R-3829).
            foreach (var person in people)
            {
                await pins.LockAsync(person.Id, cancellationToken).ConfigureAwait(false);
            }

            foreach (var person in people)
            {
                var (code, until) = await pins.GiveStartCodeAsync(person, cancellationToken).ConfigureAwait(false);
                codes.Add(new { employmentId = person.Id, employeeNo = person.EmployeeNo, number = numbers[person.Id].Order(StringComparer.Ordinal).First(), code, until });
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { codes, refused });
    }
}
