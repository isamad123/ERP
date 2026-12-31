using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.FileExchange;

/// <summary>
/// The job <see cref="FileExchangeCodes.Job"/> (every five minutes, slice S1.74d, FR-KRN-INT-06): queues one step per exchange that is due, as its owner, and moves the files under way on when the import or
/// export centre has finished with them. It opens no folder and reads no file itself.
/// </summary>
public sealed class FileExchangeJob : IJobHandler
{
    public const int Batch = 200;

    /// <summary>A file the import or export centre has not finished after this time is given up.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromDays(1);

    /// <summary>How long a queued delivery may take before it is queued again (its worker stopped); longer than the step's own time limit.</summary>
    internal static readonly TimeSpan DeliveryLease = TimeSpan.FromMinutes(45);

    public string Code => FileExchangeCodes.Job;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var now = job.Services.GetRequiredService<IClock>().UtcNow;
        await using var c = await KernelJobs.OpenAsync(job, cancellationToken).ConfigureAwait(false);
        var started = await StartDueAsync(c, now, cancellationToken).ConfigureAwait(false);
        var moved = await MoveOnAsync(c, now, cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", $"{started} file exchange(s) started, {moved} file(s) moved on.", cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> StartDueAsync(NpgsqlConnection c, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var due = await ApiClientService.ReadAsync(c, tx, """
            select id, owner_user_id, frequency, run_time, weekday, month_day, time_zone, next_run_at from itg.file_exchanges
            where status = 'active' and next_run_at <= $1 order by next_run_at, id limit $2 for update skip locked
            """, r => (Id: r.GetGuid(0), Owner: r.GetGuid(1), Frequency: r.GetString(2), Time: r.GetString(3), Weekday: r.IsDBNull(4) ? (int?)null : r.GetInt32(4), Day: r.IsDBNull(5) ? (int?)null : r.GetInt32(5), Zone: r.GetString(6),
                DueAt: r.GetFieldValue<DateTimeOffset>(7)), ct, now, Batch).ConfigureAwait(false);
        foreach (var e in due)
        {
            // The job engine would refuse the step of an owner who lost the right before it begins, and the exchange would never say so (review of S1.74d, M3): the failure is recorded here.
            if (await FileExchangeStore.OwnerProblemAsync(c, tx, e.Owner, now, ct).ConfigureAwait(false) is { } problem)
            {
                var failed = await FileExchangeStore.AddRunAsync(c, tx, Guid.CreateVersion7(now), e.Id, e.Owner, e.DueAt, "failed", null, null, null, null, null, null, now, ct).ConfigureAwait(false);
                await FileExchangeStore.FinishAsync(c, tx, failed, e.Id, "failed", problem, now, ct).ConfigureAwait(false);
            }
            else
            {
                await FileExchangeStore.QueueStepAsync(c, tx, e.Owner, new JsonObject { ["exchangeId"] = e.Id.ToString(), ["dueAt"] = e.DueAt.ToString("O") }, now, ct).ConfigureAwait(false);
            }

            var next = FileExchangeRules.NextRun(e.Frequency, e.Time, e.Weekday, e.Day, TimeZoneInfo.FindSystemTimeZoneById(e.Zone), now);
            await IdentityDb.ExecuteAsync(c, tx, "update itg.file_exchanges set next_run_at = $2, last_run_at = $3, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1", ct, e.Id, next, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return due.Count;
    }

    private static async Task<int> MoveOnAsync(NpgsqlConnection c, DateTimeOffset now, CancellationToken ct)
    {
        var open = await ApiClientService.ReadAsync(c, null, """
            select r.id, r.exchange_id, r.owner_user_id, r.status, r.created_at, r.next_attempt_at, e.auto_commit and e.owner_user_id = r.owner_user_id, coalesce(e.status = 'paused' and e.paused_reason = $1, false), b.status, coalesce(b.ok_rows, 0), coalesce(b.error_rows, 0) + (select count(*)::int from itg.import_batch_errors n where n.batch_id = b.id and n.message = $2), x.status, x.error_key
            from itg.file_exchange_runs r join itg.file_exchanges e on e.id = r.exchange_id
            left join itg.import_batches b on b.id = r.import_batch_id left join itg.export_jobs x on x.id = r.export_id
            where r.status in ('checking', 'committing', 'exporting') or (r.status = 'attention' and b.status = 'committed') order by r.created_at, r.id limit 1000
            """, r => new Open(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4), r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5), r.GetBoolean(6), r.GetBoolean(7),
                r.IsDBNull(8) ? null : r.GetString(8), r.GetInt32(9), r.GetInt32(10), r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12)), ct, FileExchangeException.PausedByPerson, ImportService.ColumnNotRead).ConfigureAwait(false);
        var moved = 0;
        foreach (var o in open)
        {
            await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
            if (await IdentityDb.ScalarAsync<string?>(c, tx, "select status from itg.file_exchange_runs where id = $1 for update", ct, o.Run).ConfigureAwait(false) != o.Status)
            {
                continue; // another worker moved it on
            }

            if (await MoveAsync(c, tx, o, now, ct).ConfigureAwait(false))
            {
                moved++;
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        return moved;
    }

    private sealed record Open(Guid Run, Guid Exchange, Guid Owner, string Status, DateTimeOffset CreatedAt, DateTimeOffset? NextAttempt, bool AutoCommit, bool Stopped, string? Batch, int OkRows, int Problems, string? Export, string? ExportError);

    private static async Task<bool> MoveAsync(NpgsqlConnection c, NpgsqlTransaction tx, Open o, DateTimeOffset now, CancellationToken ct)
    {
        Task End(string status, string? error = null) => FileExchangeStore.FinishAsync(c, tx, o.Run, o.Exchange, status, error, now, ct);
        switch (o.Status)
        {
            // R-2073: only a file without one wrong row and without a column the template leaves out (review S1.87 M2), of an exchange that says so, is written without a person. After a change of owner the earlier owner's file waits for that person.
            case "checking" when o.Batch == "validated" && o is { AutoCommit: true, Stopped: false, Problems: 0, OkRows: > 0 }:
                if (await FileExchangeStore.OwnerProblemAsync(c, tx, o.Owner, now, ct).ConfigureAwait(false) is not null)
                {
                    await End("attention").ConfigureAwait(false); // its owner can no longer write it: somebody else decides in the import centre
                    return true;
                }

                await IdentityDb.ExecuteAsync(c, tx, "update itg.file_exchange_runs set status = 'committing', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1", ct, o.Run, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
                await FileExchangeStore.QueueStepAsync(c, tx, o.Owner, new JsonObject { ["runId"] = o.Run.ToString() }, now, ct).ConfigureAwait(false);
                return true;
            case "checking" when o.Batch == "validated":
                await End("attention").ConfigureAwait(false);
                return true;
            case "checking" or "committing" or "attention" when o.Batch == "committed":
                await End("done").ConfigureAwait(false); // written by the exchange, or by a person in the import centre
                return true;
            case "checking" or "committing" when o.Batch is "failed" or "rolled_back" or null:
                await End("failed", FileExchangeException.ImportFailed).ConfigureAwait(false);
                return true;
            case "exporting" when o.Stopped:
                await End("failed", FileExchangeException.PausedByPerson).ConfigureAwait(false); // a person stopped the exchange: nothing more leaves
                return true;
            case "exporting" when o.Export == "done" && (o.NextAttempt is null || o.NextAttempt <= now):
                if (await FileExchangeStore.OwnerProblemAsync(c, tx, o.Owner, now, ct).ConfigureAwait(false) is { } problem)
                {
                    await End("failed", problem).ConfigureAwait(false);
                    return true;
                }

                await IdentityDb.ExecuteAsync(c, tx, "update itg.file_exchange_runs set next_attempt_at = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1", ct, o.Run, now + DeliveryLease, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
                await FileExchangeStore.QueueStepAsync(c, tx, o.Owner, new JsonObject { ["runId"] = o.Run.ToString() }, now, ct).ConfigureAwait(false);
                return true;
            case "exporting" when o.Export is "failed" or "rejected" or "expired" or null:
                await End("failed", o.ExportError ?? FileExchangeException.ExportFailed).ConfigureAwait(false);
                return true;
            case var _ when now - o.CreatedAt > Longest:
                await End("failed", FileExchangeException.TimedOut).ConfigureAwait(false);
                return true;
            default:
                return false;
        }
    }
}

/// <summary>
/// The job <see cref="FileExchangeCodes.RunJob"/>: one step of one exchange, as its owner, through the ordinary import and export services, so permission, data scope and field rules are that person's own
/// (R-2072). With <c>exchangeId</c> it takes the waiting files or asks for the export; with <c>runId</c> it writes a checked import or delivers a finished export. One start per exchange and one step per
/// file under way at a time; the files of one exchange do not wait for each other.
/// </summary>
public sealed class FileExchangeRunJob : IJobHandler
{
    public string Code => FileExchangeCodes.RunJob;

    private sealed record Exchange(Guid Id, Guid Company, string Direction, string Transport, Guid? Connector, string Folder, Guid Owner, string? Pattern, Guid? Template, string? FileName, string? Source, string? Format, string? Definition, string Zone, string Status, string Content)
    {
        /// <summary>The statement that says a person paused this exchange; the pause after three failures lets the files under way finish.</summary>
        public const string StoppedSql = "select exists (select 1 from itg.file_exchanges where id = $1 and status = 'paused' and paused_reason = $2)";
    }

    private sealed record Step(IJobExecution Job, NpgsqlConnection C, Exchange E, IServiceProvider Sp, IClock Clock)
    {
        public T Get<T>()
            where T : notnull => Sp.GetRequiredService<T>();
    }

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var runId = Parameter(job, "runId");
        await using var c = await KernelJobs.OpenAsync(job, cancellationToken).ConfigureAwait(false);
        var run = runId is { } id ? (await ApiClientService.ReadAsync(c, null, "select exchange_id, status, due_at, import_batch_id, export_id, attempts, owner_user_id from itg.file_exchange_runs where id = $1",
            r => new Run(id, r.GetGuid(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2), r.IsDBNull(3) ? null : r.GetGuid(3), r.IsDBNull(4) ? null : r.GetGuid(4), r.GetInt32(5), r.GetGuid(6)), cancellationToken, id).ConfigureAwait(false)).SingleOrDefault() : null;
        var exchangeId = run?.Exchange ?? Parameter(job, "exchangeId") ?? throw new InvalidOperationException("The step needs the parameter exchangeId or runId.");
        var e = (await ApiClientService.ReadAsync(c, null, """
            select id, company_id, direction, transport, connector_id, folder, owner_user_id, file_pattern, template_id, file_name, source, format, definition::text, time_zone, status, content from itg.file_exchanges where id = $1
            """, r => new Exchange(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), Id(r, 4), r.GetString(5), r.GetGuid(6), Text(r, 7), Id(r, 8), Text(r, 9), Text(r, 10), Text(r, 11), Text(r, 12), r.GetString(13), r.GetString(14), r.GetString(15)),
            cancellationToken, exchangeId).ConfigureAwait(false)).SingleOrDefault();
        var actor = job.Services.GetRequiredService<ICurrentActor>().UserId;

        // A step is only ever the owner's: the person of the run for a file under way, the present owner for a new start. Anyone may ask for a job by hand; this makes that worthless.
        if (e is null || (run?.Owner ?? e.Owner) != actor || (run is null && e.Status != "active"))
        {
            await job.LogAsync("warning", "The exchange is not active or belongs to another person; nothing done.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var lockKey = run is null ? "file_exchange:" + e.Id.ToString("N") : "file_exchange_run:" + run.Id.ToString("N");
        if (!await IdentityDb.ScalarAsync<bool>(c, null, "select pg_try_advisory_lock(hashtextextended($1, 0))", cancellationToken, lockKey).ConfigureAwait(false))
        {
            if (run is null)
            {
                // The start that is running may have looked at the folder already, so this one is due again at once: never skipped, the next time may be a month away.
                await IdentityDb.ExecuteAsync(c, null, "update itg.file_exchanges set next_run_at = $2 where id = $1 and status = 'active' and next_run_at > $2", cancellationToken, e.Id, DueAt(job, job.Services.GetRequiredService<IClock>())).ConfigureAwait(false);
            }

            await job.LogAsync("info", "The same step is running already.", cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            if (run is not null && await IdentityDb.ScalarAsync<string?>(c, null, "select status from itg.file_exchange_runs where id = $1", cancellationToken, run.Id).ConfigureAwait(false) != run.Status)
            {
                await job.LogAsync("info", "The file has moved on already; nothing done.", cancellationToken).ConfigureAwait(false); // between the reading above and the lock
                return;
            }

            var step = new Step(job, c, e, job.Services, job.Services.GetRequiredService<IClock>());
            if (await FileExchangeStore.OwnerProblemAsync(c, null, actor, step.Clock.UtcNow, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                await FailAsync(step, run, problem, cancellationToken).ConfigureAwait(false);
            }
            else if (run is not null && e.Owner != run.Owner)
            {
                // The export was made with the earlier owner's rights and the destination is now the new owner's choice: it is never sent there.
                await FailAsync(step, run, FileExchangeException.OwnerChanged, cancellationToken).ConfigureAwait(false);
            }
            else if (run is not null && await StoppedAsync(step, cancellationToken).ConfigureAwait(false))
            {
                await StopAsync(step, run, cancellationToken).ConfigureAwait(false);
            }
            else if (run is not null)
            {
                await ContinueAsync(step, run, cancellationToken).ConfigureAwait(false);
            }
            else if (e.Direction == "inbound")
            {
                await TakeAsync(step, DueAt(job, step.Clock), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await AskAsync(step, DueAt(job, step.Clock), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await IdentityDb.ExecuteAsync(c, null, "select pg_advisory_unlock(hashtextextended($1, 0))", CancellationToken.None, lockKey).ConfigureAwait(false);
        }
    }

    private sealed record Run(Guid Id, Guid Exchange, string Status, DateTimeOffset DueAt, Guid? Batch, Guid? Export, int Attempts, Guid Owner);

    private static Task<bool> StoppedAsync(Step s, CancellationToken ct) => IdentityDb.ScalarAsync<bool>(s.C, null, Exchange.StoppedSql, ct, s.E.Id, FileExchangeException.PausedByPerson);

    /// <summary>A person paused the exchange while a file was under way: a checked import waits for a person in the import centre, and a finished export is not sent (review of S1.74d, M4).</summary>
    private static async Task StopAsync(Step s, Run run, CancellationToken ct)
    {
        await using var tx = await s.C.BeginTransactionAsync(ct).ConfigureAwait(false);
        await FileExchangeStore.FinishAsync(s.C, tx, run.Id, s.E.Id, run.Status == "exporting" ? "failed" : "attention", run.Status == "exporting" ? FileExchangeException.PausedByPerson : null, s.Clock.UtcNow, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await s.Job.LogAsync("info", "The exchange was paused by a person; the file goes no further.", ct).ConfigureAwait(false);
    }

    private static async Task FailAsync(Step s, Run? run, string error, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        await using var tx = await s.C.BeginTransactionAsync(ct).ConfigureAwait(false);
        var id = run?.Id ?? await FileExchangeStore.AddRunAsync(s.C, tx, Guid.CreateVersion7(now), s.E.Id, s.E.Owner, DueAt(s.Job, s.Clock), "failed", null, null, null, null, null, null, now, ct).ConfigureAwait(false);
        await FileExchangeStore.FinishAsync(s.C, tx, id, s.E.Id, "failed", error, now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await s.Job.LogAsync("warning", "The file exchange failed: " + error, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ inbound

    private enum Taking
    {
        Taken,
        Known,
        Refused,

        /// <summary>Still being written, or taken by somebody else: the next run looks again.</summary>
        Left,

        /// <summary>The file was dealt with, or could not be claimed, and it cannot be moved: the run has failed, the other files go on.</summary>
        NotMoved,
    }

    private static async Task TakeAsync(Step s, DateTimeOffset dueAt, CancellationToken ct)
    {
        var count = new int[5];
        var beyond = 0;
        string? problem = null;
        try
        {
            await using var folder = await s.Get<FolderOpener>().OpenAsync(s.C, s.E.Transport, s.E.Connector, s.E.Folder, ct).ConfigureAwait(false);
            var waiting = new List<(ExchangeEntry Entry, string Name, bool Again)>();
            foreach (var entry in await folder.ListAsync(ct).ConfigureAwait(false))
            {
                // A file this exchange claimed and did not finish with comes first; only one start of an exchange runs at a time, so nobody else is busy with it.
                if (FileExchangeRules.ClaimedBy(entry.Name, s.E.Id) is { } name)
                {
                    if (FileExchangeRules.Takes(name, s.E.Pattern!))
                    {
                        waiting.Add((entry, name, true));
                    }
                    else
                    {
                        await GiveBackAsync(folder, entry.Name, name, ct).ConfigureAwait(false);
                    }
                }
                else if (FileExchangeRules.Takes(entry.Name, s.E.Pattern!))
                {
                    waiting.Add((entry, entry.Name, false));
                }
            }

            if (waiting.Count > 0)
            {
                await folder.PrepareArchiveAsync(ct).ConfigureAwait(false); // before anything is imported
            }

            var maxBytes = await s.Get<IImportService>().UploadLimitAsync(ct, s.E.Company).ConfigureAwait(false);
            foreach (var (entry, name, again) in waiting.OrderByDescending(f => f.Again).ThenBy(f => f.Entry.ModifiedUtc).ThenBy(f => f.Name, StringComparer.Ordinal))
            {
                if (count.Sum() >= FileExchangeRules.MaxFilesPerRun || await IdentityDb.ScalarAsync<string?>(s.C, null, "select status from itg.file_exchanges where id = $1", ct, s.E.Id).ConfigureAwait(false) != "active")
                {
                    beyond++; // more than one run takes, or paused meanwhile
                    continue;
                }

                count[(int)await TakeOneAsync(s, folder, entry, name, again, maxBytes, dueAt, ct).ConfigureAwait(false)]++;
            }
        }
        catch (FileExchangeFaultException fault)
        {
            problem = fault.ErrorKey;
        }
        catch (ImportException e)
        {
            problem = e.ErrorKey; // the owner may no longer import: said by the run, never a crashed job
        }

        problem ??= count[(int)Taking.NotMoved] > 0 ? FileExchangeFaultException.NotMoved : null;
        await using (var tx = await s.C.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            var now = s.Clock.UtcNow;
            if (problem is not null)
            {
                var id = await FileExchangeStore.AddRunAsync(s.C, tx, Guid.CreateVersion7(now), s.E.Id, s.E.Owner, dueAt, "failed", null, null, null, null, null, null, now, ct).ConfigureAwait(false);
                await FileExchangeStore.EndAsync(s.C, tx, id, "failed", problem, now, ct).ConfigureAwait(false);
            }

            await FileExchangeStore.CountAsync(s.C, tx, s.E.Id, dueAt, problem is not null || count[(int)Taking.Refused] > 0, now, ct).ConfigureAwait(false); // once for the run, however many files it had
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        await s.Job.LogAsync(problem is null ? "info" : "warning", $"{count[(int)Taking.Taken]} file(s) taken, {count[(int)Taking.Known]} taken before, {count[(int)Taking.Refused]} refused, {count[(int)Taking.NotMoved]} not moved, {count[(int)Taking.Left] + beyond} left for the next run"
            + (problem is null ? "." : "; the run failed: " + problem), ct).ConfigureAwait(false);
    }

    /// <summary>Gives a claimed file its own name back. When that is not possible (its sender put another file there, or the server is gone) it keeps the claimed name, and this exchange's next run takes it from there.</summary>
    private static async Task GiveBackAsync(IExchangeFolder folder, string claimed, string name, CancellationToken ct)
    {
        try
        {
            await folder.RenameAsync(claimed, name, ct).ConfigureAwait(false);
        }
        catch (FileExchangeFaultException)
        {
            // It is found again by its claimed name.
        }
    }

    /// <summary>
    /// Two exchanges may look at one folder with patterns that both fit a file: the one that comes first takes it. The other leaves it, as it leaves a file that is still being written, and afterwards it is gone.
    /// The lock is needed beside the claim: some servers rename by making a second name first, and two at once could then both have the file.
    /// </summary>
    private static async Task<Taking> TakeOneAsync(Step s, IExchangeFolder folder, ExchangeEntry entry, string name, bool again, long maxBytes, DateTimeOffset dueAt, CancellationToken ct)
    {
        var key = $"file_exchange_file:{s.E.Transport}:{s.E.Connector:N}:{s.E.Folder}/{name}".ToLowerInvariant(); // some servers do not tell capital letters apart
        if (!await IdentityDb.ScalarAsync<bool>(s.C, null, "select pg_try_advisory_lock(hashtextextended($1, 0))", ct, key).ConfigureAwait(false))
        {
            return Taking.Left;
        }

        try
        {
            var claimed = entry;
            if (!again)
            {
                try
                {
                    claimed = await folder.RenameAsync(name, FileExchangeRules.ClaimName(name, s.E.Id), ct).ConfigureAwait(false);
                }
                catch (FileExchangeFaultException fault) when (fault.ErrorKey is FileExchangeFaultException.FileChanging or FileExchangeFaultException.Refused)
                {
                    return fault.ErrorKey == FileExchangeFaultException.FileChanging ? Taking.Left : Taking.NotMoved;
                }
            }

            return await TakeClaimedAsync(s, folder, claimed, name, again, maxBytes, dueAt, ct).ConfigureAwait(false);
        }
        finally
        {
            await IdentityDb.ExecuteAsync(s.C, null, "select pg_advisory_unlock(hashtextextended($1, 0))", CancellationToken.None, key).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One claimed file: read, hand to the import centre (which scans it for viruses before anything reads it), keep a copy, write the run, and only then move it to the archive. A refusal that is not about the file
    /// gives it back and ends the whole run (R-2088). A worker that stops after the run was written finds the claimed file again, knows its content and only archives it; one that stops between the
    /// upload and the run leaves an unconfirmed import batch behind and takes the file again (docs/runbooks/file-exchange.md, R-2089).
    /// </summary>
    private static async Task<Taking> TakeClaimedAsync(Step s, IExchangeFolder folder, ExchangeEntry file, string name, bool again, long maxBytes, DateTimeOffset dueAt, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        string status = "checking", hash = string.Empty;
        string? error = null;
        Guid? batch = null, copy = null;
        var settled = false;
        try
        {
            try
            {
                var content = await folder.ReadAsync(file, maxBytes, ct).ConfigureAwait(false);
                hash = Convert.ToHexStringLower(SHA256.HashData(content));
                if (await KnownAsync(s, hash, ct).ConfigureAwait(false) is { } known)
                {
                    (status, error) = ("duplicate", known.Undone ? FileExchangeException.TakenBefore : null);
                }
                else if (s.E.Content == FileExchangeCodes.Rates)
                {
                    (status, error, copy) = await TakeRatesAsync(s, name, content, id, ct).ConfigureAwait(false);
                }
                else
                {
                    var imports = s.Get<IImportService>();
                    var view = await imports.UploadAsync(s.E.Template!.Value, name, content, ct, s.E.Company).ConfigureAwait(false);
                    batch = view.Id;
                    copy = await s.Get<ExportFiles>().StoreAsync(content, name, "application/octet-stream", s.E.Company, id, null, ct, FileExchangeCodes.RunsTable, "file_exchange").ConfigureAwait(false);
                    await imports.ValidateAsync(view.Id, ct).ConfigureAwait(false);
                }
            }
            catch (FileExchangeFaultException fault) when (fault.ErrorKey == FileExchangeFaultException.FileChanging)
            {
                return Taking.Left; // its sender is still writing
            }
            catch (FileExchangeFaultException fault) when (fault.ErrorKey == FileExchangeFaultException.FileTooLarge)
            {
                (status, error) = ("failed", fault.ErrorKey);
            }
            catch (ImportException e) when (batch is null && FileExchangeRules.IsAboutTheFile(e.ErrorKey))
            {
                (status, error) = ("failed", e.ErrorKey);
            }
            catch (ImportException e)
            {
                throw new FileExchangeFaultException(e.ErrorKey); // the scanner, the owner's right or the template, not the file: the run fails and every file stays where it is
            }

            // What this exchange knows from its own earlier try is only put away; a second line in the log would say nothing new.
            if (!(again && status == "duplicate" && error is null))
            {
                await using var tx = await s.C.BeginTransactionAsync(ct).ConfigureAwait(false);
                await FileExchangeStore.AddRunAsync(s.C, tx, id, s.E.Id, s.E.Owner, dueAt, status, name, file.Size, hash.Length == 0 ? null : hash, copy, batch, null, now, ct).ConfigureAwait(false);
                if (status != "checking")
                {
                    await FileExchangeStore.EndAsync(s.C, tx, id, status, error, now, ct).ConfigureAwait(false);
                }

                if (error is not null)
                {
                    await FileExchangeStore.TellNotImportedAsync(s.C, tx, id, s.E.Id, onlyFirstOfRun: true, now, ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
            }

            settled = true;
        }
        finally
        {
            if (!settled)
            {
                await GiveBackAsync(folder, file.Name, name, CancellationToken.None).ConfigureAwait(false);
            }
        }

        try
        {
            await folder.ArchiveAsync(file, FileExchangeRules.ArchiveName(name, now, id), ct).ConfigureAwait(false);
        }
        catch (FileExchangeFaultException fault) when (fault.ErrorKey == FileExchangeFaultException.FileChanging)
        {
            await GiveBackAsync(folder, file.Name, name, ct).ConfigureAwait(false); // its sender went on writing into it after it was read: the next run takes the rest as a file of its own
            return Taking.Left;
        }
        catch (FileExchangeFaultException fault) when (!fault.Unreachable)
        {
            return Taking.NotMoved;
        }

        return status switch { "failed" => Taking.Refused, "duplicate" => Taking.Known, _ => Taking.Taken };
    }

    /// <summary>
    /// Whether this exchange took the same content before (R-2073), and whether what it wrote then is no longer so: the import was undone, or later rates replaced it. Such a file is not taken either, but its owner is told.
    /// </summary>
    private static async Task<(bool Undone, bool Known)?> KnownAsync(Step s, string hash, CancellationToken ct)
    {
        var last = (await ApiClientService.ReadAsync(s.C, null, """
            select coalesce(b.status = 'rolled_back', false) or ($3 and exists (select 1 from itg.file_exchange_runs later where later.exchange_id = r.exchange_id and later.status = 'done' and later.sha256 <> r.sha256 and later.created_at > r.created_at))
            from itg.file_exchange_runs r left join itg.import_batches b on b.id = r.import_batch_id
            where r.exchange_id = $1 and r.sha256 = $2 and (r.status in ('checking', 'committing', 'attention', 'done') or b.status in ('committing', 'committed')) order by r.created_at desc, r.id desc limit 1
            """, r => r.GetBoolean(0), ct, s.E.Id, hash, s.E.Content == FileExchangeCodes.Rates).ConfigureAwait(false)).ToList();
        return last.Count == 0 ? null : (last[0], true);
    }

    /// <summary>
    /// A rates file (FR-ADM-LOC-03, R-2081): scanned like an upload, then written whole or not at all by the currency service with the owner's right. The job's log names the refused rows and why, never a value.
    /// </summary>
    private static async Task<(string Status, string? Error, Guid? Copy)> TakeRatesAsync(Step s, string name, byte[] content, Guid id, CancellationToken ct)
    {
        try
        {
            await s.Get<ImportFiles>().GateAsync(content, name, s.E.Company, ct).ConfigureAwait(false);
        }
        catch (ImportRefusedException e)
        {
            throw new ImportException(e.Message, e.Status); // about the file or not: decided in one place
        }

        var result = await s.Get<Application.Org.ICurrencyService>().ImportFeedAsync(content, name, ct).ConfigureAwait(false);
        if (result.Result.Outcome == Application.Access.AccessOutcome.Forbidden)
        {
            throw new FileExchangeFaultException(FileExchangeException.RatesForbidden); // the owner's right is gone, not the file's fault
        }

        var copy = await s.Get<ExportFiles>().StoreAsync(content, name, "application/octet-stream", s.E.Company, id, null, ct, FileExchangeCodes.RunsTable, "file_exchange").ConfigureAwait(false);
        if (result.Result.Outcome == Application.Access.AccessOutcome.Done)
        {
            return ("done", null, copy);
        }

        foreach (var problem in result.Problems.Take(50))
        {
            await s.Job.LogAsync("warning", $"rates file, row {problem.Row}: {problem.Error}", ct).ConfigureAwait(false);
        }

        return ("failed", result.Result.Error, copy);
    }

    // ------------------------------------------------------------------ outbound

    private static async Task AskAsync(Step s, DateTimeOffset dueAt, CancellationToken ct)
    {
        var request = s.Get<OutgoingLists>().Sent(FileExchangeService.ExportOf(s.E.Definition!, s.E.Source!, s.E.Format!, s.E.Company));
        var exports = s.Get<IExportService>();
        if (await s.Get<OutgoingLists>().ProblemAsync(request, ct).ConfigureAwait(false) is { } problem)
        {
            await FailAsync(s, null, problem.Key, ct).ConfigureAwait(false);
            return;
        }

        Guid export;
        try
        {
            export = (await exports.StartAsync(request, ct).ConfigureAwait(false)).Id;
        }
        catch (ExportException e)
        {
            await FailAsync(s, null, e.ErrorKey, ct).ConfigureAwait(false);
            return;
        }

        var now = s.Clock.UtcNow;
        await using var tx = await s.C.BeginTransactionAsync(ct).ConfigureAwait(false);
        await FileExchangeStore.AddRunAsync(s.C, tx, Guid.CreateVersion7(now), s.E.Id, s.E.Owner, dueAt, "exporting", null, null, null, null, null, export, now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await s.Job.LogAsync("info", "The export was asked for.", ct).ConfigureAwait(false);
    }

    private static async Task ContinueAsync(Step s, Run run, CancellationToken ct)
    {
        if (run is { Status: "committing", Batch: { } batch })
        {
            try
            {
                await s.Get<IImportService>().CommitAsync(batch, skipErrors: false, ct).ConfigureAwait(false);
                await s.Job.LogAsync("info", "The checked file is being written.", ct).ConfigureAwait(false);
            }
            catch (ImportException e) when (e.ErrorKey != "errors.import.wrong_state")
            {
                await FailAsync(s, run, e.ErrorKey, ct).ConfigureAwait(false);
            }

            return;
        }

        if (run is not { Status: "exporting", Export: { } export })
        {
            await s.Job.LogAsync("info", "The file has moved on already; nothing done.", ct).ConfigureAwait(false);
            return;
        }

        try
        {
            // The export centre asks the owner's rights again at the download; what the file holds is asked again too, for an approval or reason rule that is new since the export was made.
            var made = await IdentityDb.ScalarAsync<string>(s.C, null, "select filter::text from itg.export_jobs where id = $1", ct, export).ConfigureAwait(false);
            var request = FileExchangeService.ExportOf(made ?? s.E.Definition ?? "{}", s.E.Source ?? string.Empty, s.E.Format ?? "csv", s.E.Company);
            var exports = s.Get<IExportService>();
            if (await s.Get<OutgoingLists>().ProblemAsync(request, ct).ConfigureAwait(false) is { } problem)
            {
                await FailAsync(s, run, problem.Key, ct).ConfigureAwait(false);
                return;
            }

            var file = await exports.DownloadAsync(export, ct).ConfigureAwait(false);
            var name = FileExchangeRules.OutboundName(s.E.FileName!, run.DueAt, TimeZoneInfo.FindSystemTimeZoneById(s.E.Zone), run.Id, file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ? "xlsx" : "csv");
            await using (var folder = await s.Get<FolderOpener>().OpenAsync(s.C, s.E.Transport, s.E.Connector, s.E.Folder, ct).ConfigureAwait(false))
            {
                if (await StoppedAsync(s, ct).ConfigureAwait(false))
                {
                    await StopAsync(s, run, ct).ConfigureAwait(false);
                    return;
                }

                await folder.DeliverAsync(name, file.Content, ct).ConfigureAwait(false);
            }

            var copy = await s.Get<ExportFiles>().StoreAsync(file.Content, name, file.ContentType, s.E.Company, run.Id, null, ct, FileExchangeCodes.RunsTable, "file_exchange").ConfigureAwait(false);
            var now = s.Clock.UtcNow;
            await using var tx = await s.C.BeginTransactionAsync(ct).ConfigureAwait(false);
            await IdentityDb.ExecuteAsync(s.C, tx, "update itg.file_exchange_runs set file_name = $2, size_bytes = $3, sha256 = $4, archive_file_id = $5, attempts = attempts + 1, next_attempt_at = null where id = $1", ct, run.Id, name,
                file.Content.LongLength, Convert.ToHexStringLower(SHA256.HashData(file.Content)), copy).ConfigureAwait(false);
            await FileExchangeStore.FinishAsync(s.C, tx, run.Id, s.E.Id, "done", null, now, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            await s.Job.LogAsync("info", "The file was delivered.", ct).ConfigureAwait(false);
        }
        catch (ExportException e)
        {
            await FailAsync(s, run, e.ErrorKey, ct).ConfigureAwait(false);
        }
        catch (FileExchangeFaultException fault) when (fault.Unreachable && FileExchangeRules.NextAttempt(run.Attempts + 1, s.Clock.UtcNow) is { } next)
        {
            await IdentityDb.ExecuteAsync(s.C, null, "update itg.file_exchange_runs set attempts = attempts + 1, next_attempt_at = $2, error_key = $3, updated_at = $4, row_version = row_version + 1 where id = $1", ct, run.Id, next, fault.ErrorKey,
                s.Clock.UtcNow).ConfigureAwait(false);
            await s.Job.LogAsync("warning", "The server could not be reached; the delivery is tried again.", ct).ConfigureAwait(false);
        }
        catch (FileExchangeFaultException fault)
        {
            await FailAsync(s, run, fault.ErrorKey, ct).ConfigureAwait(false);
        }
    }

    private static Guid? Parameter(IJobExecution job, string name) => job.Parameters.ValueKind == JsonValueKind.Object && job.Parameters.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && p.TryGetGuid(out var g) ? g : null;

    private static DateTimeOffset DueAt(IJobExecution job, IClock clock) =>
        job.Parameters.ValueKind == JsonValueKind.Object && job.Parameters.TryGetProperty("dueAt", out var p) && p.ValueKind == JsonValueKind.String && p.TryGetDateTimeOffset(out var at) ? at : clock.UtcNow;

    private static Guid? Id(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetGuid(i);

    private static string? Text(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}

internal static class FileExchangeStore
{
    /// <summary>
    /// Why this person can no longer run exchanges, or null: they must be active and hold the right for all companies (R-2087). It is asked of the access engine's own reading, so the system job can ask it for
    /// somebody else. What the person may import or export is asked by those services themselves, as them.
    /// </summary>
    public static async Task<string?> OwnerProblemAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid owner, DateTimeOffset now, CancellationToken ct) =>
        !await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.users u where id = $1 and status = 'active' and not is_deleted and not is_system and " + AccountEnd.OpenSql("u", "$2") + ")", ct, owner, await AccountEnd.TodayAsync(c, tx, now, ct).ConfigureAwait(false)).ConfigureAwait(false) ? FileExchangeException.OwnerInactive
        : !(await AccessSnapshot.LoadAsync(c, tx, owner, DateOnly.FromDateTime(now.UtcDateTime), ct).ConfigureAwait(false)).Granting(FileExchangePermissions.Manage).Any(g => g.Assignment.CompanyId is null) ? FileExchangeException.OwnerForbidden
        : null;

    public static async Task QueueStepAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid owner, JsonObject parameters, DateTimeOffset now, CancellationToken ct)
    {
        var run = Guid.CreateVersion7(now);
        var system = BaselineSeed.SystemUserId;
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into job.runs (id, definition_id, company_id, status, priority, attempt, parameters, requested_by, actor_user_id, created_at, created_by, updated_at, updated_by, row_version)
            select $1, d.id, null, 'queued', d.priority, 0, $2, $3, $3, $4, $5, $4, $5, 1 from job.definitions d where d.code = $6
            """, ct, run, new JsonPayload(parameters.ToJsonString()), owner, now, system, FileExchangeCodes.RunJob).ConfigureAwait(false);
        await JobStore.RaiseAsync(c, tx, JobEvents.RunRequested, "job.run", run, now, new { run_id = run, code = FileExchangeCodes.RunJob, company_id = (Guid?)null, by = system }, ct).ConfigureAwait(false);
    }

    public static async Task<Guid> AddRunAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, Guid exchange, Guid owner, DateTimeOffset dueAt, string status, string? fileName, long? size, string? sha256, Guid? archive, Guid? batch, Guid? export,
        DateTimeOffset now, CancellationToken ct)
    {
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into itg.file_exchange_runs (id, exchange_id, owner_user_id, due_at, status, file_name, size_bytes, sha256, archive_file_id, import_batch_id, export_id, attempts, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, 0, $12, $3, $12, $3, 1)
            """, ct, id, exchange, owner, dueAt, status, fileName, size, sha256, archive, batch, export, now).ConfigureAwait(false);
        return id;
    }

    /// <summary>
    /// Ends a file that was under way, or a run that is one file (an export), with all that follows from it: the exchange's failure count, and the notices. A stop a person asked for is neither a failure nor news.
    /// </summary>
    public static async Task FinishAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid run, Guid exchange, string status, string? error, DateTimeOffset now, CancellationToken ct)
    {
        await EndAsync(c, tx, run, status, error, now, ct).ConfigureAwait(false);
        if (error == FileExchangeException.PausedByPerson)
        {
            return;
        }

        var r = (await ApiClientService.ReadAsync(c, tx, "select r.due_at, r.file_name is not null and e.direction = 'inbound' from itg.file_exchange_runs r join itg.file_exchanges e on e.id = r.exchange_id where r.id = $1",
            r => (DueAt: r.GetFieldValue<DateTimeOffset>(0), InboundFile: r.GetBoolean(1)), ct, run).ConfigureAwait(false)).Single();
        var counted = status == "failed" && await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from itg.file_exchange_runs where exchange_id = $1 and due_at = $2 and status = 'failed' and id <> $3)", ct, exchange, r.DueAt, run).ConfigureAwait(false);
        if (!counted)
        {
            await CountAsync(c, tx, exchange, r.DueAt, status == "failed", now, ct).ConfigureAwait(false);
        }

        if (status == "attention")
        {
            await TellAsync(c, tx, FileExchangeCodes.AttentionEvent, run, exchange, "/admin/imports", now, ct).ConfigureAwait(false);
        }
        else if (status == "failed" && r.InboundFile)
        {
            await TellNotImportedAsync(c, tx, run, exchange, onlyFirstOfRun: false, now, ct).ConfigureAwait(false);
        }
    }

    public static Task<int> EndAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid run, string status, string? error, DateTimeOffset now, CancellationToken ct) => IdentityDb.ExecuteAsync(c, tx,
        "update itg.file_exchange_runs set status = $2, error_key = $3, finished_at = $4, next_attempt_at = null, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1", ct, run, status, error, now, BaselineSeed.SystemUserId);

    /// <summary>
    /// The exchange's failure count (R-2076). It counts runs, not files: the caller counts a run (its <paramref name="dueAt"/>) once. A run without a failure starts the count again, unless that run or a later one has
    /// failed: a file of an earlier run that is finished late proves nothing about now. At the limit the exchange is paused and its owner told.
    /// </summary>
    public static async Task CountAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid exchange, DateTimeOffset dueAt, bool failed, DateTimeOffset now, CancellationToken ct)
    {
        var e = (await ApiClientService.ReadAsync(c, tx, "select consecutive_failures, status from itg.file_exchanges where id = $1 for update", r => (Failures: r.GetInt32(0), Status: r.GetString(1)), ct, exchange).ConfigureAwait(false)).Single();
        if (!failed && (e.Failures == 0 || await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from itg.file_exchange_runs where exchange_id = $1 and due_at >= $2 and status = 'failed' and error_key is distinct from $3)", ct, exchange, dueAt,
            FileExchangeException.PausedByPerson).ConfigureAwait(false)))
        {
            return;
        }

        var (failures, limit) = ReportScheduleRules.AfterRun(e.Failures, !failed, FileExchangeCodes.PauseAfterFailedRuns);
        var pause = limit && e.Status == "active";
        await IdentityDb.ExecuteAsync(c, tx, """
            update itg.file_exchanges set consecutive_failures = $2, status = case when $3 then 'paused' else status end, paused_reason = case when $3 then $4 else paused_reason end, updated_at = $5, updated_by = $6, row_version = row_version + 1
            where id = $1
            """, ct, exchange, failures, pause, FileExchangeException.TooManyFailures, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
        if (pause)
        {
            await TellAsync(c, tx, FileExchangeCodes.AttentionEvent, null, exchange, "/admin/jobs", now, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Says that a file was not imported: refused, or known content that is no longer what the records hold. A run tells it in the transaction that puts its first such file away, and the notice speaks of one or
    /// more files, so no file is put away unsaid and fifty wrong files are one notice.
    /// </summary>
    public static async Task TellNotImportedAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid run, Guid exchange, bool onlyFirstOfRun, DateTimeOffset now, CancellationToken ct)
    {
        if (!onlyFirstOfRun || !await IdentityDb.ScalarAsync<bool>(c, tx, """
            select exists (select 1 from itg.file_exchange_runs o join itg.file_exchange_runs r on r.id = $1 where o.exchange_id = r.exchange_id and o.due_at = r.due_at and o.id <> r.id and o.file_name is not null and o.error_key is not null)
            """, ct, run).ConfigureAwait(false))
        {
            await TellAsync(c, tx, FileExchangeCodes.NotImportedEvent, run, exchange, "/admin/jobs", now, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A notice to the person of the run (or of the exchange), and when that person can no longer act (left, disabled, lost the right) to the people who can: the holders of the right for all companies. It names the
    /// exchange only.
    /// </summary>
    private static async Task TellAsync(NpgsqlConnection c, NpgsqlTransaction tx, string code, Guid? run, Guid exchange, string link, DateTimeOffset now, CancellationToken ct)
    {
        var (name, owner) = (await ApiClientService.ReadAsync(c, tx, "select e.name, coalesce((select owner_user_id from itg.file_exchange_runs where id = $2), e.owner_user_id) from itg.file_exchanges e where e.id = $1",
            r => (r.GetString(0), r.GetGuid(1)), ct, exchange, run).ConfigureAwait(false)).Single();
        if (await OwnerProblemAsync(c, tx, owner, now, ct).ConfigureAwait(false) is null)
        {
            await RaiseAsync([owner]).ConfigureAwait(false);
            return;
        }

        await RaiseAsync([.. await ApiClientService.ReadAsync(c, tx, """
            with roles as (
                select r.id from iam.roles r join iam.role_permissions rp on rp.role_id = r.id join iam.permissions p on p.id = rp.permission_id and p.retired_at is null
                where p.code = $1 and r.is_active and not r.is_deleted)
            select u.id from iam.users u where u.status = 'active' and not u.is_deleted and not u.is_system and (
                exists (select 1 from iam.user_roles ur where ur.user_id = u.id and ur.company_id is null and ur.role_id in (select id from roles) and ur.valid_from <= $2 and (ur.valid_to is null or ur.valid_to > $2))
                or exists (select 1 from iam.user_group_members gm join iam.user_groups g on g.id = gm.group_id and g.is_active and not g.is_deleted join iam.user_group_roles gr on gr.group_id = g.id
                           where gm.user_id = u.id and gr.company_id is null and gr.role_id in (select id from roles) and gr.valid_from <= $2 and (gr.valid_to is null or gr.valid_to > $2)))
            order by u.id
            """, r => r.GetGuid(0), ct, FileExchangePermissions.Manage, DateOnly.FromDateTime(now.UtcDateTime)).ConfigureAwait(false)]).ConfigureAwait(false);

        Task RaiseAsync(Guid[] recipients) => JobStore.RaiseAsync(c, tx, code, run is null ? FileExchangeCodes.Table : FileExchangeCodes.RunsTable, run ?? exchange, now, new { recipients, exchange_name = name, link }, ct);
    }
}

/// <summary>
/// The end of the archive copies (R-2085: 90 days unless the customer set another number). Only the content goes, through the file store's own purge, which keeps a copy on legal hold and writes the change log; the
/// run stays with its file name, date, result and fingerprint, so the same content is still recognized. A copy that could not be deleted does not stop the others and is due again at the next run.
/// </summary>
internal static class FileExchangeArchives
{
    private const int Batch = 500;
    private const int MostPerRun = 20_000;
    private const int MostFailures = 20; // the store itself is down: no use in asking it thousands of times

    public static async Task<(int Deleted, IReadOnlyList<Exception> Failures)> PurgeAsync(NpgsqlConnection c, ExportFiles files, DateTimeOffset madeBefore, Guid by, CancellationToken ct)
    {
        var deleted = 0;
        var failed = new List<Guid>();
        var failures = new List<Exception>();
        for (var seen = 0; seen < MostPerRun; seen += Batch)
        {
            var due = await ApiClientService.ReadAsync(c, null, """
                select f.id from itg.file_exchange_runs r join doc.files f on f.id = r.archive_file_id
                where f.owner_type = 'itg.file_exchange_runs' and f.storage_key <> $1 and not f.legal_hold and f.created_at < $2 and f.id <> all($4) order by f.created_at, f.id limit $3
                """, r => r.GetGuid(0), ct, Contracts.Documents.FileStatuses.PurgedKey, madeBefore, Batch, failed.ToArray()).ConfigureAwait(false);
            foreach (var file in due)
            {
                try
                {
                    deleted += await files.PurgeAsync(file, by, ct, contentFirst: true).ConfigureAwait(false) ? 1 : 0;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    failed.Add(file);
                    failures.Add(e);
                    if (failures.Count >= MostFailures)
                    {
                        return (deleted, failures);
                    }
                }
            }

            if (due.Count < Batch)
            {
                break;
            }
        }

        return (deleted, failures);
    }
}

public static class FileExchangeRegistration
{
    /// <summary>The administration (both hosts) and the folders and servers (the worker opens them; the API host only knows whether a shared folder is offered).</summary>
    public static IServiceCollection AddKernelFileExchange(this IServiceCollection services, IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        services.AddSingleton(FileExchangeOptions.From(k => config[k]));
        services.TryAddSingleton<BuildingBlocks.Infrastructure.Resilience.ConnectorBreakers>();
        services.AddSingleton<ISftpTransport, SftpTransport>();
        services.AddSingleton<SftpServers>();
        services.AddScoped<SharedFolders>();
        services.AddScoped<FolderOpener>();
        services.AddScoped<OutgoingLists>();
        services.AddScoped<IFileExchangeService, FileExchangeService>();
        return services;
    }
}
