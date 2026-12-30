using System.Globalization;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>
/// The daily job <c>hrm.separation_complete</c> (slice S1.25b Build item 10, ruling Q7; FR-HRM-EMP-17, FR-XM-05). When the last working day of an accepted separation is over (in the company's
/// time zone) the employment is separated: a separation event dated the day after the last working day is put into force (status <c>separated</c>, the separation date the last working
/// day, <c>hrm.employee_separated</c> raised once), the separation is completed (never reopened afterwards) and HR is told. When the company's setting
/// <c>hrm.user_link.disable_on_separation</c> is on, the linked user is disabled only after their open approval tasks are handed over: while any remain HR gets a high-priority notice instead
/// and the job tries again every day. Where the company lets leavers sign in for some days, the user is limited instead of disabled (gap part G24, R-3863). A user that holds another current employment (a concurrent job, S1.73a) is never disabled here (review S1.73a H2). Checklist reminders continue until the offboarding checklist is done. Each separation is its own transaction with the job checkpoint; the change log names the job actor.
/// </summary>
internal sealed class SeparationCompletionJob(IClock clock) : IJobHandler
{
    private const int Chunk = 100;
    private const int RetryDays = 90;

    public string Code => SeparationEvents.CompletionJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var accounts = (Disabling: job.Services.GetRequiredService<IUserDisabling>(), Leavers: job.Services.GetRequiredService<ILeaverAccess>());
        var (completed, disabled, waiting, refusedCount, kept) = (0, 0, 0, 0, 0);

