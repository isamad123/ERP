using System.Security.Cryptography;
using System.Text;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Recruitment;
using Erp.Kernel.Contracts.Audit;
using Erp.Kernel.Contracts.Security;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Attendance;

/// <summary>Whether a company's shared screens ask for a PIN today, and the first day on which everybody needs one (null: it is needed already, or not at all).</summary>
internal sealed record KioskPinRule(string Mode, DateOnly? RequiredFrom)
{
    public bool Asks => Mode != KioskPinModes.Off;
}

/// <summary>One try at a shared screen: the number typed, whose it is, and the time and key under which <see cref="KioskGuard"/> counts the screen's wrong tries.</summary>
internal sealed record KioskTry(Guid CompanyId, string Number, Employment? Found, DateTimeOffset At, byte[] Screen);

/// <summary>What a typed number and PIN came to: they fit or not (never why), whether it counts for the screen, and whether the person who fits has never had a PIN (only in the changeover).</summary>
internal readonly record struct KioskPinCheck(bool Fits, bool Counts, bool HasNone);

/// <summary>
/// The PIN of a person at the shared check-in screen (G21, CR-241, R-3403 to R-3407; FR-HRM-ATT-01). Everything that knows how a PIN is kept, compared and counted stands here. A PIN is keyed with the customer's key
/// together with the employment and then hashed slowly; it is never kept, logged, answered or put into an event. The check of a typed PIN runs inside <see cref="KioskGuard"/>'s transaction, so the tries of one screen
/// follow each other; the same work is done whether the number exists, has a PIN, is paused or not.
/// </summary>
internal sealed class KioskPins(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    AttendanceSettingReader settings,
    ISettingChanges course,
    EmploymentApplier applier,
    IFieldEncryptorProvider encryptors,
    ISlowHashes hashes,
    CareersGate counters,
    IAuditEvents events)
{
    private const string PinPurpose = "hrm.kiosk_pins.pin_hash";
    private const string CodePurpose = "hrm.kiosk_pins.start_code_hash";
    private const string OwnPageLink = "/time/punch";
    internal static readonly string[] CurrentStatuses = ["active", "on_notice"];

    // ------------------------------------------------------------------ the company's rule

    /// <summary>
    /// Whether a PIN is asked (R-3407). The changeover begins with the day the switch was last put on, read from the recorded course of the setting; a switch that has been on for longer than the changeover asks everybody.
    /// </summary>
    public async Task<KioskPinRule> RuleAsync(Guid companyId, CancellationToken ct)
    {
        if (!await settings.BoolAsync(HrmSettingKeys.HrmAttKioskPinEnabled, companyId, ct).ConfigureAwait(false))
        {
            return new KioskPinRule(KioskPinModes.Off, null);
        }

        var now = clock.UtcNow;
        var days = await settings.IntAsync(HrmSettingKeys.HrmAttKioskPinChangeoverDays, companyId, 14, ct).ConfigureAwait(false);
        var start = now.AddDays(-days - 2);
        var steps = new List<(DateTimeOffset, bool)>();
        foreach (var at in await course.ChangeTimesAsync(HrmSettingKeys.HrmAttKioskPinEnabled, companyId, start, now, ct).ConfigureAwait(false))
        {
            steps.Add((at, await OnAtAsync(companyId, at, ct).ConfigureAwait(false)));
        }

        // The switch is on now; a course that does not say since when (it cannot happen while the history is whole) counts from today: nobody is shut out without having been told.
        var since = KioskPinRules.OnSince(await OnAtAsync(companyId, start, ct).ConfigureAwait(false), steps) ?? now;
        if (since == DateTimeOffset.MinValue)
        {
            return new KioskPinRule(KioskPinModes.Required, null);
        }

        var from = KioskPinRules.RequiredFrom(await applier.TodayAsync(companyId, since, ct).ConfigureAwait(false), days);
        return await applier.TodayAsync(companyId, now, ct).ConfigureAwait(false) >= from ? new KioskPinRule(KioskPinModes.Required, null) : new KioskPinRule(KioskPinModes.Changeover, from);
    }

    private async Task<bool> OnAtAsync(Guid companyId, DateTimeOffset at, CancellationToken ct) =>
        (await course.ValueAtAsync(HrmSettingKeys.HrmAttKioskPinEnabled, companyId, at, ct).ConfigureAwait(false))?.ValueKind == System.Text.Json.JsonValueKind.True;

    public Task<int> ShortestAsync(Guid companyId, CancellationToken ct) => settings.IntAsync(HrmSettingKeys.HrmAttKioskPinMinLength, companyId, 6, ct);

    // ------------------------------------------------------------------ who a number belongs to

    /// <summary>The current employment behind a number of the shared screens; null for an unknown number, one that has ended and somebody who left (X1, R-3331: nobody learns which).</summary>
    public async Task<Employment?> FindAsync(Guid companyId, string number, DateOnly today, CancellationToken ct)
    {
        var id = await Numbers(companyId, today).Where(m => m.DeviceUserNo == number).Select(m => (Guid?)m.EmploymentId).FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? Guid.Empty;
        return await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id && CurrentStatuses.Contains(e.Status), ct).ConfigureAwait(false);
    }

    /// <summary>The numbers that work at every shared screen of a company on a day (a number of one device only is not one of them).</summary>
    public IQueryable<DeviceUserMap> Numbers(Guid companyId, DateOnly today) =>
        db.Set<DeviceUserMap>().AsNoTracking().Where(m => m.CompanyId == companyId && m.DeviceId == null && m.ValidFrom <= today && (m.ValidTo == null || m.ValidTo > today));

    // ------------------------------------------------------------------ the check at the screen (inside KioskGuard's transaction)

    /// <summary>
    /// Whether the PIN typed at this screen is the person's. Without a typed PIN only somebody who never had one goes through, and only in the changeover (R-3828: a start code ends a PIN, not the protection): a PIN left
    /// out is no guess, so it does not count for the person; it counts for the screen until the person types the right one.
    /// </summary>
    public async Task<KioskPinCheck> CheckAsync(KioskTry one, string? pin, string mode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(one);
        var (id, row) = await RowAsync(one.Found, ct).ConfigureAwait(false);
        var tries = await TriesAsync(one, row, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(pin))
        {
            var never = one.Found is not null && row?.SetAt is null && mode == KioskPinModes.Changeover;
            if (!never)
            {
                await counters.CountAsync(tries.LeftOut, one.At, 1, one.At, ct).ConfigureAwait(false);
            }

            return new KioskPinCheck(never, tries.Wrong < tries.Limit, never);
        }

        var enc = await encryptors.GetAsync(ct).ConfigureAwait(false);
        var matches = hashes.Matches(Keyed(enc, id, pin), row?.PinHash, row?.HashAlgorithm);
        var (fits, counts) = await SettleAsync(one, row?.PinHash is not null, matches, tries, ct).ConfigureAwait(false);
        return new KioskPinCheck(fits, counts, false);
    }

    /// <summary>
    /// Whether the start code typed at this screen is the person's and still good. It counts wrong tries as <see cref="CheckAsync"/> does. A code is refused at a screen signed in as the person who gave it (R-3827): whoever
    /// hands codes out cannot choose somebody's PIN from their own session, and is told no more than anybody else.
    /// </summary>
    public async Task<(bool Fits, bool Counts)> StartCodeFitsAsync(KioskTry one, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(one);
        var (id, row) = await RowAsync(one.Found, ct).ConfigureAwait(false);
        var enc = await encryptors.GetAsync(ct).ConfigureAwait(false);
        var tries = await TriesAsync(one, row, ct).ConfigureAwait(false);
        var matches = CryptographicOperations.FixedTimeEquals(CodeHash(enc, id, code), row?.StartCodeHash ?? new byte[32]) && row?.StartCodeUntil > clock.UtcNow && row.StartCodeBy != actor.UserId;
        return await SettleAsync(one, row?.StartCodeHash is not null, matches, tries, ct).ConfigureAwait(false);
    }

    private async Task<(Guid Id, KioskPin? Row)> RowAsync(Employment? found, CancellationToken ct)
    {
        var id = found?.Id ?? Guid.Empty;
        return (id, await db.Set<KioskPin>().AsNoTracking().FirstOrDefaultAsync(p => p.EmploymentId == id, ct).ConfigureAwait(false));
    }

    private sealed record Tries(byte[] Key, byte[] LeftOut, int Wrong, int Limit, int Minutes);

    /// <summary>
    /// The wrong tries for this person at this screen within the pause. The key names the state of the row, so a newly chosen PIN or a new start code starts afresh at every screen; an unknown number is counted under
    /// itself, so the same work is done for it. A PIN left out is kept under a key of its own, which only serves to take it off the screen's count again.
    /// </summary>
    private async Task<Tries> TriesAsync(KioskTry one, KioskPin? row, CancellationToken ct)
    {
        var limit = await settings.IntAsync(HrmSettingKeys.HrmAttKioskPinWrongLimit, one.CompanyId, 5, ct).ConfigureAwait(false);
        var minutes = await settings.IntAsync(HrmSettingKeys.HrmAttKioskPinPauseMinutes, one.CompanyId, 15, ct).ConfigureAwait(false);
        var enc = await encryptors.GetAsync(ct).ConfigureAwait(false);
        var who = one.Found is null ? "number:" + one.Number : $"{one.Found.Id:D}:{row?.RowVersion ?? 0}";
        byte[] Under(string kind) => enc.BlindIndex(Encoding.UTF8.GetBytes($"{kind}:{actor.UserId:D}:{one.CompanyId:D}:{who}"), CareersGate.KeyPurpose);
        var key = Under("kiosk-pin");
        var since = one.At.AddMinutes(-minutes);
        var wrong = await db.Set<PublicRateWindow>().AsNoTracking().Where(w => w.KeyHash == key && w.WindowStart > since).SumAsync(w => w.Calls, ct).ConfigureAwait(false);
        return new Tries(key, Under("kiosk-left-out"), wrong, limit, minutes);
    }

    /// <summary>
    /// The outcome of one try. A paused number is refused like a wrong try, the right PIN included, and nothing more is counted for it, neither for the person, so nobody can lengthen the pause, nor for the screen, so one
    /// person who goes on trying does not stop it for everybody (R-3830; unknown numbers pause the same way, so nothing shows). The right one clears the person's count and takes the person's own wrong tries off the
    /// screen's.
    /// </summary>
    private async Task<(bool Fits, bool Counts)> SettleAsync(KioskTry one, bool has, bool matches, Tries tries, CancellationToken ct)
    {
        var paused = tries.Wrong >= tries.Limit;
        if (one.Found is not null && has && matches && !paused)
        {
            foreach (var mine in new[] { tries.Key, tries.LeftOut })
            {
                await ForgiveAsync(one.Screen, mine, ct).ConfigureAwait(false);
            }

            return (true, false);
        }

        // What is older than any pause; a row another screen is clearing away at the same moment is left to it, so two screens never wait for each other.
        await db.Database.ExecuteSqlInterpolatedAsync($"delete from hrm.public_rate_windows where id in (select id from hrm.public_rate_windows where window_start < {one.At.AddHours(-2)} for update skip locked)", ct).ConfigureAwait(false);
        if (paused)
        {
            return (false, false);
        }

        await counters.CountAsync(tries.Key, one.At, 1, one.At, ct).ConfigureAwait(false);
        if (one.Found is not null && has && tries.Wrong + 1 >= tries.Limit)
        {
            await TellAsync(KioskPinEvents.Paused, one.Found, new { company_id = one.CompanyId, screen_user_id = actor.UserId, wrong_tries = tries.Wrong + 1, minutes = tries.Minutes }, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return (false, true);
    }

    /// <summary>Takes the tries counted under one key off the screen's count, time by time (both are counted at the same time of the same try), and forgets them.</summary>
    private async Task ForgiveAsync(byte[] screen, byte[] mine, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            delete from hrm.public_rate_windows s using hrm.public_rate_windows m
            where s.key_hash = {screen} and m.key_hash = {mine} and s.window_start = m.window_start and s.calls <= m.calls
            """, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            update hrm.public_rate_windows s set calls = s.calls - m.calls from hrm.public_rate_windows m
            where s.key_hash = {screen} and m.key_hash = {mine} and s.window_start = m.window_start
            """, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"delete from hrm.public_rate_windows where key_hash = {mine}", ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ choosing and ending (the caller's transaction; it saves)

    /// <summary>Changes to one person's PIN follow each other, wherever they come from.</summary>
    public Task LockAsync(Guid employmentId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.kiosk_pin:" + employmentId.ToString("D")}, 0))", ct);

    /// <summary>The person's new PIN; an earlier one and a waiting start code end with it.</summary>
    public async Task ChooseAsync(Employment employment, string pin, string via, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(employment);
        var enc = await encryptors.GetAsync(ct).ConfigureAwait(false);
        var hash = hashes.Hash(Keyed(enc, employment.Id, pin));
        var now = clock.UtcNow;
        var row = await TrackedAsync(employment.Id, now, ct).ConfigureAwait(false);
        (row.PinHash, row.HashAlgorithm, row.SetAt, row.SetVia) = (hash, hashes.Algorithm, now, via);
        (row.StartCodeHash, row.StartCodeUntil, row.StartCodeBy) = (null, null, null);
        var details = new { company_id = employment.CompanyId, via };
        if (via == KioskPinPlaces.SharedScreen)
        {
            await TellAsync(KioskPinEvents.Chosen, employment, details, ct).ConfigureAwait(false); // whoever held the start code chose it: the person hears of it (R-3827)
        }
        else
        {
            await RecordAsync(KioskPinEvents.Chosen, employment.Id, details, ct).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A new start code for the person, answered once and kept only as a keyed hash. An earlier PIN and an earlier code end at once; that there was a PIN stays (<c>set_at</c>), so the number alone is not enough again (R-3828).</summary>
    public async Task<(string Code, DateTimeOffset Until)> GiveStartCodeAsync(Employment employment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(employment);
        var enc = await encryptors.GetAsync(ct).ConfigureAwait(false);
        var code = RandomNumberGenerator.GetString("0123456789", KioskPinRules.StartCodeDigits);
        var now = clock.UtcNow;
        var until = now.AddDays(KioskPinRules.StartCodeDays);
        var row = await TrackedAsync(employment.Id, now, ct).ConfigureAwait(false);
        (row.PinHash, row.HashAlgorithm) = (null, null);
        (row.StartCodeHash, row.StartCodeUntil, row.StartCodeBy) = (CodeHash(enc, employment.Id, code), until, actor.UserId);
        await TellAsync(KioskPinEvents.StartCodeGiven, employment, new { company_id = employment.CompanyId, until }, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (code, until);
    }

    private async Task<KioskPin> TrackedAsync(Guid employmentId, DateTimeOffset now, CancellationToken ct)
    {
        if (await db.Set<KioskPin>().FirstOrDefaultAsync(p => p.EmploymentId == employmentId, ct).ConfigureAwait(false) is { } row)
        {
            EmploymentApplier.Bump(row, now, actor.UserId);
            return row;
        }

        var made = new KioskPin { Id = Guid.CreateVersion7(now), EmploymentId = employmentId, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1 };
        db.Add(made);
        return made;
    }

    // ------------------------------------------------------------------ keys and events

    /// <summary>The PIN of this person under the customer's key: what is hashed slowly. Without the key a stolen row cannot be tried out, and a row copied to another person does not fit (R-3404).</summary>
    private static string Keyed(IFieldEncryptor enc, Guid employmentId, string pin) => Convert.ToHexString(enc.BlindIndex(Encoding.UTF8.GetBytes($"{employmentId:D}|{pin}"), PinPurpose));

    private static byte[] CodeHash(IFieldEncryptor enc, Guid employmentId, string code) => enc.BlindIndex(Encoding.UTF8.GetBytes($"{employmentId:D}|{code}"), CodePurpose);

    private Task RecordAsync(string type, Guid employmentId, object details, CancellationToken ct) =>
        events.RecordAsync(type, KioskPinEvents.AggregateType, employmentId, details, db.Database.CurrentTransaction!.GetDbTransaction(), ct);

    /// <summary>The security event, and a notice to the person when they can sign in.</summary>
    private async Task TellAsync(string type, Employment employment, object details, CancellationToken ct)
    {
        await RecordAsync(type, employment.Id, details, ct).ConfigureAwait(false);
        if (employment.UserRef is { } user)
        {
            applier.RaiseFor(type, KioskPinEvents.AggregateType, employment.Id, clock.UtcNow, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["employee_user_id"] = user,
                ["company_id"] = employment.CompanyId,
                ["link"] = OwnPageLink,
            });
        }
    }
}
