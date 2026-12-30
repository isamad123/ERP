using System.Text;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Recruitment;
using Erp.Kernel.Contracts.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Attendance;

/// <summary>
/// The limit on wrong numbers of a shared check-in screen (X1, R-3331; FR-HRM-ATT-01). A screen is its signed-in user, as its punches are (R-155). Wrong numbers are counted in the customer's
/// database, one row per time under a keyed hash, so every host sees the same count; <c>hrm.att.kiosk_wrong_limit</c> of them within <c>hrm.att.kiosk_pause_minutes</c> and the screen takes no number,
/// a right one included, until the oldest of them are that long ago. The moment the limit is reached is a security event with the screen's user and the count, never a number that was typed.
/// </summary>
/// <remarks>G21 (R-3830): the look-up says itself whether nothing found counts for the screen, and the right PIN takes the person's own wrong tries off the screen's count.</remarks>
internal sealed class KioskGuard(HrmDbContext db, IClock clock, ICurrentActor actor, AttendanceSettingReader settings, IFieldEncryptorProvider encryptors, CareersGate counters, IAuditEvents events)
{
    /// <summary>
    /// Runs one look-up of a number on this screen: the seconds to wait when the screen is stopped (nothing is looked up then), else what <paramref name="lookUp"/> found; nothing found counts as
    /// wrong unless the look-up says that it does not (<see cref="KioskLook"/>). It is given the time and the screen's key its wrong numbers are counted under. The look-ups of one screen follow each other, so numbers sent at the same time are counted one by one.
    /// </summary>
    public async Task<(int? WaitSeconds, Employment? Found)> TryAsync(Guid companyId, Func<DateTimeOffset, byte[], Task<KioskLook>> lookUp, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lookUp);
        var station = actor.UserId;
        var limit = await settings.IntAsync(HrmSettingKeys.HrmAttKioskWrongLimit, companyId, 10, ct).ConfigureAwait(false);
        var minutes = await settings.IntAsync(HrmSettingKeys.HrmAttKioskPauseMinutes, companyId, 5, ct).ConfigureAwait(false);
        var key = (await encryptors.GetAsync(ct).ConfigureAwait(false)).BlindIndex(Encoding.UTF8.GetBytes("kiosk:" + station.ToString("D")), CareersGate.KeyPurpose);
        await using var tx = await HrmTransactions.BeginAsync(db, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.kiosk:" + station.ToString("D")}, 0))", ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        var since = now.AddMinutes(-minutes);
        var counted = await db.Set<PublicRateWindow>().AsNoTracking().Where(w => w.KeyHash == key && w.WindowStart > since).OrderBy(w => w.WindowStart)
            .Select(w => new { w.WindowStart, w.Calls }).ToListAsync(ct).ConfigureAwait(false);
        var wrong = counted.Sum(w => w.Calls);
        if (wrong >= limit)
        {
            var until = now;
            foreach (var time in counted)
            {
                until = time.WindowStart.AddMinutes(minutes);
                wrong -= time.Calls;
                if (wrong < limit)
                {
                    break;
                }
            }

            return (Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds)), null);
        }

        var look = await lookUp(now, key).ConfigureAwait(false);
        if (look.Found is not null || !look.Counts)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return (null, look.Found);
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"delete from hrm.public_rate_windows where key_hash = {key} and window_start < {now.AddHours(-2)}", ct).ConfigureAwait(false);
        await counters.CountAsync(key, now, 1, now, ct).ConfigureAwait(false); // at its own time, not at the start of its minute: the pause is as long as the setting says (R-3339)
        if (wrong + 1 >= limit)
        {
            await events.RecordAsync(AttendanceSecurityEvents.KioskStopped, "iam.user", station, new { company_id = companyId, wrong_numbers = wrong + 1, minutes }, tx.GetDbTransaction(), ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return (null, null);
    }
}

/// <summary>What one look-up at a shared screen came to: the person, or nobody, and whether nobody counts as a wrong number of the screen.</summary>
internal readonly record struct KioskLook(Employment? Found, bool Counts = true);
