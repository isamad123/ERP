using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Retro;

/// <summary>
/// The causes of retroactive differences (slice S1.39a Build item 4; FR-HRM-PAY-06, -16, FR-XM-26, CR-096): consumer <c>hrm.retro_causes</c>, once per event (the
/// inbox), in the dispatcher's transaction, works out the employee's locked periods the cause reaches and writes what is still owed (<see cref="RetroTrueUp"/>):
/// <list type="bullet">
/// <item><c>hrm.compensation.changed</c> (S1.34b): from the revision's first day; the cause is the new compensation row.</item>
/// <item><c>hrm.attendance.adjustment_approved</c> (S1.31, attendance, leave cancellation or overtime of a locked day): the adjustment's locked pay period; the cause is
/// the adjustment.</item>
/// <item><c>hrm.employee_changed</c> with a first affected day in a locked period (CR-096): from that day; the cause is the employment event. A salary revision is
/// left to the compensation event it also raises.</item>
/// </list>
/// A period whose run is not final yet is not touched: its run is calculated again as usual (S1.35b). Nothing is written for no difference.
/// </summary>
public sealed class RetroCauseConsumer(IServiceProvider services, IClock clock) : IEventConsumer
{
    public string Name => RetroCodes.Consumer;

    public bool Accepts(string eventType) => eventType is PayEvents.CompensationChanged or AttendanceLockEvents.AdjustmentApproved or EmploymentEvents.EmployeeChanged;

