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
            await FileExchangeStore.QueueStepAsync(c, tx, e.Owner, new JsonObject { ["exchangeId"] = e.Id.ToString(), ["dueAt"] = e.DueAt.ToString("O") }, now, ct).ConfigureAwait(false);
            var next = FileExchangeRules.NextRun(e.Frequency, e.Time, e.Weekday, e.Day, TimeZoneInfo.FindSystemTimeZoneById(e.Zone), now);
            await IdentityDb.ExecuteAsync(c, tx, "update itg.file_exchanges set next_run_at = $2, last_run_at = $3, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1", ct, e.Id, next, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return due.Count;
    }

    private static async Task<int> MoveOnAsync(NpgsqlConnection c, DateTimeOffset now, CancellationToken ct)
    {
        var open = await ApiClientService.ReadAsync(c, null, """
            select r.id, r.exchange_id, r.owner_user_id, r.status, r.created_at, r.next_attempt_at, e.auto_commit and e.owner_user_id = r.owner_user_id, b.status, coalesce(b.ok_rows, 0), coalesce(b.error_rows, 0), x.status, x.error_key
            from itg.file_exchange_runs r join itg.file_exchanges e on e.id = r.exchange_id
            left join itg.import_batches b on b.id = r.import_batch_id left join itg.export_jobs x on x.id = r.export_id
            where r.status in ('checking', 'committing', 'exporting') or (r.status = 'attention' and b.status = 'committed') order by r.created_at, r.id limit 1000
            """, r => new Open(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4), r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5), r.GetBoolean(6),
                r.IsDBNull(7) ? null : r.GetString(7), r.GetInt32(8), r.GetInt32(9), r.IsDBNull(10) ? null : r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11)), ct).ConfigureAwait(false);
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

    private sealed record Open(Guid Run, Guid Exchange, Guid Owner, string Status, DateTimeOffset CreatedAt, DateTimeOffset? NextAttempt, bool AutoCommit, string? Batch, int OkRows, int ErrorRows, string? Export, string? ExportError);

    private static async Task<bool> MoveAsync(NpgsqlConnection c, NpgsqlTransaction tx, Open o, DateTimeOffset now, CancellationToken ct)
    {
        Task End(string status, string? error = null) => FileExchangeStore.FinishAsync(c, tx, o.Run, o.Exchange, status, error, now, ct);
        switch (o.Status)
        {
            // R-2073: only a file without one wrong row, of an exchange that says so, is written without a person. After a change of owner the earlier owner's file waits for that person.
            case "checking" when o.Batch == "validated" && o is { AutoCommit: true, ErrorRows: 0, OkRows: > 0 }:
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
            case "exporting" when o.Export == "done" && (o.NextAttempt is null || o.NextAttempt <= now):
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

    private sealed record Exchange(Guid Id, Guid Company, string Direction, string Transport, Guid? Connector, string Folder, Guid Owner, string? Pattern, Guid? Template, string? FileName, string? Source, string? Format, string? Definition, string Zone, string Status, string Content);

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
            throw new InvalidOperationException("The same step is running already; the job's own retry tries again."); // never skipped: the next time may be a month away
        }

        try
        {
            if (run is not null && await IdentityDb.ScalarAsync<string?>(c, null, "select status from itg.file_exchange_runs where id = $1", cancellationToken, run.Id).ConfigureAwait(false) != run.Status)
            {
                await job.LogAsync("info", "The file has moved on already; nothing done.", cancellationToken).ConfigureAwait(false); // between the reading above and the lock
                return;
            }

            var step = new Step(job, c, e, job.Services, job.Services.GetRequiredService<IClock>());
            if (await OwnerProblemAsync(step, actor, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                await FailAsync(step, run, problem, cancellationToken).ConfigureAwait(false);
            }
            else if (run is not null && e.Owner != run.Owner)
            {
                // The export was made with the earlier owner's rights and the destination is now the new owner's choice: it is never sent there.
                await FailAsync(step, run, FileExchangeException.OwnerChanged, cancellationToken).ConfigureAwait(false);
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

    /// <summary>The owner is an active person who still holds the right to run exchanges for this company; what they may import or export is asked by the services themselves.</summary>
    private static async Task<string?> OwnerProblemAsync(Step s, Guid owner, CancellationToken ct) =>
        !await IdentityDb.ScalarAsync<bool>(s.C, null, "select exists (select 1 from iam.users where id = $1 and status = 'active' and not is_system)", ct, owner).ConfigureAwait(false) ? FileExchangeException.OwnerInactive
        : !await s.Get<ICallerAccess>().CoversCompanyAsync(FileExchangePermissions.Manage, s.E.Company, ct).ConfigureAwait(false) ? FileExchangeException.OwnerForbidden
        : null;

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

    private static async Task TakeAsync(Step s, DateTimeOffset dueAt, CancellationToken ct)
    {
        int taken = 0, duplicates = 0, failed = 0, left = 0;
        try
        {
            await using var folder = await s.Get<FolderOpener>().OpenAsync(s.C, s.E.Transport, s.E.Connector, s.E.Folder, ct).ConfigureAwait(false);
            var files = (await folder.ListAsync(ct).ConfigureAwait(false)).Where(f => FileExchangeRules.Takes(f.Name, s.E.Pattern!)).OrderBy(f => f.ModifiedUtc).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();
            var maxBytes = await s.Get<IImportService>().UploadLimitAsync(ct).ConfigureAwait(false);
            foreach (var file in files.Take(FileExchangeRules.MaxFilesPerRun))
            {
                ct.ThrowIfCancellationRequested();
                switch (await TakeOneAsync(s, folder, file, maxBytes, dueAt, ct).ConfigureAwait(false))
                {
                    case "checking" or "done":
                        taken++;
                        break;
                    case "duplicate":
                        duplicates++;
                        break;
                    case "failed":
                        failed++;
                        break;
                    default:
                        left++;
                        break;
                }
            }

            left += Math.Max(0, files.Count - FileExchangeRules.MaxFilesPerRun);
            if (failed == 0)
            {
                await FileExchangeStore.SucceededAsync(s.C, s.E.Id, s.Clock.UtcNow, ct).ConfigureAwait(false);
            }
        }
        catch (FileExchangeFaultException fault)
        {
            await FailAsync(s, null, fault.ErrorKey, ct).ConfigureAwait(false);
            return;
        }
        catch (ImportException e)
        {
            await FailAsync(s, null, e.ErrorKey, ct).ConfigureAwait(false); // the owner may no longer import: said by the run, never a crashed job
            return;
        }

        await s.Job.LogAsync("info", $"{taken} file(s) taken, {duplicates} taken before, {failed} refused, {left} left for the next run.", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Two exchanges may look at one folder with patterns that both fit a file: the one that comes first takes it. The other leaves it, as it leaves a file that is still being written, and afterwards it is gone.
    /// </summary>
    private static async Task<string> TakeOneAsync(Step s, IExchangeFolder folder, ExchangeEntry file, long maxBytes, DateTimeOffset dueAt, CancellationToken ct)
    {
        var key = $"file_exchange_file:{s.E.Transport}:{s.E.Connector:N}:{s.E.Folder}/{file.Name}".ToLowerInvariant(); // some servers do not tell capital letters apart
        if (!await IdentityDb.ScalarAsync<bool>(s.C, null, "select pg_try_advisory_lock(hashtextextended($1, 0))", ct, key).ConfigureAwait(false))
        {
            return "left";
        }

        try
        {
            return await TakeLockedAsync(s, folder, file, maxBytes, dueAt, ct).ConfigureAwait(false);
        }
        finally
        {
            await IdentityDb.ExecuteAsync(s.C, null, "select pg_advisory_unlock(hashtextextended($1, 0))", CancellationToken.None, key).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One file: read, hand to the import centre (which scans it for viruses before anything reads it), keep a copy, write the run, and only then move the original to the archive. A worker that stops in between
    /// leaves the original where it is; the next run knows its content and archives it as taken before, so a file is never lost and never imported twice.
    /// </summary>
    private static async Task<string> TakeLockedAsync(Step s, IExchangeFolder folder, ExchangeEntry file, long maxBytes, DateTimeOffset dueAt, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        string status = "checking", hash = string.Empty;
        string? error = null;
        Guid? batch = null, copy = null;
        try
        {
            var content = await folder.ReadAsync(file, maxBytes, ct).ConfigureAwait(false);
            hash = Convert.ToHexStringLower(SHA256.HashData(content));
            if (await IdentityDb.ScalarAsync<bool>(s.C, null, """
                select exists (select 1 from itg.file_exchange_runs r left join itg.import_batches b on b.id = r.import_batch_id
                    where r.exchange_id = $1 and r.sha256 = $2 and (r.status in ('checking', 'committing', 'attention', 'done') or b.status in ('committing', 'committed')))
                """, ct, s.E.Id, hash).ConfigureAwait(false))
            {
                status = "duplicate";
            }
            else if (s.E.Content == FileExchangeCodes.Rates)
            {
                (status, error, copy) = await TakeRatesAsync(s, file, content, id, ct).ConfigureAwait(false);
            }
            else
            {
                var imports = s.Get<IImportService>();
                var view = await imports.UploadAsync(s.E.Template!.Value, file.Name, content, ct).ConfigureAwait(false);
                batch = view.Id;
                copy = await s.Get<ExportFiles>().StoreAsync(content, file.Name, "application/octet-stream", s.E.Company, id, null, ct, FileExchangeCodes.RunsTable, "file_exchange").ConfigureAwait(false);
                await imports.ValidateAsync(view.Id, ct).ConfigureAwait(false);
            }
        }
        catch (FileExchangeFaultException fault) when (fault.ErrorKey == FileExchangeFaultException.FileChanging)
        {
            return "left"; // its sender is still writing
        }
        catch (FileExchangeFaultException fault) when (fault.ErrorKey == FileExchangeFaultException.FileTooLarge)
        {
            (status, error) = ("failed", fault.ErrorKey);
        }
        catch (ImportException e) when (e.Status is 403 or 404)
        {
            throw new FileExchangeFaultException(e.ErrorKey); // the owner's right or the template is gone, not the file's fault: the run fails and every file stays where it is
        }
        catch (ImportException e)
        {
            (status, error) = ("failed", e.ErrorKey);
        }

        await using (var tx = await s.C.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            await FileExchangeStore.AddRunAsync(s.C, tx, id, s.E.Id, s.E.Owner, dueAt, status, file.Name, file.Size, hash.Length == 0 ? null : hash, copy, batch, null, now, ct).ConfigureAwait(false);
            if (status != "checking")
            {
                await FileExchangeStore.FinishAsync(s.C, tx, id, s.E.Id, status, error, now, ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        await folder.ArchiveAsync(file.Name, FileExchangeRules.ArchiveName(file.Name, now, id), ct).ConfigureAwait(false);
        return status;
    }

    /// <summary>
    /// A rates file (FR-ADM-LOC-03, R-2081): scanned like an upload, then written whole or not at all by the currency service with the owner's right. The job's log names the refused rows and why, never a value.
    /// </summary>
    private static async Task<(string Status, string? Error, Guid? Copy)> TakeRatesAsync(Step s, ExchangeEntry file, byte[] content, Guid id, CancellationToken ct)
    {
        try
        {
            await s.Get<ImportFiles>().GateAsync(content, file.Name, s.E.Company, ct).ConfigureAwait(false);
        }
        catch (ImportRefusedException e)
        {
            return ("failed", e.Message, null);
        }

        var result = await s.Get<Application.Org.ICurrencyService>().ImportFeedAsync(content, file.Name, ct).ConfigureAwait(false);
        if (result.Result.Outcome == Application.Access.AccessOutcome.Forbidden)
        {
            throw new FileExchangeFaultException(FileExchangeException.RatesForbidden); // the owner's right is gone, not the file's fault
        }

        var copy = await s.Get<ExportFiles>().StoreAsync(content, file.Name, "application/octet-stream", s.E.Company, id, null, ct, FileExchangeCodes.RunsTable, "file_exchange").ConfigureAwait(false);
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
        var request = FileExchangeService.ExportOf(s.E.Definition!, s.E.Source!, s.E.Format!, s.E.Company);
        var exports = s.Get<IExportService>();
        if (await FileExchangeService.ExportProblemAsync(exports, request, ct).ConfigureAwait(false) is { } problem)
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
            // The export centre asks the owner's rights again at the download; the definition is asked again too, for an approval or reason rule that is new since the export was made.
            var request = FileExchangeService.ExportOf(s.E.Definition ?? "{}", s.E.Source ?? string.Empty, s.E.Format ?? "csv", s.E.Company);
            var exports = s.Get<IExportService>();
            if (await FileExchangeService.ExportProblemAsync(exports, request, ct).ConfigureAwait(false) is { } problem)
            {
                await FailAsync(s, run, problem.Key, ct).ConfigureAwait(false);
                return;
            }

            var file = await exports.DownloadAsync(export, ct).ConfigureAwait(false);
            var name = FileExchangeRules.OutboundName(s.E.FileName!, run.DueAt, TimeZoneInfo.FindSystemTimeZoneById(s.E.Zone), run.Id, file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ? "xlsx" : "csv");
            await using (var folder = await s.Get<FolderOpener>().OpenAsync(s.C, s.E.Transport, s.E.Connector, s.E.Folder, ct).ConfigureAwait(false))
            {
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
    /// Ends a run and keeps the exchange's failure count (R-2076): any other end starts the count again, a failed run counts, and at the limit the exchange is paused. The owner is told when a file waits for a
    /// person and when the exchange was paused; the notice names the exchange only.
    /// </summary>
    public static async Task FinishAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid run, Guid exchange, string status, string? error, DateTimeOffset now, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        await IdentityDb.ExecuteAsync(c, tx, "update itg.file_exchange_runs set status = $2, error_key = $3, finished_at = $4, next_attempt_at = null, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1", ct, run, status, error, now, system).ConfigureAwait(false);
        var e = (await ApiClientService.ReadAsync(c, tx, "select consecutive_failures, name, owner_user_id, status from itg.file_exchanges where id = $1 for update", r => (Failures: r.GetInt32(0), Name: r.GetString(1), Owner: r.GetGuid(2), Status: r.GetString(3)), ct,
            exchange).ConfigureAwait(false)).Single();
        var (failures, limit) = ReportScheduleRules.AfterRun(e.Failures, status != "failed", FileExchangeCodes.PauseAfterFailedRuns);
        var pause = limit && e.Status == "active";
        await IdentityDb.ExecuteAsync(c, tx, """
            update itg.file_exchanges set consecutive_failures = $2, status = case when $3 then 'paused' else status end, paused_reason = case when $3 then $4 else paused_reason end, updated_at = $5, updated_by = $6, row_version = row_version + 1
            where id = $1
            """, ct, exchange, failures, pause, FileExchangeException.TooManyFailures, now, system).ConfigureAwait(false);
        if (pause || status == "attention")
        {
            var recipient = pause ? e.Owner : await IdentityDb.ScalarAsync<Guid>(c, tx, "select owner_user_id from itg.file_exchange_runs where id = $1", ct, run).ConfigureAwait(false);
            await JobStore.RaiseAsync(c, tx, FileExchangeCodes.AttentionEvent, FileExchangeCodes.RunsTable, run, now, new { recipients = new[] { recipient }, exchange_name = e.Name, link = pause ? "/admin/jobs" : "/admin/imports" }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>A run that reached the folder and had nothing to refuse starts the failure count again, even when no file was waiting.</summary>
    public static Task<int> SucceededAsync(NpgsqlConnection c, Guid exchange, DateTimeOffset now, CancellationToken ct) => IdentityDb.ExecuteAsync(c, null,
        "update itg.file_exchanges set consecutive_failures = 0, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and consecutive_failures <> 0", ct, exchange, now, BaselineSeed.SystemUserId);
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
        services.AddScoped<IFileExchangeService, FileExchangeService>();
        return services;
    }
}
