using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.ReportSchedules;

/// <summary>
/// The job <see cref="ReportScheduleCodes.DeliveryJob"/> (every five minutes, S1.74b2, FR-ADM-OPS-10): for each active schedule that is due it queues one run of <see cref="ReportScheduleRunJob"/>
/// per recipient, acting as that recipient, and sets the next time; then it closes the runs whose export has finished: a finished export tells the recipient (a notice with a link to the export centre,
/// never the file), a failed, refused or expired one is a failed run. Three failed runs in a row pause the schedule (R-1597).
/// </summary>
public sealed class ReportDeliveryJob : IJobHandler
{
    public const int Batch = 100;

    public string Code => ReportScheduleCodes.DeliveryJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var sp = job.Services;
        var now = sp.GetRequiredService<IClock>().UtcNow;
        await using var c = await IdentityDb.OpenAsync(sp.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        var started = await StartDueAsync(c, now, cancellationToken).ConfigureAwait(false);
        var closed = await CloseFinishedAsync(c, now, cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", $"{started} scheduled run(s) started, {closed.Delivered} delivered, {closed.Failed} failed.", cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> StartDueAsync(NpgsqlConnection c, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var due = await Access.ApiClientService.ReadAsync(c, tx, """
            select id, recipients, frequency, run_time, weekday, month_day, time_zone, next_run_at, name from itg.report_schedules
            where status = 'active' and next_run_at <= $1 order by next_run_at, id limit $2 for update skip locked
            """, r => (Id: r.GetGuid(0), Recipients: r.GetFieldValue<Guid[]>(1), Frequency: r.GetString(2), Time: r.GetString(3), Weekday: r.IsDBNull(4) ? (int?)null : r.GetInt32(4),
                Day: r.IsDBNull(5) ? (int?)null : r.GetInt32(5), Zone: r.GetString(6), DueAt: r.GetFieldValue<DateTimeOffset>(7)), ct, now, Batch).ConfigureAwait(false);
        var system = BaselineSeed.SystemUserId;
        foreach (var s in due)
        {
            foreach (var recipient in s.Recipients)
            {
                var runId = Guid.CreateVersion7(now);
                var inserted = await IdentityDb.ExecuteAsync(c, tx, """
                    insert into itg.report_schedule_runs (id, schedule_id, recipient_user_id, due_at, status, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, $4, 'queued', $5, $6, $5, $6, 1) on conflict (schedule_id, recipient_user_id, due_at) do nothing
                    """, ct, runId, s.Id, recipient, s.DueAt, now, system).ConfigureAwait(false);
                if (inserted == 0)
                {
                    continue;
                }

                var jobRun = Guid.CreateVersion7(now);
                await IdentityDb.ExecuteAsync(c, tx, """
                    insert into job.runs (id, definition_id, company_id, status, priority, attempt, parameters, requested_by, actor_user_id, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, d.id, null, 'queued', d.priority, 0, $2, $3, $3, $4, $5, $4, $5, 1 from job.definitions d where d.code = $6
                    """, ct, jobRun, new JsonPayload(new JsonObject { ["runId"] = runId.ToString() }.ToJsonString()), recipient, now, system, ReportScheduleCodes.RunJob).ConfigureAwait(false);
                await JobStore.RaiseAsync(c, tx, JobEvents.RunRequested, "job.run", jobRun, now, new { run_id = jobRun, code = ReportScheduleCodes.RunJob, company_id = (Guid?)null, by = system }, ct).ConfigureAwait(false);
            }

            var next = ReportScheduleRules.NextRun(s.Frequency, s.Time, s.Weekday, s.Day, TimeZoneInfo.FindSystemTimeZoneById(s.Zone), now);
            await IdentityDb.ExecuteAsync(c, tx, "update itg.report_schedules set next_run_at = $2, last_run_at = $3, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1", ct, s.Id, next, now, system).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return due.Count;
    }

    private static async Task<(int Delivered, int Failed)> CloseFinishedAsync(NpgsqlConnection c, DateTimeOffset now, CancellationToken ct)
    {
        var open = await Access.ApiClientService.ReadAsync(c, null, """
            select r.id, r.schedule_id, r.recipient_user_id, s.name, e.status, e.error_key, r.created_at
            from itg.report_schedule_runs r join itg.report_schedules s on s.id = r.schedule_id left join itg.export_jobs e on e.id = r.export_id
            where r.status = 'queued' and (e.status in ('done', 'failed', 'rejected', 'expired') or (r.export_id is null and r.created_at < $1 - interval '1 day'))
            order by r.created_at, r.id limit 500
            """, r => (Run: r.GetGuid(0), Schedule: r.GetGuid(1), User: r.GetGuid(2), Name: r.GetString(3), ExportStatus: r.IsDBNull(4) ? null : r.GetString(4), ExportError: r.IsDBNull(5) ? null : r.GetString(5)), ct, now).ConfigureAwait(false);
        int delivered = 0, failed = 0;
        foreach (var r in open)
        {
            await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
            if (r.ExportStatus == "done")
            {
                await JobStore.RaiseAsync(c, tx, ReportScheduleCodes.ReadyEvent, "itg.report_schedule_run", r.Run, now,
                    new { recipients = new[] { r.User }, schedule_name = r.Name, link = "/admin/exports" }, ct).ConfigureAwait(false);
                await ReportScheduleStore.FinishAsync(c, tx, r.Run, r.Schedule, succeeded: true, null, notified: true, now, ct).ConfigureAwait(false);
                delivered++;
            }
            else
            {
                await ReportScheduleStore.FinishAsync(c, tx, r.Run, r.Schedule, succeeded: false, r.ExportError ?? (r.ExportStatus is null ? "errors.report_schedule.timed_out" : "errors.report_schedule.export_" + r.ExportStatus), notified: false, now, ct).ConfigureAwait(false);
                failed++;
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        return (delivered, failed);
    }
}

/// <summary>
/// The job <see cref="ReportScheduleCodes.RunJob"/>: one recipient's scheduled export. It runs as the recipient, so the export is made by the real export service with the recipient's own permission,
/// data scope and field security. A definition that now needs a reason or a second person's approval (the customer changed the export rules since the schedule was saved) is not made: the run fails with
/// the reason and counts toward pausing the schedule.
/// </summary>
public sealed class ReportScheduleRunJob : IJobHandler
{
    public string Code => ReportScheduleCodes.RunJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var runId = job.Parameters.ValueKind == JsonValueKind.Object && job.Parameters.TryGetProperty("runId", out var p) && p.TryGetGuid(out var g) ? g : throw new InvalidOperationException("The run needs the parameter runId.");
        var sp = job.Services;
        var now = sp.GetRequiredService<IClock>().UtcNow;
        var exports = sp.GetRequiredService<IExportService>();
        await using var c = await IdentityDb.OpenAsync(sp.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        var row = (await Access.ApiClientService.ReadAsync(c, null, """
            select r.schedule_id, r.recipient_user_id, r.status, r.export_id, s.status, s.source, s.format, s.definition::text, s.company_id, s.recipients
            from itg.report_schedule_runs r join itg.report_schedules s on s.id = r.schedule_id where r.id = $1
            """, x => (Schedule: x.GetGuid(0), User: x.GetGuid(1), Status: x.GetString(2), Export: x.IsDBNull(3) ? (Guid?)null : x.GetGuid(3), ScheduleStatus: x.GetString(4), Source: x.GetString(5), Format: x.GetString(6),
                Definition: x.GetString(7), Company: x.GetGuid(8), Recipients: x.GetFieldValue<Guid[]>(9)), cancellationToken, runId).ConfigureAwait(false)).SingleOrDefault();
        if (row.Definition is null || row.Status != "queued" || row.Export is not null)
        {
            await job.LogAsync("warning", "The scheduled run is not waiting; nothing done.", cancellationToken).ConfigureAwait(false);
            return;
        }

        string? error = null;
        Guid? exportId = null;
        if (sp.GetRequiredService<ICurrentActor>().UserId != row.User)
        {
            await job.LogAsync("warning", "The scheduled run belongs to another person; nothing done.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var userActive = await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from iam.users u where id = $1 and status = 'active' and not is_system and " + AccountEnd.OpenSql("u", "$2") + ")", cancellationToken, row.User, await AccountEnd.TodayAsync(c, null, now, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        if (row.ScheduleStatus != "active" || !row.Recipients.Contains(row.User) || !userActive)
        {
            error = userActive ? "errors.report_schedule.not_active" : "errors.report_schedule.recipient_inactive";
        }
        else
        {
            try
            {
                using var doc = JsonDocument.Parse(row.Definition);
                var d = doc.RootElement;
                string? Heading(string? field) => field is not null && d.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Object && labels.TryGetProperty(field, out var h) ? h.GetString() : null;
                var columns = d.TryGetProperty("columns", out var cols) && cols.ValueKind == JsonValueKind.Array ? cols.EnumerateArray().Select(x => new ExportColumnRequest(x.GetString(), Heading(x.GetString()))).ToList() : null;
                var request = UnattendedFiles.WithoutNames(sp.GetServices<IExportRowReader>(), new ExportRequest(row.Source, d.TryGetProperty("query", out var q) ? q.Clone() : null, d.TryGetProperty("search", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null,
                    d.TryGetProperty("sort", out var so) && so.ValueKind == JsonValueKind.String ? so.GetString() : null, columns, row.Format, null, row.Company,
                    d.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : "en")); // R-3902: also for a schedule made before the names were personal
                var check = await exports.CheckAsync(request, cancellationToken).ConfigureAwait(false);
                if (check.NeedsApproval)
                {
                    error = ReportScheduleException.NeedsApproval;
                }
                else if (check.ReasonRequired)
                {
                    error = ReportScheduleException.NeedsReason;
                }
                else
                {
                    exportId = (await exports.StartAsync(request, cancellationToken).ConfigureAwait(false)).Id;
                }
            }
            catch (ExportException e)
            {
                error = e.ErrorKey;
            }
        }

        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (error is null)
        {
            await IdentityDb.ExecuteAsync(c, tx, "update itg.report_schedule_runs set export_id = $2, updated_at = $3, row_version = row_version + 1 where id = $1", cancellationToken, runId, exportId, now).ConfigureAwait(false);
        }
        else
        {
            await ReportScheduleStore.FinishAsync(c, tx, runId, row.Schedule, succeeded: false, error, notified: false, now, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", error is null ? "The scheduled export was started." : "The scheduled export was not started: " + error, cancellationToken).ConfigureAwait(false);
    }
}

internal static class ReportScheduleStore
{
    /// <summary>Closes a run and keeps the schedule's failure count: a delivered run starts it again, a failed one counts, and the schedule is paused at the limit.</summary>
    public static async Task FinishAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid runId, Guid scheduleId, bool succeeded, string? errorKey, bool notified, DateTimeOffset now, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        await IdentityDb.ExecuteAsync(c, tx, """
            update itg.report_schedule_runs set status = $2, error_key = $3, notified_at = case when $4 then $5 else notified_at end, updated_at = $5, updated_by = $6, row_version = row_version + 1 where id = $1
            """, ct, runId, succeeded ? "delivered" : "failed", errorKey, notified, now, system).ConfigureAwait(false);
        var failures = await IdentityDb.ScalarAsync<int>(c, tx, "select consecutive_failures from itg.report_schedules where id = $1 for update", ct, scheduleId).ConfigureAwait(false);
        var (next, pause) = ReportScheduleRules.AfterRun(failures, succeeded, ReportScheduleCodes.PauseAfterFailedRuns);
        await IdentityDb.ExecuteAsync(c, tx, """
            update itg.report_schedules set consecutive_failures = $2, status = case when $3 and status = 'active' then 'paused' else status end,
                   paused_reason = case when $3 and status = 'active' then 'errors.report_schedule.too_many_failures' else paused_reason end, updated_at = $4, updated_by = $5, row_version = row_version + 1
            where id = $1
            """, ct, scheduleId, next, pause, now, system).ConfigureAwait(false);
    }
}

/// <summary>Registration of the report schedule administration (both hosts; the jobs come with the kernel's job handlers).</summary>
public static class ReportScheduleRegistration
{
    public static IServiceCollection AddKernelReportSchedules(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IReportScheduleService, ReportScheduleService>();
        return services;
    }
}
