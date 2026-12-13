using System.Text;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Payroll.Payments;

/// <summary>
/// Payment status and failed payments (slice S1.40a Build items 4 and 5; FR-HRM-PAY-25, FR-XM-05, -06). The bank's reply is read with a layout that is data (the neutral example, or one the
/// caller sends), every row is matched by its payment reference within the batch and nothing is guessed: unknown references and unreadable rows are listed and change nothing. A paid line is
/// never edited; a failed one goes to the failed queue and is paid again as a <b>new</b> line in a new <c>repayment</c> batch, the old line becoming <c>reissued</c> and naming the new one. Cheque and
/// cash lines are marked issued and paid by hand (ruling Q4). When every line of a run is paid (and the lines cover the run's net), the run is marked paid in the same transaction through
/// <see cref="IPayRunStages"/>, which also answers the expense claims the run paid (R-183).
/// </summary>
internal sealed class PaymentStatusService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    IFieldEncryptorProvider keys,
    IPayRunStages runStages,
    Erp.Hrm.Contracts.Expenses.IExpensePaymentReturn expenses,
    PaymentFiles files,
    Erp.Kernel.Contracts.Documents.IAttachmentUploader uploader,
    EmploymentApplier applier) : IPaymentStatusService
{
    public const string BatchNotOpen = "errors.hrm.payment.batch_not_open";
    public const string ReplyTooLarge = "errors.hrm.payment.reply_too_large";
    public const string LineNotMarkable = "errors.hrm.payment.line_not_markable";
    public const string NotAFailedLine = "errors.hrm.payment.not_a_failed_line";
    public const string NothingFailed = "errors.hrm.payment.nothing_failed";
    public const string NoCurrentAccount = "errors.hrm.payment.no_current_account";
    public const string RunClosed = "errors.hrm.payment.run_closed";
    public const string StatusValue = "errors.hrm.payment.status_value";
    public const int MaxReplyBytes = 5 * 1024 * 1024;

    private DbContextScopeSource Source => new(db);

    // ================================================================== bank reply (Build item 4)

    public async Task<PeopleResult> ImportReplyAsync(Guid batchId, PaymentReplyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var probe = await LoadBatchAsync(batchId, PaymentPermissions.StatusImport, cancellationToken).ConfigureAwait(false);
        if (probe.Refusal is not null)
        {
            return probe.Refusal;
        }

        if (probe.Batch!.Status is not ("downloaded" or "partially_paid") || probe.Batch.PaymentMode is not ("bank_transfer" or "mobile_wallet"))
        {
            return PeopleResult.Conflict(BatchNotOpen, new Dictionary<string, object?> { ["status"] = probe.Batch.Status });
        }

        if (Encoding.UTF8.GetByteCount(request.Content ?? string.Empty) > MaxReplyBytes)
        {
            return PeopleResult.Conflict(ReplyTooLarge);
        }

        var (rows, error) = PaymentReplyReader.Read(request.Content ?? string.Empty, request.Mapping ?? ReplyMapping.Example);
        if (error is not null)
        {
            return PeopleResult.Invalid(error);
        }

        var now = clock.UtcNow;
        var user = actor.UserId;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = (select pay_run_id from hrm.payment_batches where id = {batchId}) for update", cancellationToken).ConfigureAwait(false); // the run first, then the batch: one lock order everywhere
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.payment_batches where id = {batchId} for update", cancellationToken).ConfigureAwait(false);
        var batch = await db.Set<PaymentBatch>().FirstAsync(b => b.Id == batchId, cancellationToken).ConfigureAwait(false);
        if (batch.Status is not ("downloaded" or "partially_paid"))
        {
            return PeopleResult.Conflict(BatchNotOpen, new Dictionary<string, object?> { ["status"] = batch.Status });
        }

        var lines = await db.Set<PaymentLine>().Where(l => l.BatchId == batchId).ToDictionaryAsync(l => l.PaymentReference!, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        var references = rows.Where(r => r.Problem is null).Select(r => r.Reference).Distinct(StringComparer.Ordinal).ToList();
        var elsewhere = references.Count == 0 ? [] : await db.Set<PaymentLine>().AsNoTracking().Where(l => l.BatchId != batchId && l.PaymentReference != null && references.Contains(l.PaymentReference))
            .Select(l => l.PaymentReference!).ToListAsync(cancellationToken).ConfigureAwait(false);
        var unknown = new List<object>();
        var rejected = new List<object>();
        int paid = 0, failed = 0, unchanged = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var companyToday = await applier.TodayAsync(batch.CompanyId, now, cancellationToken).ConfigureAwait(false);
        foreach (var row in rows)
        {
            if (row.Problem is not null)
            {
                rejected.Add(new { rowNo = row.RowNo, problem = row.Problem });
                continue;
            }

            if (!lines.TryGetValue(row.Reference, out var line))
            {
                unknown.Add(new { rowNo = row.RowNo, reference = row.Reference, otherBatch = elsewhere.Contains(row.Reference, StringComparer.Ordinal) });
                continue;
            }

            if (!seen.Add(row.Reference))
            {
                rejected.Add(new { rowNo = row.RowNo, problem = "repeated_reference" });
                continue;
            }

            if (line.Status == row.Status)
            {
                unchanged++; // the same reply loaded twice changes nothing
                continue;
            }

            if (line.Status is not ("pending" or "issued"))
            {
                rejected.Add(new { rowNo = row.RowNo, problem = "line_already_decided" }); // a paid line is never edited (FR-XM-05); a failed one is paid again as a new line
                continue;
            }

            line.Status = row.Status!;
            line.BankReference = row.BankReference;
            line.FailureReason = row.Status == "failed" ? row.Reason ?? "unspecified" : null;
            line.StatusAt = now;
            line.StatusBy = user;
            line.ValueDate = row.Status == "paid" ? row.ValueDate ?? companyToday : null;
            EmploymentApplier.Bump(line, now, user);
            if (row.Status == "paid")
            {
                paid++;
            }
            else
            {
                failed++;
                db.Add(PaymentBatchService.Event(PaymentEvents.LineFailed, batch, new { batchId, lineId = line.Id, reference = line.PaymentReference, payRunId = batch.PayRunId }, now, user));
            }
        }

        var checksum = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(request.Content ?? string.Empty)));
        files.Allow(batchId);
        try
        {
            // The reply is kept as evidence of what made the lines paid or failed (review S1.40a M5): a sensitive file of the batch with its checksum, and an event with counts only.
            var name = string.Concat("reply-", (batch.BatchNo ?? "batch").Replace('/', '-'), "-", now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture), ".txt");
            await uploader.UploadAsync(new Erp.Kernel.Contracts.Documents.AttachmentUpload(PaymentEvents.OwnerType, batchId, name, Encoding.UTF8.GetBytes(request.Content ?? string.Empty), "bank_reply", null, true, null), cancellationToken).ConfigureAwait(false);
        }
        catch (Erp.Kernel.Contracts.Documents.AttachmentUploadException ex)
        {
            return PeopleResult.Conflict(PaymentBatchService.FileFailed, new Dictionary<string, object?> { ["reason"] = ex.ErrorKey });
        }
        finally
        {
            files.Revoke(batchId);
        }

        db.Add(PaymentBatchService.Event(PaymentEvents.ReplyImported, batch, new { batchId, batchNo = batch.BatchNo, checksum, rows = rows.Count, paid, failed, unknown = unknown.Count, by = user }, now, user));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var runPaid = await AfterChangeAsync(batch, now, user, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { batchId, checksum, rows = rows.Count, paid, failed, unchanged, unknown, rejected, batchStatus = batch.Status, runPaid });
    }

    // ================================================================== cheque and cash by hand (Q4)

    public async Task<PeopleResult> MarkAsync(Guid lineId, PaymentLineMarkRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PaymentPermissions.StatusImport, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.Status is not ("issued" or "paid"))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["status"] = [StatusValue] });
        }

        var probe = await db.Set<PaymentLine>().AsNoTracking().FirstOrDefaultAsync(l => l.Id == lineId, cancellationToken).ConfigureAwait(false);
        if (probe is null || !await scope.AllowsAsync(probe, PaymentLineAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = clock.UtcNow;
        var user = actor.UserId;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = (select pay_run_id from hrm.payment_batches where id = {probe.BatchId}) for update", cancellationToken).ConfigureAwait(false); // the run first, then the batch: one lock order everywhere
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.payment_batches where id = {probe.BatchId} for update", cancellationToken).ConfigureAwait(false);
        var batch = await db.Set<PaymentBatch>().FirstAsync(b => b.Id == probe.BatchId, cancellationToken).ConfigureAwait(false);
        var line = await db.Set<PaymentLine>().FirstAsync(l => l.Id == lineId, cancellationToken).ConfigureAwait(false);
        var allowed = line.PaymentMode is "cheque" or "cash" && batch.Status is "validated" or "partially_paid" or "generated"
            && (line.Status == "pending" || (line.Status == "issued" && request.Status == "paid"));
        if (!allowed || batch.Status == "generated" && batch.ValidatedAt is null)
        {
            return PeopleResult.Conflict(LineNotMarkable, new Dictionary<string, object?> { ["status"] = line.Status, ["batchStatus"] = batch.Status });
        }

        line.Status = request.Status;
        line.StatusAt = now;
        line.StatusBy = user;
        if (!string.IsNullOrWhiteSpace(request.Reference))
        {
            if (line.PaymentMode == "cheque" && request.Status == "issued")
            {
                line.ChequeNo = request.Reference.Trim();
            }

            line.BankReference = request.Reference.Trim();
        }

        if (request.Status == "paid")
        {
            line.ValueDate = request.ValueDate ?? await applier.TodayAsync(batch.CompanyId, now, cancellationToken).ConfigureAwait(false);
        }

        EmploymentApplier.Bump(line, now, user);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var runPaid = await AfterChangeAsync(batch, now, user, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { lineId, status = line.Status, batchStatus = batch.Status, runPaid });
    }

    // ================================================================== failed queue and re-payment (Build item 5)

    public async Task<PeopleResult> FailedQueueAsync(Guid? runId, int limit, int offset, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PaymentPermissions.LinesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // A failed line of a reversed result is never paid again (review S1.39b finding 13: the correction run pays the period).
        var query = db.Set<PaymentLine>().AsNoTracking().Where(l => l.Status == "failed" && l.ReissuedInLineId == null && l.BatchStatus != "cancelled"
                                                                   && !db.Set<PayResultReversal>().Any(v => v.ResultId == l.ResultId));
        if (runId is { } id)
        {
            query = query.Where(l => l.SourceRunId == id);
        }

        query = await scope.ApplyAsync(query, PaymentLineAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var today = await applier.TodayAsync(await query.Select(l => l.CompanyId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false), clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var page = await (from l in query
                          join b in db.Set<PaymentBatch>().AsNoTracking() on l.BatchId equals b.Id
                          join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                          join e in db.Set<Employment>().AsNoTracking() on r.EmploymentId equals e.Id
                          join a in db.Set<EmployeeBankAccount>().AsNoTracking() on l.BankAccountId equals a.Id into accounts
                          from a in accounts.DefaultIfEmpty()
                          orderby l.StatusAt, l.PaymentReference
                          select new { Line = l, b.BatchNo, r.EmploymentId, e.EmployeeNo, Ended = a != null && a.ValidTo != null && a.ValidTo <= today })
            .Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 200)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PaymentLineAccess.Fields, PaymentLineAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync([.. page.Select(p => p.Line)], Source, cancellationToken).ConfigureAwait(false);
        var items = page.Select((p, i) =>
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["lineId"] = p.Line.Id, ["batchId"] = p.Line.BatchId, ["batchNo"] = p.BatchNo, ["reference"] = p.Line.PaymentReference, ["payRunId"] = p.Line.SourceRunId, ["employmentId"] = p.EmploymentId,
                ["employeeNo"] = p.EmployeeNo, ["reason"] = p.Line.FailureReason, ["bankReference"] = p.Line.BankReference, ["failedAt"] = p.Line.StatusAt, ["mode"] = p.Line.PaymentMode,
                ["accountCorrected"] = p.Ended, // the account row has since been ended or replaced: the data was corrected
            };
            if (access[i].Of("amount") >= FieldAccessLevel.ReadOnly)
            {
                row["amount"] = p.Line.Amount;
            }

            return row;
        }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { total, items });
    }

    public async Task<PeopleResult> ReissueAsync(Guid batchId, PaymentReissueRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var probe = await LoadBatchAsync(batchId, PaymentPermissions.Reissue, cancellationToken).ConfigureAwait(false);
        if (probe.Refusal is not null)
        {
            return probe.Refusal;
        }

        var now = clock.UtcNow;
        var user = actor.UserId;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = (select pay_run_id from hrm.payment_batches where id = {batchId}) for update", cancellationToken).ConfigureAwait(false); // the run first, then the batch: one lock order everywhere
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.payment_batches where id = {batchId} for update", cancellationToken).ConfigureAwait(false);
        var origin = await db.Set<PaymentBatch>().AsNoTracking().FirstAsync(b => b.Id == batchId, cancellationToken).ConfigureAwait(false);
        if (origin.PayRunId is not { } runId)
        {
            return PeopleResult.Conflict(NotAFailedLine);
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {runId} for update", cancellationToken).ConfigureAwait(false);
        var run = await db.Set<PayRun>().AsNoTracking().FirstAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (run.Status is not ("locked" or "posted"))
        {
            return PeopleResult.Conflict(RunClosed, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        var failedQuery = db.Set<PaymentLine>().Where(l => l.BatchId == batchId && l.Status == "failed" && l.ReissuedInLineId == null
                                                          && !db.Set<PayResultReversal>().Any(v => v.ResultId == l.ResultId)); // never a reversed result's (review S1.39b finding 13)
        if (request.LineIds is { Count: > 0 } wanted)
        {
            failedQuery = failedQuery.Where(l => wanted.Contains(l.Id));
        }

        var failed = await failedQuery.OrderBy(l => l.LineNo).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (failed.Count == 0 || request.LineIds is { Count: > 0 } ids && failed.Count != ids.Distinct().Count())
        {
            return PeopleResult.Conflict(request.LineIds is { Count: > 0 } ? NotAFailedLine : NothingFailed);
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, cancellationToken).ConfigureAwait(false);
        var today = await applier.TodayAsync(run.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var results = await db.Set<PayResult>().AsNoTracking().Where(r => failed.Select(f => f.ResultId).Contains(r.Id)).ToDictionaryAsync(r => r.Id, cancellationToken).ConfigureAwait(false);
        var oldAccounts = await db.Set<EmployeeBankAccount>().AsNoTracking().Where(a => failed.Select(f => f.BankAccountId).Contains(a.Id)).ToDictionaryAsync(a => a.Id, cancellationToken).ConfigureAwait(false);
        var employments = results.Values.Select(r => r.EmploymentId).Distinct().ToList();
        var current = (await db.Set<EmployeeBankAccount>().AsNoTracking().Where(a => employments.Contains(a.EmploymentId) && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today)).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(a => a.EmploymentId);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);

        var plan = new List<(PaymentLine Old, PayResult Result, EmployeeBankAccount Account)>();
        foreach (var line in failed)
        {
            var result = results[line.ResultId];
            var priority = line.BankAccountId is { } oldId && oldAccounts.TryGetValue(oldId, out var oldRow) ? oldRow.Priority : (int?)null;
            var account = current[result.EmploymentId].FirstOrDefault(a => a.Priority == priority) ?? (priority is null ? null : current[result.EmploymentId].FirstOrDefault(a => a.SplitKind == "remainder"));
            if (account is null)
            {
                return PeopleResult.Conflict(NoCurrentAccount, new Dictionary<string, object?> { ["lineId"] = line.Id });
            }

            plan.Add((line, result, account));
        }

        var newBatches = new List<PaymentBatch>();
        var newLines = new List<(PaymentLine Old, PaymentLine New)>();
        foreach (var group in plan.GroupBy(p => p.Account.PaymentMode).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var mode = group.Key;
            var bank = mode is "bank_transfer" or "mobile_wallet";
            Guid? companyAccount = null;
            Guid? template = null;
            if (bank)
            {
                companyAccount = request.CompanyBankAccountId ?? (origin.PaymentMode is "bank_transfer" or "mobile_wallet" ? origin.CompanyBankAccountId : null);
                template = request.TemplateId ?? (origin.PaymentMode is "bank_transfer" or "mobile_wallet" ? origin.TemplateId : null);
                if (companyAccount is null || template is null)
                {
                    return PeopleResult.Conflict(PaymentBatchService.CompanyAccountRequired, new Dictionary<string, object?> { ["mode"] = mode });
                }

                var company = await files.CompanyAccountAsync(companyAccount.Value, cancellationToken).ConfigureAwait(false);
                if (company is null || company.CompanyId != run.CompanyId)
                {
                    return PeopleResult.Conflict(PaymentBatchService.CompanyAccountUnknown);
                }

                if (!string.Equals(company.CurrencyCode, run.CurrencyCode, StringComparison.OrdinalIgnoreCase))
                {
                    return PeopleResult.Conflict(PaymentBatchService.CurrencyMismatch);
                }

                if (!await files.IsBankTemplateAsync(template.Value, run.CompanyId, cancellationToken).ConfigureAwait(false))
                {
                    return PeopleResult.Conflict(PaymentBatchService.TemplateUnknown);
                }
            }

            var count = await db.Set<PaymentBatch>().CountAsync(b => b.PayRunId == runId && b.PaymentMode == mode, cancellationToken).ConfigureAwait(false) + newBatches.Count(b => b.PaymentMode == mode);
            var batch = new PaymentBatch
            {
                Id = Guid.CreateVersion7(now), CompanyId = run.CompanyId, PayRunId = runId, CompanyBankAccountId = companyAccount, PaymentMode = mode, TemplateId = template,
                TotalAmount = group.Sum(p => p.Old.Amount), LineCount = group.Count(), ValueDate = request.ValueDate ?? today, CurrencyCode = run.CurrencyCode,
                BatchNo = PaymentReferences.BatchNo(run.RunNo, mode, count + 1), BatchKind = "repayment", Status = "generated", CreatedAt = now, CreatedBy = user, UpdatedAt = now, UpdatedBy = user,
            };
            newBatches.Add(batch);
            var n = 0;
            foreach (var p in group)
            {
                n++;
                var fresh = PaymentBatchService.NewLine(batch, n, p.Result, p.Account, p.Old.Amount, "reissued", enc, now, user);
                newLines.Add((p.Old, fresh));
            }
        }

        db.AddRange(newBatches);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        db.AddRange(newLines.Select(x => x.New));
        foreach (var b in newBatches)
        {
            db.Add(PaymentBatchService.Event(PaymentEvents.BatchCreated, b, new { batchId = b.Id, batchNo = b.BatchNo, payRunId = runId, mode = b.PaymentMode, lineCount = b.LineCount, total = b.TotalAmount, currencyCode = b.CurrencyCode, kind = "repayment" }, now, user));
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (old, fresh) in newLines)
        {
            var row = await db.Set<PaymentLine>().FirstAsync(l => l.Id == old.Id, cancellationToken).ConfigureAwait(false);
            row.Status = "reissued";
            row.ReissuedInLineId = fresh.Id;
            row.StatusAt = now;
            row.StatusBy = user;
            EmploymentApplier.Bump(row, now, user);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = newBatches.Select(b => PaymentBatchService.Summary(b)), reissued = newLines.Select(x => new { oldLineId = x.Old.Id, newLineId = x.New.Id }) });
    }

    // ================================================================== shared

    /// <summary>
    /// After lines of a batch changed: the batch's status follows its lines (paid when every line is paid, partially paid when some are), and the run is marked paid, in the same transaction,
    /// when no line of it is waiting, issued or failed and the lines that are paid add up to the net of the run's payable results.
    /// </summary>
    private async Task<bool> AfterChangeAsync(PaymentBatch batch, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        // The runs whose lines this batch carries: its own and, for a released hold paid by a later run's batch, the held run (S1.39b, review finding 3). Their rows are
        // taken in id order before the lines are read, so two changes on two batches of one run follow each other and the later one sees the earlier one's lines (review S1.40a M1).
        var sourceRuns = await db.Set<PaymentLine>().AsNoTracking().Where(l => l.BatchId == batch.Id).Select(l => l.SourceRunId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var runs = sourceRuns.Concat(batch.PayRunId is { } own ? [own] : []).Distinct().Order().ToList();
        foreach (var locked in runs)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {locked} for update", ct).ConfigureAwait(false);
        }

        var statuses = await db.Set<PaymentLine>().AsNoTracking().Where(l => l.BatchId == batch.Id).Select(l => l.Status).ToListAsync(ct).ConfigureAwait(false);
        var settled = statuses.Where(s => s != "reissued").ToList();
        var next = settled.Count > 0 && settled.TrueForAll(s => s == "paid") ? "paid"
            : statuses.Exists(s => s == "paid") ? "partially_paid" : batch.Status;
        if (next != batch.Status && batch.Status is not ("paid" or "cancelled"))
        {
            batch.Status = next;
            EmploymentApplier.Bump(batch, now, user);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await AnswerClaimsAsync(batch, user, ct).ConfigureAwait(false);
        var changed = false;
        foreach (var runId in runs)
        {
            changed |= await RunPaidAsync(runId, user, ct).ConfigureAwait(false);
        }

        return changed;
    }

    /// <summary>
    /// S1.62b (FR-HRM-EXP-06, slice S1.62 Build item 9; review S1.62 finding 2): the claims a result pays (an <c>expense_payment</c> run's, or a payroll-route claim of any run,
    /// a released held result paid by a later batch included) hear from each payment as it happens, through <see cref="Erp.Hrm.Contracts.Expenses.IExpensePaymentReturn"/>,
    /// in this transaction: a result whose live lines are all paid has its claims paid (with the line's reference); a result with a failed line, not yet paid again, has them failed
    /// (they stay approved, the failed queue pays the line again and the claim is paid then). The same answer twice changes nothing; the run's paid move answers again at the end.
    /// </summary>
    private async Task AnswerClaimsAsync(PaymentBatch batch, Guid user, CancellationToken ct)
    {
        var results = await (from l in db.Set<PaymentLine>().AsNoTracking()
                             join x in db.Set<PayResult>().AsNoTracking() on l.ResultId equals x.Id
                             join r in db.Set<PayRun>().AsNoTracking() on x.PayRunId equals r.Id
                             where l.BatchId == batch.Id
                                   && db.Set<PayInput>().Any(i => i.ConsumedByRunId == r.Id && i.EmploymentId == x.EmploymentId && i.Status == "consumed"
                                                                 && i.SourceType == Erp.Hrm.Contracts.Expenses.ExpenseEvents.PayInputSource)
                             select new { x.Id, x.PayRunId, x.EmploymentId }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var tx = db.Database.CurrentTransaction!.GetDbTransaction();
        foreach (var result in results.OrderBy(r => r.Id))
        {
            var live = await db.Set<PaymentLine>().AsNoTracking().Where(l => l.ResultId == result.Id && l.Status != "reissued" && l.BatchStatus != "cancelled")
                .OrderBy(l => l.PaymentReference).ToListAsync(ct).ConfigureAwait(false);
            var status = live.Count > 0 && live.TrueForAll(l => l.Status == "paid") ? "paid" : live.Exists(l => l.Status == "failed") ? "failed" : null;
            if (status is null)
            {
                continue;
            }

            var line = status == "paid" ? live[0] : live.First(l => l.Status == "failed");
            var claims = await db.Set<PayInput>().AsNoTracking()
                .Where(i => i.ConsumedByRunId == result.PayRunId && i.EmploymentId == result.EmploymentId && i.Status == "consumed" && i.SourceType == Erp.Hrm.Contracts.Expenses.ExpenseEvents.PayInputSource && i.SourceId != null)
                .Select(i => i.SourceId!.Value).Distinct().ToListAsync(ct).ConfigureAwait(false);
            var at = clock.UtcNow;
            foreach (var claim in claims.Order())
            {
                await expenses.RecordAsync(new Erp.Hrm.Contracts.Expenses.ExpensePaymentReturn(claim, status, line.BankReference ?? line.PaymentReference, at, user, line.Id), tx, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Marks a run paid when no line of it is waiting, issued or failed and the lines that are paid add up to the net of its payable results.</summary>
    private async Task<bool> RunPaidAsync(Guid runId, Guid user, CancellationToken ct)
    {
        // A reversed result's failed line is settled by the reversal (its net is out of the run's payable net), never left open.
        var lines = db.Set<PaymentLine>().AsNoTracking().Where(l => l.SourceRunId == runId && l.BatchStatus != "cancelled" && !db.Set<PayResultReversal>().Any(v => v.ResultId == l.ResultId));
        var open = await lines.AnyAsync(l => l.Status == "pending" || l.Status == "issued" || l.Status == "failed", ct).ConfigureAwait(false);
        if (open)
        {
            return false;
        }

        var paid = await lines.Where(l => l.Status == "paid").SumAsync(l => (decimal?)l.Amount, ct).ConfigureAwait(false) ?? 0m;
        var net = await PaymentBatchService.PayableNetAsync(db, runId, ct).ConfigureAwait(false);
        if (paid != net || net == 0m)
        {
            return false;
        }

        var tx = db.Database.CurrentTransaction!.GetDbTransaction();
        var answer = await runStages.MarkPaidAsync(runId, user, tx, ct).ConfigureAwait(false);
        return answer.Changed;
    }

    private async Task<(PaymentBatch? Batch, PeopleResult? Refusal)> LoadBatchAsync(Guid batchId, string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var batch = await db.Set<PaymentBatch>().AsNoTracking().FirstOrDefaultAsync(b => b.Id == batchId, ct).ConfigureAwait(false);
        return batch is null || !await scope.AllowsAsync(batch, PaymentBatchAccess.Scope, "read", Source, ct).ConfigureAwait(false) ? (null, PeopleResult.NotFound) : (batch, null);
    }
}