    public async Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var p = message.Payload;
        var actor = message.Headers.ValueKind == JsonValueKind.Object && message.Headers.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.String && Guid.TryParse(a.GetString(), out var g) ? g : Guid.Empty;
        await using var db = await RetroServices.OnAsync(services, connection, transaction, cancellationToken).ConfigureAwait(false);
        Guid employmentId;
        DateOnly fromDate;
        Guid? only = null;
        RetroCause cause;
        switch (message.EventType)
        {
            case PayEvents.CompensationChanged:
                employmentId = p.GetProperty("employmentId").GetGuid();
                fromDate = Date(p, "earliestDate") ?? Date(p, "validFrom") ?? DateOnly.MinValue;
                cause = new RetroCause(RetroRules.Causes.Compensation, p.GetProperty("assignmentId").GetGuid());
                break;
            case AttendanceLockEvents.AdjustmentApproved:
                employmentId = p.GetProperty("employmentId").GetGuid();
                var adjustmentId = p.GetProperty("adjustmentId").GetGuid();
                only = p.TryGetProperty("originalPayPeriodId", out var op) && op.ValueKind == JsonValueKind.String && Guid.TryParse(op.GetString(), out var opid)
                    ? opid
                    : await (from x in db.Set<AttendanceAdjustment>().AsNoTracking()
                             join ap in db.Set<AttendancePeriod>().AsNoTracking() on x.PeriodId equals ap.Id
                             where x.Id == adjustmentId
                             select (Guid?)ap.PayPeriodId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (only is null)
                {
                    return;
                }

                fromDate = DateOnly.MinValue;
                cause = new RetroCause(RetroRules.Causes.AttendanceAdjustment, adjustmentId);
                break;
            default:
                if (p.TryGetProperty("kind", out var k) && k.GetString() == "salary_revision")
                {
                    return; // its compensation event is the cause (S1.34b raises both)
                }

                employmentId = p.GetProperty("employmentId").GetGuid();
                fromDate = Date(p, "earliestDate") ?? Date(p, "effectiveDate") ?? DateOnly.MinValue;
                cause = new RetroCause(RetroRules.Causes.EmploymentEvent, p.TryGetProperty("eventId", out var ev) && ev.ValueKind == JsonValueKind.String ? ev.GetGuid() : null);
                break;
        }

        var trueUp = new RetroTrueUp(db, [.. services.GetServices<IStatutoryCalculator>().OrderBy(c => c.Code, StringComparer.Ordinal)]);
        await trueUp.RunAsync(employmentId, fromDate, only, cause, actor, clock.UtcNow, write: true, adjust: null, cancellationToken).ConfigureAwait(false);
        if (message.EventType == AttendanceLockEvents.AdjustmentApproved && Date(p, "fromDate") is { } first && Date(p, "toDate") is { } last)
        {
            // G7 (R-3760): lateness is counted per calendar month, so a corrected day also changes deductions of another pay period of that month (weekly pay, a month that runs from the 21st):
            // every period with a deduction of those months, whether this correction takes it back or makes it due again (R-3823).
            var (monthStart, monthEnd) = (LatenessAndOvertime.Month(first).First, LatenessAndOvertime.Month(last).Last);
            var days = await db.Set<AttendancePenalty>().AsNoTracking()
                .Where(x => x.EmploymentId == employmentId && x.WorkDate >= monthStart && x.WorkDate <= monthEnd && x.Status == "applied" && x.Action == PenaltyRule.PayDeduction)
                .Select(x => x.WorkDate).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var other in days.Count > 0 ? await OthersAsync(db, employmentId, only!.Value, days, cancellationToken).ConfigureAwait(false) : [])
            {
                await trueUp.RunAsync(employmentId, DateOnly.MinValue, other, cause, actor, clock.UtcNow, write: true, adjust: null, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The other pay periods the person was paid in that hold one of the days.</summary>
    private static async Task<List<Guid>> OthersAsync(HrmDbContext db, Guid employmentId, Guid only, List<DateOnly> days, CancellationToken ct)
    {
        var (first, last) = (days.Min(), days.Max());
        var periods = await (from x in db.Set<PayResult>().AsNoTracking()
                             join p in db.Set<PayPeriod>().AsNoTracking() on x.PayPeriodId equals p.Id
                             where x.EmploymentId == employmentId && x.PayPeriodId != only && p.StartDate <= last && p.EndDate >= first
                             orderby p.StartDate
                             select new { p.Id, p.StartDate, p.EndDate }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        return [.. periods.Where(p => days.Exists(d => d >= p.StartDate && d <= p.EndDate)).OrderBy(p => p.StartDate).Select(p => p.Id)];
    }

    internal static DateOnly? Date(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && DateOnly.TryParseExact(v.GetString()![..Math.Min(10, v.GetString()!.Length)], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}

/// <summary>
/// The job <c>hrm.retro_calculate</c> (slice S1.39a Build item 1; CR-112): on demand, for the company it is run for, works out again the locked periods from a date of
/// every employee paid in them (or of one employee, or of one pay group's employees) and writes what is still owed, as the payroll person who asked (runs as the
/// requester, needs <c>hrm.pay.run</c>). It catches what no event announced (a bulk change, a run reopened and locked again from its stored snapshot) and is safe to
/// run again: a period already trued up writes nothing. In chunks of employees, each chunk committed with its checkpoint.
/// </summary>
internal sealed class RetroCalculateJob(IClock clock) : IJobHandler
{
    private const int Chunk = 25;
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];
    public const string FromRequired = "errors.hrm.pay.retro.from_required";
    public const string CompanyRequired = "errors.hrm.pay.retro.company_required";

    public string Code => RetroCodes.Job;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var services = job.Services;
        var p = job.Parameters;
        var fromDate = RetroCauseConsumer.Date(p, "from") ?? throw new JobFailedException(FromRequired);
        var company = job.CompanyId ?? throw new JobFailedException(CompanyRequired);
        var only = Uuid(p, "employment_id");
        var group = Uuid(p, "pay_group_id");
        var actor = services.GetRequiredService<ICurrentActor>().UserId;
        var calculators = services.GetServices<IStatutoryCalculator>().OrderBy(c => c.Code, StringComparer.Ordinal).ToList();
        Guid? after = job.Checkpoint is { ValueKind: JsonValueKind.Object } c && c.TryGetProperty("after", out var af) && Guid.TryParse(af.GetString(), out var last) ? last : null;
        int employees = 0, written = 0, incomplete = 0;
        while (true)
        {
            var read = 0;
            var checkpoint = new Leave.WalkCheckpoint { After = after?.ToString("D", CultureInfo.InvariantCulture) };
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                await using var db = await RetroServices.OnAsync(services, connection, transaction, ct).ConfigureAwait(false);
                var query = from x in db.Set<PayResult>().AsNoTracking()
                            join r in db.Set<PayRun>().AsNoTracking() on x.PayRunId equals r.Id
                            join pp in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals pp.Id
                            where r.CompanyId == company && r.Kind == "regular" && Final.Contains(r.Status) && pp.EndDate >= fromDate
                            select new { x.EmploymentId, r.PayGroupId };
                if (only is { } single)
                {
                    query = query.Where(q => q.EmploymentId == single);
                }

                if (group is { } g)
                {
                    query = query.Where(q => q.PayGroupId == g);
                }

                var ids = query.Select(q => q.EmploymentId).Distinct();
                if (after is { } cursor)
                {
                    ids = ids.Where(id => id.CompareTo(cursor) > 0);
                }

                var page = await ids.OrderBy(id => id).Take(Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                var trueUp = new RetroTrueUp(db, calculators);
                foreach (var id in page)
                {
                    var outcome = await trueUp.RunAsync(id, fromDate, null, new RetroCause(RetroRules.Causes.Job, job.RunId), actor, clock.UtcNow, write: true, adjust: null, ct).ConfigureAwait(false);
                    employees++;
                    written += outcome.Written;
                    incomplete += outcome.Periods.Count(x => x.Problems.Count > 0);
                    after = id;
                    checkpoint.After = id.ToString("D", CultureInfo.InvariantCulture);
                }
            }, checkpoint, null, cancellationToken).ConfigureAwait(false);
            if (read < Chunk)
            {
                break;
            }
        }

        await job.LogAsync(incomplete > 0 ? "warning" : "info", string.Create(CultureInfo.InvariantCulture,
            $"{employees} employees from {fromDate:yyyy-MM-dd}: {written} adjustments written, {incomplete} periods could not be worked out."), cancellationToken).ConfigureAwait(false);
    }

    private static Guid? Uuid(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var g) ? g : null;
}
