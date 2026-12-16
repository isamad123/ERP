using System.Globalization;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Audit;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Privacy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// The job <c>hrm.case_retention</c> (daily; slice S1.72b Build item 12, finding 12; GHR-05, FR-HRM-PRV-04; R-1296): destroys the content of a closed or withdrawn case
/// once its company's <c>hrm.erl.closed_case_retention_months</c> (no default: 0 never purges, AS-4) have passed since it was closed. An open, pending or decided case is
/// never purged, nor one on legal hold, nor one with a file someone else put on hold. In order: the case's chain is checked and its head recorded in the audit chain
/// (security event <c>hrm.case.purged</c>, numbers only); the case's own holds on its files are released and the files destroyed (any other hold keeps the file, and then
/// the case waits); then, in one transaction, the sealed summary and every note body and file list are emptied (database rule <c>hrm.tg_case_purge_rules</c>), the
/// free-text reasons of the stage log, team, actions and exports are blanked and the anonymous reporter's code is deleted. Numbers, dates, statuses, the team and
/// the chain's hashes stay, so the record that a case existed and how it moved is kept.
/// </summary>
internal sealed class CaseRetentionJob(IClock clock) : IJobHandler
{
    public string Code => CaseNames.RetentionJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var ct = cancellationToken;
        var context = new DocumentJobContext(job, clock);
        var personal = job.Services.GetRequiredService<IPersonalFiles>();
        var record = job.Services.GetRequiredService<IRecordFiles>();
        var events = job.Services.GetRequiredService<IAuditEvents>();
        var keys = job.Services.GetRequiredService<Erp.BuildingBlocks.Application.Security.IFieldEncryptorProvider>();
        var (reader, _) = context.OpenReader();
        List<Case> closed;
        await using (reader)
        {
            closed = await reader.Set<Case>().AsNoTracking()
                .Where(c => (c.Status == CaseStatuses.Closed || c.Status == CaseStatuses.Withdrawn) && c.PurgedAt == null && c.LegalHoldAt == null)
                .OrderBy(c => c.ClosedAt).ThenBy(c => c.Id).ToListAsync(ct).ConfigureAwait(false);
        }

        var months = new Dictionary<Guid, int>();
        var (purged, waiting, failures) = (0, 0, new List<string>());
        foreach (var c in closed)
        {
            if (!months.TryGetValue(c.CompanyId, out var period))
            {
                var value = await context.SettingAsync(HrmSettingKeys.HrmErlClosedCaseRetentionMonths, c.CompanyId, ct).ConfigureAwait(false);
                months[c.CompanyId] = period = value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
            }

            if (!CaseRetentionRules.PurgeDue(c.Status, c.ClosedAt, c.LegalHoldAt is not null, c.PurgedAt is not null, period, context.Now))
            {
                continue;
            }

            try
            {
                var result = await PurgeAsync(job, context, personal, record, events, keys, c, period, ct).ConfigureAwait(false);
                if (result)
                {
                    purged++;
                }
                else
                {
                    waiting++;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failures.Add(c.CaseNo + ": " + e.GetType().Name);
            }
        }

        await job.LogAsync("info", $"cases purged after retention: {purged}; waiting for a file someone else holds: {waiting}", ct).ConfigureAwait(false);
        if (failures.Count > 0)
        {
            throw new InvalidOperationException("case retention failed for " + string.Join(", ", failures.Take(20)));
        }
    }