        // Pass 1: accepted separations whose last working day is over, a company's own date deciding.
        var horizon = DateOnly.FromDateTime(context.Now.UtcDateTime).AddDays(1);
        Guid? after = null;
        while (true)
        {
            var read = 0;
            var start = after;
            var toDisable = new List<Leaving>();
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                toDisable.Clear();
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var query = db.Set<Separation>().Where(s => s.Status == SeparationStatuses.Accepted && s.LastWorkingDay != null && s.LastWorkingDay <= horizon);
                if (start is { } cursor)
                {
                    query = query.Where(s => s.Id.CompareTo(cursor) > 0);
                }

                var page = await query.OrderBy(s => s.Id).Take(Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                var approvals = job.Services.GetRequiredService<IWorkflowQueries>();
                foreach (var separation in page)
                {
                    after = separation.Id;
                    var today = await context.TodayAsync(applier, separation.CompanyId, ct).ConfigureAwait(false);
                    if (separation.LastWorkingDay!.Value >= today)
                    {
                        continue; // the last working day is not over yet
                    }

                    await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where id = {separation.EmploymentId} for update", ct).ConfigureAwait(false);
                    var employment = await db.Set<Employment>().FirstAsync(e => e.Id == separation.EmploymentId, ct).ConfigureAwait(false);
                    if (employment.Status is "active" or "on_notice")
                    {
                        var (evt, refused) = await EmploymentEventWriter.RecordAsync(db, applier, employment, EmploymentApplier.SeparationKind, separation.Kind, separation.LastWorkingDay.Value.AddDays(1), separation.ReasonNote, today, context.Now, context.Actor, ct).ConfigureAwait(false);
                        if (evt is null)
                        {
                            refusedCount++;
                            await job.LogAsync("warning", $"Separation {separation.Id} was not completed: {refused}.", ct).ConfigureAwait(false);
                            continue;
                        }

                        separation.EventId = evt.Id;
                    }

                    separation.Status = SeparationStatuses.Completed;
                    separation.CompletedAt = context.Now;
                    EmploymentApplier.Bump(separation, context.Now, context.Actor);
                    applier.RaiseFor(SeparationEvents.Completed, SeparationEvents.AggregateType, separation.Id, context.Now, context.Actor, SeparationLifecycle.Payload(separation, employment));
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    completed++;
                    if (employment.UserRef is { } user && await DisableWantedAsync(context, separation.CompanyId, ct).ConfigureAwait(false))
                    {
                        // The user stays while it holds another current employment, in any company (review S1.73a H2, FR-HRM-EMP-13): a concurrent job continues.
                        if (await OtherCurrentAsync(db, user, employment.Id, ct).ConfigureAwait(false))
                        {
                            kept++;
                            await job.LogAsync("info", $"The user of separation {separation.Id} stays enabled: it holds another current employment.", ct).ConfigureAwait(false);
                            continue;
                        }

                        if ((await approvals.OpenApprovalsOfAsync(user, transaction, ct).ConfigureAwait(false)).TasksToDecide.Count > 0)
                        {
                            waiting++;
                            RaiseHandover(applier, separation, employment, context, (await approvals.OpenApprovalsOfAsync(user, transaction, ct).ConfigureAwait(false)).TasksToDecide.Count);
                            await db.SaveChangesAsync(ct).ConfigureAwait(false);
                        }
                        else
                        {
                            toDisable.Add(new Leaving(separation.Id, user, separation.CompanyId, separation.LastWorkingDay.Value));
                        }
                    }
                }
            }, null, null, cancellationToken).ConfigureAwait(false);
            disabled += await DisableAsync(job, context, accounts, toDisable, cancellationToken).ConfigureAwait(false);
            if (read < Chunk)
            {
                break;
            }
        }

        // Pass 2: completed separations whose user is still to be disabled (their open tasks were handed over since).
        var since = context.Now.AddDays(-RetryDays);
        var retry = new List<Leaving>();
        var (reader, readerApplier) = context.OpenReader();
        await using (reader)
        {
            var approvals = job.Services.GetRequiredService<IWorkflowQueries>();
            var rows = await reader.Set<Separation>().AsNoTracking().Where(s => s.Status == SeparationStatuses.Completed && s.UserDisabledAt == null && s.AccessLimitedAt == null && s.CompletedAt >= since)
                .OrderBy(s => s.Id).Take(2000).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var s in rows)
            {
                var user = await reader.Set<Employment>().AsNoTracking().Where(e => e.Id == s.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                _ = readerApplier;
                if (user is { } u && await DisableWantedAsync(context, s.CompanyId, cancellationToken).ConfigureAwait(false)
                    && !await OtherCurrentAsync(reader, u, s.EmploymentId, cancellationToken).ConfigureAwait(false)
                    && (await approvals.OpenApprovalsOfAsync(u, null, cancellationToken).ConfigureAwait(false)).TasksToDecide.Count == 0)
                {
                    retry.Add(new Leaving(s.Id, u, s.CompanyId, s.LastWorkingDay ?? DateOnly.MinValue));
                }
            }
        }

        disabled += await DisableAsync(job, context, accounts, retry, cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture, $"{completed} separations completed, {disabled} users disabled or limited to their own settlement, payslips and certificates, {waiting} waiting for open tasks to be handed over, {kept} kept for another current employment, {refusedCount} refused by the timeline."), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether the user is linked to another employment that is still current (any company of the customer); such a user is never disabled by this separation.</summary>
    private static Task<bool> OtherCurrentAsync(HrmDbContext db, Guid user, Guid ended, CancellationToken ct) =>
        db.Set<Employment>().AsNoTracking().AnyAsync(e => e.UserRef == user && e.Id != ended && (e.Status == "pre_joining" || e.Status == "active" || e.Status == "on_notice"), ct);

    private static async Task<bool> DisableWantedAsync(DocumentJobContext context, Guid company, CancellationToken ct) =>
        (await context.SettingAsync(Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmUserLinkDisableOnSeparation, company, ct).ConfigureAwait(false)).ValueKind != System.Text.Json.JsonValueKind.False;

    private static void RaiseHandover(EmploymentApplier applier, Separation separation, Employment employment, DocumentJobContext context, int open) =>
        applier.RaiseFor(SeparationEvents.HandoverNeeded, SeparationEvents.AggregateType, separation.Id, context.Now, context.Actor, SeparationLifecycle.Payload(separation, employment, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["open_tasks"] = open.ToString(CultureInfo.InvariantCulture),
        }));

    private sealed record Leaving(Guid Separation, Guid User, Guid Company, DateOnly LastWorkingDay);

    /// <summary>
    /// Ends the sign-in of each user (the kernel keeps the last tenant administrator) and records the time on the separation; a user already disabled counts as done. Where the company gives leavers a number
    /// of days (<c>hrm.sep.leaver_access_days</c>; gap part G24, R-3863), the sign-in is limited to their own settlement, payslips and tax certificates until then, and disabled when these days are over
    /// already; the daily job of the accounts disables it after the last of them.
    /// </summary>
    private static async Task<int> DisableAsync(IJobExecution job, DocumentJobContext context, (IUserDisabling Disabling, ILeaverAccess Leavers) accounts, IReadOnlyList<Leaving> users, CancellationToken ct)
    {
        var done = 0;
        foreach (var (separationId, user, company, last) in users)
        {
            var setting = await context.SettingAsync(Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmSepLeaverAccessDays, company, ct).ConfigureAwait(false);
            var days = setting.ValueKind == System.Text.Json.JsonValueKind.Number && setting.TryGetInt32(out var n) ? n : 0;
            var limited = days > 0 ? await accounts.Leavers.LimitAsync(user, last.AddDays(days), "separation", ct).ConfigureAwait(false) : LeaverAccessOutcome.NotOpen;
            if (limited == LeaverAccessOutcome.NotAllowed
                || (limited == LeaverAccessOutcome.NotOpen && await accounts.Disabling.DisableAsync(user, "separation", ct).ConfigureAwait(false) is UserDisableOutcome.NotAllowed))
            {
                await job.LogAsync("warning", $"The user of separation {separationId} could not be disabled.", ct).ConfigureAwait(false);
                continue;
            }

            await job.CommitChunkAsync(async (connection, transaction, c) =>
            {
                var (db, _) = context.Open(connection);
                await using var __ = db;
                await db.Database.UseTransactionAsync(transaction, c).ConfigureAwait(false);
                var row = await db.Set<Separation>().FirstAsync(s => s.Id == separationId, c).ConfigureAwait(false);
                if (limited is LeaverAccessOutcome.Limited or LeaverAccessOutcome.AlreadyLimited)
                {
                    row.AccessLimitedAt = context.Now;
                }
                else
                {
                    row.UserDisabledAt = context.Now;
                }

                EmploymentApplier.Bump(row, context.Now, context.Actor);
                await db.SaveChangesAsync(c).ConfigureAwait(false);
            }, null, null, ct).ConfigureAwait(false);
            done++;
        }

        return done;
    }
}
