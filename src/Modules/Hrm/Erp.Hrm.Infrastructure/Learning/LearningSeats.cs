using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Learning;

/// <summary>Seat rules shared by the learning service and the end of the approval (both run under the session's lock, in their own transaction).</summary>
internal static class LearningSeats
{
    /// <summary>Raises one learning event for a person (same transaction): the person's user is the audience (a person without a user link is not notified).</summary>
    public static void Raise(EmploymentApplier applier, Guid actor, string type, CourseSession session, Course course, Employment employee, DateTimeOffset now, string? reason = null) =>
        applier.RaiseFor(type, LearningEvents.AggregateType, session.Id, now, actor, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["session_id"] = session.Id,
            ["course_id"] = course.Id,
            ["course_name"] = NameOf(course),
            ["employment_id"] = employee.Id,
            ["employee_no"] = employee.EmployeeNo,
            ["employee_user_id"] = employee.UserRef,
            ["start_at"] = session.StartAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture),
            ["venue"] = session.Venue ?? string.Empty,
            ["reason"] = reason ?? string.Empty,
            ["company_id"] = session.CompanyId,
            ["link"] = "/learning/my",
        });

    public static string NameOf(Course course)
    {
        if (course.NameI18n.RootElement.ValueKind == JsonValueKind.Object)
        {
            var names = course.NameI18n.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
            if (names.TryGetValue("en", out var en))
            {
                return en;
            }

            if (names.Count > 0)
            {
                return names.Values.First();
            }
        }

        return course.Code;
    }

    public static async Task<int> TakenAsync(HrmDbContext db, Guid sessionId, CancellationToken ct) =>
        await db.Set<SessionEnrollment>().CountAsync(e => e.SessionId == sessionId && (e.Status == "enrolled" || e.Status == "attended" || e.Status == "completed" || e.Status == "failed" || e.Status == "no_show"), ct).ConfigureAwait(false);

    /// <summary>Seats that came free go to the earliest on the waitlist (LND-02); each person promoted is told. The caller saves.</summary>
    public static async Task PromoteAsync(HrmDbContext db, EmploymentApplier applier, Guid actor, CourseSession session, DateTimeOffset now, CancellationToken ct)
    {
        if (session.Status is "cancelled" or "completed")
        {
            return;
        }

        var taken = await TakenAsync(db, session.Id, ct).ConfigureAwait(false);
        var waiting = await db.Set<SessionEnrollment>().Where(e => e.SessionId == session.Id && e.Status == "waitlisted").ToListAsync(ct).ConfigureAwait(false);
        if (waiting.Count == 0)
        {
            return;
        }

        var course = await db.Set<Course>().AsNoTracking().FirstAsync(c => c.Id == session.CourseId, ct).ConfigureAwait(false);
        foreach (var next in LearningRules.PromotionOrder(waiting.Select(w => new WaitingPerson(w.Id, w.QueuedAt ?? w.CreatedAt))))
        {
            if (!LearningRules.SeatFree(session.Capacity, taken))
            {
                break;
            }

            var row = waiting.First(w => w.Id == next.Id);
            row.Status = "enrolled";
            row.DecidedAt = now;
            EmploymentApplier.Bump(row, now, actor);
            taken++;
            var employee = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, ct).ConfigureAwait(false);
            Raise(applier, actor, LearningEvents.WaitlistPromoted, session, course, employee, now);
        }
    }
}