    private static async Task<bool> PurgeAsync(IJobExecution job, DocumentJobContext context, IPersonalFiles personal, IRecordFiles record, IAuditEvents events,
        Erp.BuildingBlocks.Application.Security.IFieldEncryptorProvider keys, Case c, int period, CancellationToken ct)
    {
        // The files of the case, of its notes (documents) and of its exports.
        var (reader, _) = context.OpenReader();
        List<Guid> owners;
        await using (reader)
        {
            owners = [c.Id];
            owners.AddRange(await reader.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == c.Id).Select(n => n.Id).ToListAsync(ct).ConfigureAwait(false));
            owners.AddRange(await reader.Set<CaseExport>().AsNoTracking().Where(e => e.CaseId == c.Id).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false));
        }

        var files = (await personal.ListAsync(owners, [], ct).ConfigureAwait(false))
            .Where(f => f.OwnerType is CaseNames.OwnerType or CaseNames.NoteEntity or CaseNames.ExportOwnerType).Select(f => f.Id).ToList();
        if (files.Count > 0)
        {
            // The case's own holds are released only while the case, locked, is still closed, unheld and not purged (review S1.72 part b L8): a legal hold set
            // meanwhile waits for this lock and then holds the files again.
            var released = false;
            await job.CommitChunkAsync(async (connection, transaction, inner) =>
            {
                await using var lockCase = new Npgsql.NpgsqlCommand(
                    "select 1 from hrm.cases where id = $1 and purged_at is null and legal_hold_at is null and status in ('closed', 'withdrawn') for update", (Npgsql.NpgsqlConnection)connection,
                    (Npgsql.NpgsqlTransaction)transaction);
                lockCase.Parameters.Add(new Npgsql.NpgsqlParameter { Value = c.Id });
                if (await lockCase.ExecuteScalarAsync(inner).ConfigureAwait(false) is null)
                {
                    return;
                }

                await record.ReleaseHoldAsync(files, CaseService.HoldReason(c.Id), transaction, inner).ConfigureAwait(false);
                released = true;
            }, null, null, ct).ConfigureAwait(false);
            if (!released)
            {
                return false; // held or changed since it was read
            }

            var gone = await personal.DestroyAsync(files, "employee-relations case retention (" + period.ToString(CultureInfo.InvariantCulture) + " months after closing)", context.Actor, ct)
                .ConfigureAwait(false);
            if (gone.Count < files.Count)
            {
                return false; // a file is on a hold someone else set: the case keeps its content until that hold is released
            }
        }

        var done = false;
        await job.CommitChunkAsync(async (connection, transaction, inner) =>
        {
            var (db, _) = context.Open(connection);
            await using var _2 = db;
            await db.Database.UseTransactionAsync(transaction, inner).ConfigureAwait(false);
            var row = await db.Set<Case>().FromSqlInterpolated($"select * from hrm.cases where id = {c.Id} for update").FirstAsync(inner).ConfigureAwait(false);
            if (row.PurgedAt is not null || row.LegalHoldAt is not null || row.Status is not (CaseStatuses.Closed or CaseStatuses.Withdrawn))
            {
                return; // held or changed since it was read
            }

            // The chain as it stands before the purge goes into the audit chain (numbers only), so the purged record can still be shown to have been intact.
            var check = await CaseNoteRows.VerifyAsync(db, row, await keys.GetAsync(inner).ConfigureAwait(false), inner).ConfigureAwait(false);
            await events.RecordAsync(CaseNames.PurgedEvent, CaseNames.AggregateType, row.Id,
                new { notes = row.NotesCount, head = row.NotesHeadHash is null ? null : Convert.ToHexStringLower(row.NotesHeadHash), intact = check.Intact, retention_months = period },
                transaction, inner).ConfigureAwait(false);

            var now = context.Now;
            row.Summary = [];
            row.CloseReason = null;
            row.PurgedAt = now;
            EmploymentApplier.Bump(row, now, context.Actor);
            await db.SaveChangesAsync(inner).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"update hrm.case_notes set body = '\\x'::bytea, file_ids = '[]'::jsonb, purged_at = {now} where case_id = {row.Id} and purged_at is null", inner).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"update hrm.case_stage_log set reason = null where case_id = {row.Id} and reason is not null", inner).ConfigureAwait(false);
            // The audited rows change through the context, so the change log records each blanked reason.
            foreach (var m in await db.Set<CaseMember>().Where(m => m.CaseId == row.Id && m.RemovedReason != null).ToListAsync(inner).ConfigureAwait(false))
            {
                m.RemovedReason = "purged";
                EmploymentApplier.Bump(m, now, context.Actor);
            }

            foreach (var a in await db.Set<CaseAction>().Where(a => a.CaseId == row.Id && a.ResolutionNote != null).ToListAsync(inner).ConfigureAwait(false))
            {
                a.ResolutionNote = null;
                EmploymentApplier.Bump(a, now, context.Actor);
            }

            foreach (var e in await db.Set<CaseExport>().Where(e => e.CaseId == row.Id && e.Reason != "purged").ToListAsync(inner).ConfigureAwait(false))
            {
                e.Reason = "purged";
                EmploymentApplier.Bump(e, now, context.Actor);
            }

            await db.SaveChangesAsync(inner).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"delete from hrm.case_anonymous_reporters where case_id = {row.Id}", inner).ConfigureAwait(false);
            done = true;
        }, null, null, ct).ConfigureAwait(false);
        return done;
    }
}
