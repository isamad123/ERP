using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Payroll.Payments;

/// <summary>
/// Payment batches and bank files (slice S1.40a Build items 1 to 3; FR-HRM-PAY-23, -24, FR-XM-05, -06, GHR-02). A finalized run's results are split over each employee's payment
/// accounts as of the pay date (the instruction is the effective-dated <c>hrm.employee_bank_accounts</c>: mode, account, split), and the lines are grouped into one batch per mode
/// (and company bank account for bank and wallet payments) in one transaction, so the run is covered completely or not at all. Nothing is guessed: a result with a net and no
/// usable instruction stops the whole creation with the employees listed (never silently unpaid). A batch is checked before its file can be downloaded; the file is made by the
/// bank file template (data) from the lines' own snapshot of the account, stored in the file store with its SHA-256, and who downloaded it and when is recorded. Account numbers are
/// masked everywhere but the audited reveal; the batch's findings carry line numbers and codes, never an account or an amount.
/// </summary>
internal sealed class PaymentBatchService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IFieldEncryptorProvider keys,
    IAttachmentUploader uploader,
    ITemplateDocuments templates,
    PaymentFiles files,
    PaymentBatchTemplateData fileData,
    IPayRunStages runStages,
    Erp.Kernel.Contracts.Identity.IRoleDirectory roles,
    Erp.Kernel.Contracts.Identity.IUserDirectory users,
    EmploymentApplier applier) : IPaymentBatchService
{
    public const string RunNotPayable = "errors.hrm.payment.run_not_payable";
    public const string AlreadyBatched = "errors.hrm.payment.already_batched";
    public const string NothingToPay = "errors.hrm.payment.nothing_to_pay";
    public const string Incomplete = "errors.hrm.payment.instructions_incomplete";
    public const string CompanyAccountRequired = "errors.hrm.payment.company_account_required";
    public const string CompanyAccountUnknown = "errors.hrm.payment.company_account_unknown";
    public const string CurrencyMismatch = "errors.hrm.payment.currency_mismatch";
    public const string TemplateRequired = "errors.hrm.payment.template_required";
    public const string TemplateUnknown = "errors.hrm.payment.template_unknown";
    public const string NoFileForMode = "errors.hrm.payment.no_file_for_mode";
    public const string NotValidated = "errors.hrm.payment.not_validated";
    public const string NotCancellable = "errors.hrm.payment.not_cancellable";
    public const string ReasonRequired = "errors.hrm.payment.reason_required";
    public const string FileFailed = "errors.hrm.payment.file_failed";
    public const string RevealMasked = "errors.hrm.payment.reveal_masked";
    public const string Unreadable = "errors.hrm.payment.unreadable";

    public const string NumberPurpose = "hrm.payment_lines.account_number";
    public const string IbanPurpose = "hrm.payment_lines.iban";

    private static readonly string[] Payable = ["locked", "posted"];
    private static readonly string[] Modes = ["bank_transfer", "mobile_wallet", "cheque", "cash"];

    private DbContextScopeSource Source => new(db);

    // ================================================================== create (Build items 1 and 3)

    public async Task<PeopleResult> CreateAsync(Guid runId, PaymentBatchesRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (probe, refusal) = await RunAsync(runId, PaymentPermissions.BatchesCreate, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (!Payable.Contains(probe!.Status))
        {
            return PeopleResult.Conflict(RunNotPayable, new Dictionary<string, object?> { ["status"] = probe.Status });
        }

        var now = clock.UtcNow;
        var user = actor.UserId;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {runId} for update", cancellationToken).ConfigureAwait(false);
        if (await db.Set<PaymentBatch>().AnyAsync(b => b.PayRunId == runId && b.BatchKind == "regular" && b.Status != "cancelled", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(AlreadyBatched);
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == probe.PayPeriodId, cancellationToken).ConfigureAwait(false);
        var payOn = await EarlySalary.EarlySalaryReads.PaymentDayAsync(db, probe, period, cancellationToken).ConfigureAwait(false); // S1.82a: an early payment is made on its release date
        var decimals = await DecimalsAsync(probe.CurrencyCode, cancellationToken).ConfigureAwait(false);
        // S1.39b: a reversed result is never paid (FR-XM-27, its correction run pays it); a held one waits for its release (FR-HRM-PAY-09), then the next regular run of the
        // pay group pays the original result with its own batches (R-179 ruling of 2026-12-01: through the normal run), never recalculated.
        var own = await (from r in db.Set<PayResult>().AsNoTracking()
                         join e in db.Set<PayRunEmployee>().AsNoTracking() on new { r.PayRunId, r.EmploymentId } equals new { e.PayRunId, e.EmploymentId }
                         where r.PayRunId == runId && e.Status != "excluded" && e.Status != "held" && e.Status != "cancelled"
                               && !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id)
                         select r).ToListAsync(cancellationToken).ConfigureAwait(false);
        var released = probe.Kind == PayRunKinds.Regular ? await OffCycle.SalaryHoldService.ReleasedToPayAsync(db, probe, cancellationToken).ConfigureAwait(false) : [];
        var employeeIds = own.Concat(released).Select(r => r.EmploymentId).Distinct().ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(m => employeeIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.EmployeeNo, cancellationToken).ConfigureAwait(false);
        var results = own.Concat(released.Where(x => own.All(o => o.Id != x.Id))).Select(r => new { Result = r, EmployeeNo = numbers.GetValueOrDefault(r.EmploymentId) ?? string.Empty })
            .OrderBy(x => x.EmployeeNo, StringComparer.Ordinal).ThenBy(x => x.Result.Id).ToList();
        var accounts = await db.Set<EmployeeBankAccount>().AsNoTracking()
            .Where(a => results.Select(x => x.Result.EmploymentId).Contains(a.EmploymentId) && a.ValidFrom <= payOn && (a.ValidTo == null || a.ValidTo > payOn))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var byEmployment = accounts.ToLookup(a => a.EmploymentId);

        var planned = new List<(PayResult Result, EmployeeBankAccount Account, SplitLine Line)>();
        var problems = new List<object>();
        foreach (var x in results)
        {
            if (x.Result.Net <= 0m)
            {
                continue; // nothing to pay: not a line (a negative net is a blocking flag of the run, S1.38a)
            }

            var mine = byEmployment[x.Result.EmploymentId].ToList();
            var plan = PaymentSplitRules.Plan(x.Result.Net, decimals, [.. mine.Select(a => new SplitAccount(a.Id, a.Priority, a.SplitKind, a.SplitValue))]);
            if (plan.Problem is not null)
            {
                problems.Add(new { employmentId = x.Result.EmploymentId, employeeNo = x.EmployeeNo, code = plan.Problem });
                continue;
            }

            planned.AddRange(plan.Lines.Select(l => (x.Result, mine.First(a => a.Id == l.AccountId), l)));
        }

        if (problems.Count > 0)
        {
            return PeopleResult.Conflict(Incomplete, new Dictionary<string, object?> { ["problems"] = problems });
        }

        if (planned.Count == 0)
        {
            // S1.82a (R-2109): everybody's month was already paid early, so nothing is left to pay and no batch will ever complete: the run is paid now, or its period could never close.
            if ((await EarlySalary.EarlySalaryLedger.TakenByResultAsync(db, [.. own.Select(r => r.Id)], cancellationToken).ConfigureAwait(false)).Count > 0
                && await PayableNetAsync(db, runId, cancellationToken).ConfigureAwait(false) == 0m)
            {
                var paid = await runStages.MarkPaidAsync(runId, user, tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                if (paid.ErrorKey is { } refusedPaid)
                {
                    return PeopleResult.Conflict(refusedPaid, new Dictionary<string, object?> { ["status"] = paid.Status });
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new PeopleResult(PeopleOutcome.Done, Body: new { runId, items = Array.Empty<object>(), nothingToPay = true, runStatus = paid.Status });
            }

            return PeopleResult.Conflict(NothingToPay);
        }

        // One batch per mode (and company account for bank and wallet payments).
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var batches = new List<PaymentBatch>();
        var lineRows = new List<PaymentLine>();
        foreach (var mode in Modes.Where(m => planned.Any(p => p.Account.PaymentMode == m)))
        {
            var chosen = planned.Where(p => p.Account.PaymentMode == mode).ToList();
            Guid? bankAccount = null;
            Guid? template = null;
            if (mode is "bank_transfer" or "mobile_wallet")
            {
                bankAccount = mode == "bank_transfer" ? request.CompanyBankAccountId : request.WalletBankAccountId ?? request.CompanyBankAccountId;
                if (bankAccount is null)
                {
                    return PeopleResult.Conflict(CompanyAccountRequired, new Dictionary<string, object?> { ["mode"] = mode });
                }

                var company = await files.CompanyAccountAsync(bankAccount.Value, cancellationToken).ConfigureAwait(false);
                if (company is null || company.CompanyId != probe.CompanyId)
                {
                    return PeopleResult.Conflict(CompanyAccountUnknown);
                }

                if (!string.Equals(company.CurrencyCode, probe.CurrencyCode, StringComparison.OrdinalIgnoreCase))
                {
                    return PeopleResult.Conflict(CurrencyMismatch);
                }

                var requested = mode == "bank_transfer" ? request.TemplateId : request.WalletTemplateId ?? request.TemplateId;
                var found = await ResolveTemplateAsync(requested, company.FileFormat, probe.CompanyId, cancellationToken).ConfigureAwait(false);
                if (found is null)
                {
                    return PeopleResult.Conflict(TemplateRequired, new Dictionary<string, object?> { ["mode"] = mode });
                }

                if (found == Guid.Empty)
                {
                    return PeopleResult.Conflict(TemplateUnknown);
                }

                template = found;
            }

            var count = await db.Set<PaymentBatch>().CountAsync(b => b.PayRunId == runId && b.PaymentMode == mode, cancellationToken).ConfigureAwait(false);
            var no = PaymentReferences.BatchNo(probe.RunNo, mode, count + 1);
            var batch = new PaymentBatch
            {
                Id = Guid.CreateVersion7(now), CompanyId = probe.CompanyId, PayRunId = runId, CompanyBankAccountId = bankAccount, PaymentMode = mode, TemplateId = template,
                TotalAmount = chosen.Sum(c => c.Line.Amount), LineCount = chosen.Count, ValueDate = request.ValueDate ?? payOn, CurrencyCode = probe.CurrencyCode,
                BatchNo = no, BatchKind = "regular", Status = "generated", CreatedAt = now, CreatedBy = user, UpdatedAt = now, UpdatedBy = user,
            };
            batches.Add(batch);
            var n = 0;
            foreach (var c in chosen)
            {
                n++;
                lineRows.Add(NewLine(batch, n, c.Result, c.Account, c.Line.Amount, c.Line.Note, enc, now, user));
            }
        }

        db.AddRange(batches);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        db.AddRange(lineRows);
        foreach (var b in batches)
        {
            db.Add(Event(PaymentEvents.BatchCreated, b, new { batchId = b.Id, batchNo = b.BatchNo, payRunId = runId, mode = b.PaymentMode, lineCount = b.LineCount, currencyCode = b.CurrencyCode }, now, user));
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = batches.Select(b => Summary(b)).ToList() });
    }

    /// <summary>The line of a batch from the result, the account row (copied as a snapshot, encrypted again for the line) and the planned amount.</summary>
    internal static PaymentLine NewLine(PaymentBatch batch, int lineNo, PayResult result, EmployeeBankAccount account, decimal amount, string note, IFieldEncryptor enc, DateTimeOffset now, Guid user)
    {
        byte[]? Recode(byte[]? cipher, string from, string to) => cipher is null ? null : enc.Encrypt(enc.Decrypt(cipher, from), to);
        return new PaymentLine
        {
            Id = Guid.CreateVersion7(now), CompanyId = batch.CompanyId, BatchId = batch.Id, BatchStatus = batch.Status, ResultId = result.Id, SourceRunId = result.PayRunId,
            BankAccountId = account.Id, IbanHmac = account.IbanHmac, Iban = Recode(account.Iban, BankAccountPlanner.IbanPurpose, IbanPurpose),
            AccountNumber = Recode(account.AccountNumber, BankAccountPlanner.NumberPurpose, NumberPurpose), AccountTitle = account.AccountTitle, BankId = account.BankId,
            Amount = amount, LineNo = lineNo, PaymentReference = PaymentReferences.Of(batch.BatchNo!, lineNo), PaymentMode = account.PaymentMode, SplitNote = note,
            Status = "pending", CreatedAt = now, CreatedBy = user, UpdatedAt = now, UpdatedBy = user,
        };
    }

    /// <summary>The template to use: the one asked for, else the company account's file format code; null when none, <see cref="Guid.Empty"/> when the asked one is not a usable bank file template.</summary>
    private async Task<Guid?> ResolveTemplateAsync(Guid? requested, string? code, Guid companyId, CancellationToken ct)
    {
        if (requested is { } id)
        {
            return await files.IsBankTemplateAsync(id, companyId, ct).ConfigureAwait(false) ? id : Guid.Empty;
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var found = await templates.FindActiveAsync(code, "en", PaymentEvents.OwnerType, companyId, ct).ConfigureAwait(false);
        return found?.Id;
    }

    /// <summary>
    /// Whether nothing of the run is left to pay: no line waits, is issued or failed, and the lines that are paid add up to the net of its payable results. A reversed result's failed line is
    /// settled by the reversal (its net is out of the payable net), never left open.
    /// </summary>
    internal static async Task<bool> SettledAsync(HrmDbContext db, Guid runId, CancellationToken ct)
    {
        var lines = db.Set<PaymentLine>().AsNoTracking().Where(l => l.SourceRunId == runId && l.BatchStatus != "cancelled" && !db.Set<PayResultReversal>().Any(v => v.ResultId == l.ResultId));
        if (await lines.AnyAsync(l => l.Status == "pending" || l.Status == "issued" || l.Status == "failed", ct).ConfigureAwait(false))
        {
            return false;
        }

        var paid = await lines.Where(l => l.Status == "paid").SumAsync(l => (decimal?)l.Amount, ct).ConfigureAwait(false) ?? 0m;
        return paid == await PayableNetAsync(db, runId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// G7 (R-3762; R-2170): whether no payment can ever complete the run any more: nothing of it is left to pay, and nobody's result is held (a held salary is still owed: its release is paid later, and
    /// only that payment says so).
    /// </summary>
    internal static async Task<bool> NothingLeftAsync(HrmDbContext db, Guid runId, CancellationToken ct) =>
        !await db.Set<PayRunEmployee>().AsNoTracking().AnyAsync(e => e.PayRunId == runId && e.Status == "held", ct).ConfigureAwait(false)
        && await SettledAsync(db, runId, ct).ConfigureAwait(false);

    /// <summary>
    /// The net a run's own payment lines must cover (S1.40a; S1.39b): its results with a net, of employees not excluded, not reversed (FR-XM-27), and a held employee's only once
    /// a payment line carries it (a released result's lines name this run as their source, whichever run's batch carries them), so a release after the lock never stops the
    /// run's own batch or its paid move (review S1.39b finding 3).
    /// </summary>
    internal static async Task<decimal> PayableNetAsync(HrmDbContext db, Guid runId, CancellationToken ct) =>
        await (from r in db.Set<PayResult>().AsNoTracking()
               join e in db.Set<PayRunEmployee>().AsNoTracking() on new { r.PayRunId, r.EmploymentId } equals new { e.PayRunId, e.EmploymentId }
               where r.PayRunId == runId && r.Net > 0m && e.Status != "excluded" && e.Status != "cancelled"
                     // A held result counts only once a payment line carries it (its release paid by this run's or a later run's batch, S1.39b review finding 3):
                     // an active hold is never lined (database rule), and a release after the lock waits for the next regular run without holding this run back.
                     && (e.Status != "held" || db.Set<PaymentLine>().Any(l => l.ResultId == r.Id && l.BatchStatus != "cancelled"))
                     && !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id)
               select r.Net).SumAsync(n => (decimal?)n, ct).ConfigureAwait(false) ?? 0m;

    // ================================================================== reads

    public async Task<PeopleResult> CoverageAsync(Guid runId, CancellationToken cancellationToken)
    {
        var (run, refusal) = await RunAsync(runId, PaymentPermissions.BatchesRead, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var lines = db.Set<PaymentLine>().AsNoTracking().Where(l => l.SourceRunId == runId && l.BatchStatus != "cancelled");
        var net = await PayableNetAsync(db, runId, cancellationToken).ConfigureAwait(false);
        var by = await lines.GroupBy(l => l.Status).Select(g => new { Status = g.Key, Count = g.Count(), Total = g.Sum(x => x.Amount) }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var active = by.Where(s => s.Status is not ("failed" or "reissued")).Sum(s => s.Total);
        var sample = await db.Set<PaymentBatch>().AsNoTracking().FirstOrDefaultAsync(b => b.PayRunId == runId, cancellationToken).ConfigureAwait(false);
        var amounts = false;
        if (sample is not null)
        {
            var plan = await fields.PlanAsync(PaymentBatchAccess.Fields, PaymentBatchAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
            amounts = (await plan.ResolveAsync([sample], Source, cancellationToken).ConfigureAwait(false))[0].Of("total_amount") >= FieldAccessLevel.ReadOnly;
        }

        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["runId"] = runId, ["status"] = run!.Status, ["covered"] = net == active, ["lines"] = by.ToDictionary(s => s.Status, s => s.Count),
            ["failed"] = await PaymentsOwed.Waiting(db, db.Set<PaymentLine>().AsNoTracking().Where(l => l.SourceRunId == runId)).CountAsync(cancellationToken).ConfigureAwait(false), // what waits to be paid again (G23)
        };
        if (amounts)
        {
            body["net"] = net;
            body["active"] = active;
            body["paid"] = by.Where(s => s.Status == "paid").Sum(s => s.Total);
        }

        // Gap part G2 (R-2944, R-3271): whoever may make the batches chooses the company's account and the bank file layout by name; no shipped payroll role reads either list.
        if (await scope.AllowsActionAsync(run, PayRunAccess.Scope, PaymentPermissions.BatchesCreate, Source, cancellationToken).ConfigureAwait(false))
        {
            body["companyAccounts"] = await Choices.CompanyAccountChoices.ReadAsync(db, run.CompanyId, cancellationToken).ConfigureAwait(false);
            body["bankTemplates"] = await files.BankTemplatesAsync(run.CompanyId, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: body);
    }

    public async Task<PeopleResult> ListAsync(Guid? runId, string? status, int limit, int offset, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PaymentPermissions.BatchesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = db.Set<PaymentBatch>().AsNoTracking().AsQueryable();
        if (runId is { } r)
        {
            query = query.Where(b => b.PayRunId == r);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(b => b.Status == status);
        }

        query = await scope.ApplyAsync(query, PaymentBatchAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var page = await query.OrderByDescending(b => b.CreatedAt).ThenBy(b => b.BatchNo).Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 200)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PaymentBatchAccess.Fields, PaymentBatchAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync(page, Source, cancellationToken).ConfigureAwait(false);
        var names = await DownloadedByAsync(page, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { total, items = page.Select((b, i) => Named(Summary(b, access[i].Of("total_amount") >= FieldAccessLevel.ReadOnly), b, names)).ToList() });
    }

    public async Task<PeopleResult> DetailAsync(Guid batchId, int limit, int offset, CancellationToken cancellationToken)
    {
        var (batch, refusal) = await BatchAsync(batchId, PaymentPermissions.BatchesRead, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (!await scope.AllowsActionAsync(batch!, PaymentBatchAccess.Scope, PaymentPermissions.LinesRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var plan = await fields.PlanAsync(PaymentBatchAccess.Fields, PaymentBatchAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var amounts = (await plan.ResolveAsync([batch!], Source, cancellationToken).ConfigureAwait(false))[0].Of("total_amount") >= FieldAccessLevel.ReadOnly;
        var lineQuery = db.Set<PaymentLine>().AsNoTracking().Where(l => l.BatchId == batchId);
        var rows = await (from l in lineQuery
                          join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                          join e in db.Set<Employment>().AsNoTracking() on r.EmploymentId equals e.Id
                          orderby l.LineNo
                          select new { Line = l, r.EmploymentId, e.EmployeeNo }).Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 500)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var lineFields = await fields.PlanAsync(PaymentLineAccess.Fields, PaymentLineAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var accounts = rows.Select(x => lineFields.OfCovered(x.Line)).ToList();
        var next = rows.Select(x => x.Line.ReissuedInLineId).OfType<Guid>().ToList();
        var paidIn = next.Count == 0 ? [] : await db.Set<PaymentLine>().AsNoTracking().Where(l => next.Contains(l.Id)).ToDictionaryAsync(l => l.Id, l => l.PaymentReference, cancellationToken).ConfigureAwait(false);
        var items = rows.Select((x, i) =>
        {
            var row = LineView(x.Line, x.EmploymentId, x.EmployeeNo, amounts, accounts[i], enc);
            row["reissuedInReference"] = x.Line.ReissuedInLineId is { } line ? paidIn.GetValueOrDefault(line) : null; // the page showed the internal id (G23)
            return row;
        }).ToList();
        var titles = rows.Where((x, i) => x.Line.AccountTitle is not null && accounts[i].Of("account_title") >= FieldAccessLevel.ReadOnly).Count();
        if (titles > 0)
        {
            await accessLog.RecordAsync("hrm.payment_lines", null, TitleField, "view", titles, cancellationToken).ConfigureAwait(false); // before the answer leaves (GHR-02; review S1.84 L4)
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            batch = Named(Summary(batch!, amounts), batch!, await DownloadedByAsync([batch!], cancellationToken).ConfigureAwait(false)), validation = batch!.Validation?.RootElement, lines = items, total = await lineQuery.CountAsync(cancellationToken).ConfigureAwait(false),
            payAgain = await PaymentsOwed.Waiting(db, lineQuery).CountAsync(cancellationToken).ConfigureAwait(false),
            confirm = await MayConfirmAsync(batch!, cancellationToken).ConfigureAwait(false),
            confirmations = await ConfirmationsAsync(batch!, cancellationToken).ConfigureAwait(false),
        });
    }

    private async Task<IReadOnlyDictionary<Guid, string>> DownloadedByAsync(IEnumerable<PaymentBatch> batches, CancellationToken ct) =>
        await users.DisplayNamesAsync([.. batches.Select(b => b.DownloadedBy).OfType<Guid>().Distinct()], ct).ConfigureAwait(false);

    /// <summary>Who downloaded the file, by name (G23): the pages showed the internal id.</summary>
    private static Dictionary<string, object?> Named(Dictionary<string, object?> row, PaymentBatch b, IReadOnlyDictionary<Guid, string> names)
    {
        row["downloadedByName"] = b.DownloadedBy is { } by ? names.GetValueOrDefault(by) : null;
        return row;
    }

    /// <summary>
    /// Whether the caller may say that the bank made the waiting payments of this batch (G23, R-3635, R-3636), how many wait and from which day the bank can have made them; null when there is nothing
    /// to confirm or the caller has no right to.
    /// </summary>
    private async Task<object?> MayConfirmAsync(PaymentBatch batch, CancellationToken ct)
    {
        if (!PaymentStatusService.Confirmable(batch) || !await permissions.HasPermissionAsync(PaymentPermissions.StatusImport, ct).ConfigureAwait(false)
            || !await scope.AllowsActionAsync(batch, PaymentBatchAccess.Scope, PaymentPermissions.StatusImport, Source, ct).ConfigureAwait(false))
        {
            return null;
        }

        var waiting = await db.Set<PaymentLine>().AsNoTracking().CountAsync(l => l.BatchId == batch.Id && l.Status == "pending", ct).ConfigureAwait(false);
        return waiting == 0 ? null : new { answer = await ConfirmAnswerAsync(db, roles, batch, actor.UserId, clock.UtcNow, null, ct).ConfigureAwait(false), waiting };
    }

    /// <summary>One of <see cref="PaymentConfirmations.All"/>: whoever made the batch answers for its payments, with or without a file of the bank, only when no other active person can (R-3636, review point R-3796).</summary>
    internal static async Task<string> ConfirmAnswerAsync(HrmDbContext db, Erp.Kernel.Contracts.Identity.IRoleDirectory roles, PaymentBatch batch, Guid caller, DateTimeOffset now, System.Data.Common.DbTransaction? tx, CancellationToken ct)
    {
        var made = await OwnEmployment.SameAsync(db, batch.CreatedBy, caller, ct).ConfigureAwait(false); // the person, not one account of theirs (R-3958)
        return PaymentConfirmations.Decide(made ? caller : batch.CreatedBy, caller, made && await roles.AnybodyElseHoldsAsync(PaymentPermissions.StatusImport, PaymentBatchAccess.Scope.Resource, batch.CompanyId, caller, now, tx, ct).ConfigureAwait(false));
    }

    /// <summary>What was confirmed without a file of the bank, with the name of who did.</summary>
    private async Task<IReadOnlyList<Dictionary<string, object?>>> ConfirmationsAsync(PaymentBatch batch, CancellationToken ct)
    {
        if (batch.Confirmations is null)
        {
            return [];
        }

        var entries = batch.Confirmations.RootElement.EnumerateArray().Select(e => e.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.Ordinal)).ToList();
        var by = entries.Select(e => ((JsonElement)e["by"]!).GetGuid()).ToList();
        var names = await users.DisplayNamesAsync([.. by.Distinct()], ct).ConfigureAwait(false);
        for (var i = 0; i < entries.Count; i++)
        {
            entries[i]["byName"] = names.GetValueOrDefault(by[i]);
        }

        return entries;
    }

    private static Dictionary<string, object?> LineView(PaymentLine l, Guid employmentId, string employeeNo, bool amounts, FieldAccessMap account, IFieldEncryptor enc)
    {
        var row = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = l.Id, ["lineNo"] = l.LineNo, ["reference"] = l.PaymentReference, ["employmentId"] = employmentId, ["employeeNo"] = employeeNo, ["status"] = l.Status, ["mode"] = l.PaymentMode,
            ["accountTitle"] = Title(l, account), ["bankId"] = l.BankId,
            ["accountNumber"] = account.Of("account_number") == FieldAccessLevel.Hidden ? null : Masked(l.AccountNumber, NumberPurpose, enc),
            ["iban"] = account.Of("iban") == FieldAccessLevel.Hidden ? null : Masked(l.Iban, IbanPurpose, enc),
            ["bankReference"] = l.BankReference, ["failureReason"] = l.FailureReason, ["reissuedInLineId"] = l.ReissuedInLineId, ["valueDate"] = l.ValueDate, ["statusAt"] = l.StatusAt, ["splitNote"] = l.SplitNote,
        };
        if (amounts)
        {
            row["amount"] = l.Amount;
        }

        return row;
    }

    internal static readonly string[] TitleField = ["account_title"];

    /// <summary>The account title as the caller's roles show it on this line (S1.84a, R-2281): it is a copy of the employee's bank account and follows the same class. The numbers are always masked; hidden, they are left out.</summary>
    internal static string? Title(PaymentLine l, FieldAccessMap account) => account.Of("account_title") switch
    {
        FieldAccessLevel.Hidden => null,
        FieldAccessLevel.Masked => l.AccountTitle is { } title ? FieldShaping.Mask(System.Text.Json.Nodes.JsonValue.Create(title))?.GetValue<string>() : null,
        _ => l.AccountTitle,
    };

    internal static string? Masked(byte[]? cipher, string purpose, IFieldEncryptor enc)
    {
        if (cipher is null)
        {
            return null;
        }

        try
        {
            var plain = Encoding.UTF8.GetString(enc.Decrypt(cipher, purpose));
            return plain.Length <= 4 ? new string('*', plain.Length) : new string('*', plain.Length - 4) + plain[^4..];
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    // ================================================================== validate (Build item 3)

    public async Task<PeopleResult> ValidateAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var (_, refusal) = await BatchAsync(batchId, PaymentPermissions.BatchesCreate, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.payment_batches where id = {batchId} for update", cancellationToken).ConfigureAwait(false); // cancelled or downloaded meanwhile (review G23 R-3803)
        var batch = await db.Set<PaymentBatch>().FirstAsync(b => b.Id == batchId, cancellationToken).ConfigureAwait(false);
        if (batch.Status is "cancelled" or "paid" || batch.DownloadedAt is not null)
        {
            return PeopleResult.Conflict(NotCancellable, new Dictionary<string, object?> { ["status"] = batch.Status }); // the findings a file was made under are kept
        }

        var found = await FindingsAsync(batch, cancellationToken).ConfigureAwait(false);
        var blocking = found.Count(f => f.Blocking);
        batch.Validation = JsonSerializer.SerializeToDocument(new
        {
            at = now, blocking, warnings = found.Count - blocking,
            items = found.Select(f => new { code = f.Code, lineNo = f.LineNo, blocking = f.Blocking }),
        }, JsonSerializerOptions.Web);
        if (blocking == 0)
        {
            batch.ValidatedAt = now;
            if (batch.Status == "generated")
            {
                batch.Status = "validated";
            }
        }
        else
        {
            batch.ValidatedAt = null;
            if (batch.Status == "validated")
            {
                batch.Status = "generated";
            }
        }

        EmploymentApplier.Bump(batch, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { batchId, passed = blocking == 0, blocking, warnings = found.Count - blocking, items = found.Select(f => new { code = f.Code, lineNo = f.LineNo, blocking = f.Blocking }) });
    }

    /// <summary>The findings of a batch as it stands: line facts (with the account fields decrypted for the check only), the template's needs, the run's status and totals.</summary>
    internal async Task<IReadOnlyList<PaymentFinding>> FindingsAsync(PaymentBatch batch, CancellationToken ct)
    {
        var found = new List<PaymentFinding>();
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        var rows = await db.Set<PaymentLine>().AsNoTracking().Where(l => l.BatchId == batch.Id).OrderBy(l => l.LineNo).ToListAsync(ct).ConfigureAwait(false);
        string? Plain(byte[]? cipher, string purpose)
        {
            try
            {
                return cipher is null ? null : Encoding.UTF8.GetString(enc.Decrypt(cipher, purpose));
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        // An account that stopped since the batch was made, or before a late batch was (R-3717).
        var today = await applier.TodayAsync(batch.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var paidTo = rows.Where(l => l.BankAccountId is not null).Select(l => l.BankAccountId!.Value).Distinct().ToList();
        var ended = await db.Set<EmployeeBankAccount>().AsNoTracking().Where(a => paidTo.Contains(a.Id) && a.ValidTo <= today).Select(a => a.Id).ToHashSetAsync(ct).ConfigureAwait(false);
        var facts = rows.Select(l => new PaymentLineFacts(l.LineNo ?? 0, l.ResultId, l.Amount, l.PaymentMode ?? batch.PaymentMode, l.BankId, Plain(l.Iban, IbanPurpose), Plain(l.AccountNumber, NumberPurpose), l.PaymentReference,
            l.SplitNote == PaymentSplitRules.PaidAgain ? null : l.BankAccountId, // a refused part of a split salary may go to the account that takes the rest (review G23 R-3798)
            l.BankAccountId is { } account && ended.Contains(account))).ToList();
        var needs = PaymentTemplateNeeds.None;
        if (batch.PaymentMode is "bank_transfer" or "mobile_wallet")
        {
            if (batch.TemplateId is not { } template)
            {
                found.Add(new PaymentFinding(PaymentChecks.TemplateMissing, null, true));
            }
            else
            {
                IReadOnlyList<string>? used;
                IReadOnlyList<TemplateFieldLimit>? limits = null;
                try
                {
                    used = await templates.UsedFieldsAsync(template, ct).ConfigureAwait(false);
                    limits = await templates.FieldLimitsAsync(template, ct).ConfigureAwait(false);
                }
                catch (TemplateDocumentException)
                {
                    used = null; // the caller may not read templates: the batch cannot be checked against its layout, so it is not ready
                }

                if (used is null || limits is null)
                {
                    found.Add(new PaymentFinding(PaymentChecks.TemplateMissing, null, true));
                }
                else
                {
                    // Line needs come from the fields of the lines only (a company field named iban is not a line field, review M6); the company's own fields the layout uses must exist.
                    needs = new PaymentTemplateNeeds(used.Any(p => p.StartsWith("lines[].", StringComparison.Ordinal) && p.EndsWith(".iban", StringComparison.Ordinal)),
                        used.Any(p => p.StartsWith("lines[].", StringComparison.Ordinal) && p.EndsWith(".account_number", StringComparison.Ordinal)),
                        used.Any(p => p.StartsWith("lines[].", StringComparison.Ordinal) && p.EndsWith(".bank_code", StringComparison.Ordinal)),
                        used.Any(p => p.StartsWith("lines[].", StringComparison.Ordinal) && p.EndsWith(".iban_if_any", StringComparison.Ordinal)),
                        used.Any(p => p.StartsWith("lines[].", StringComparison.Ordinal) && p.EndsWith(".account_number_if_any", StringComparison.Ordinal)));
                    var wantsNumber = used.Contains("company.account_number");
                    var wantsIban = used.Contains("company.iban");
                    if ((wantsNumber || wantsIban) && batch.CompanyBankAccountId is { } companyAccount)
                    {
                        var values = await files.CompanyAccountValuesAsync(companyAccount, ct).ConfigureAwait(false);
                        if ((wantsNumber && string.IsNullOrWhiteSpace(values.Number)) || (wantsIban && string.IsNullOrWhiteSpace(values.Iban)))
                        {
                            found.Add(new PaymentFinding(PaymentChecks.AccountMissingCompany, null, true));
                        }
                    }

                    // What people typed must fit where the layout prints it (review point R-3795).
                    var fit = limits.ToDictionary(l => l.Path, StringComparer.Ordinal);
                    found.AddRange((await fileData.TypedTextsAsync(batch.Id, [.. fit.Keys], ct).ConfigureAwait(false)).Where(x => !PaymentChecks.Fits(x.Value, fit[x.Path].Characters, fit[x.Path].MaxLength))
                        .Select(x => x.LineNo).Distinct().Order().Select(no => new PaymentFinding(no is null ? PaymentChecks.CompanyTextUnfit : PaymentChecks.TextUnfit, no, true)));
                }
            }
        }

        found.AddRange(PaymentChecks.Lines(facts, needs, batch.TotalAmount));
        if (batch.LineCount != rows.Count)
        {
            found.Add(new PaymentFinding(PaymentChecks.TotalMismatch, null, true));
        }

        if (batch.PayRunId is { } runId)
        {
            var status = await db.Set<PayRun>().AsNoTracking().Where(r => r.Id == runId).Select(r => r.Status).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (status is null || !(Payable.Contains(status) || status is "paid"))
            {
                found.Add(new PaymentFinding(PaymentChecks.RunNotFinalized, null, true));
            }

            if (batch.BatchKind == "regular")
            {
                var net = await PayableNetAsync(db, runId, ct).ConfigureAwait(false);
                var active = await db.Set<PaymentLine>().AsNoTracking().Where(l => l.SourceRunId == runId && l.BatchStatus != "cancelled" && l.Status != "failed" && l.Status != "reissued")
                    .SumAsync(l => (decimal?)l.Amount, ct).ConfigureAwait(false) ?? 0m;
                // A payment the bank refused is still owed: it waits to be paid again and is part of what the run pays, or the run's cash and cheque lists would wait for it (G23, R-3632).
                active += await PaymentsOwed.Waiting(db, db.Set<PaymentLine>().AsNoTracking().Where(l => l.SourceRunId == runId)).SumAsync(l => (decimal?)l.Amount, ct).ConfigureAwait(false) ?? 0m;
                if (PaymentChecks.RunTotal(net, active) is { } mismatch)
                {
                    found.Add(mismatch);
                }
            }
        }

        return found;
    }

    // ================================================================== download (Build item 3)

    public async Task<PeopleResult> DownloadAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var (probe, refusal) = await BatchAsync(batchId, PaymentPermissions.BankFileDownload, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (probe!.PaymentMode is not ("bank_transfer" or "mobile_wallet"))
        {
            return PeopleResult.Conflict(NoFileForMode);
        }

        if (probe.Status is "cancelled")
        {
            return PeopleResult.Conflict(NotCancellable, new Dictionary<string, object?> { ["status"] = probe.Status });
        }

        // The file is made only from a batch whose validation just now finds nothing blocking (totals and every rule are checked again, not trusted from earlier).
        var found = await FindingsAsync(probe, cancellationToken).ConfigureAwait(false);
        if (found.Any(f => f.Blocking))
        {
            return PeopleResult.Conflict(NotValidated, new Dictionary<string, object?> { ["blocking"] = found.Count(f => f.Blocking), ["items"] = found.Select(f => new { code = f.Code, lineNo = f.LineNo, blocking = f.Blocking }) });
        }

        var now = clock.UtcNow;
        var user = actor.UserId;
        if (probe.FileId is { } existing)
        {
            await accessLog.RecordAsync("hrm.payment_batches", batchId, ["file"], "export", 1, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { batchId, fileId = existing, checksum = probe.FileChecksum, downloadedAt = probe.DownloadedAt, downloadedBy = probe.DownloadedBy, first = false });
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.payment_batches where id = {batchId} for update", cancellationToken).ConfigureAwait(false);
        var batch = await db.Set<PaymentBatch>().FirstAsync(b => b.Id == batchId, cancellationToken).ConfigureAwait(false);
        await db.Entry(batch).ReloadAsync(cancellationToken).ConfigureAwait(false);
        if (batch.FileId is { } already)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { batchId, fileId = already, checksum = batch.FileChecksum, downloadedAt = batch.DownloadedAt, downloadedBy = batch.DownloadedBy, first = false });
        }

        if (batch.Status == "cancelled")
        {
            return PeopleResult.Conflict(NotCancellable, new Dictionary<string, object?> { ["status"] = batch.Status });
        }

        // Only the payment service itself may render a batch's file (the template data answers only while this is allowed: review S1.40a M2).
        files.Allow(batchId);
        string content;
        try
        {
            var rendered = await templates.RenderAsync(batch.TemplateId!.Value, batchId, cancellationToken).ConfigureAwait(false);
            content = rendered.Html;
        }
        catch (TemplateDocumentException ex)
        {
            files.Revoke(batchId);
            return PeopleResult.Conflict(FileFailed, new Dictionary<string, object?> { ["reason"] = ex.ErrorKey });
        }

        var bytes = new UTF8Encoding(false).GetBytes(content);
        var checksum = Convert.ToHexStringLower(SHA256.HashData(bytes));
        AttachmentInfo stored;
        try
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"bank-file-{batch.BatchNo!.Replace('/', '-')}.txt");
            stored = await uploader.UploadAsync(new AttachmentUpload(PaymentEvents.OwnerType, batchId, name, bytes, "bank_file", null, true, null), cancellationToken).ConfigureAwait(false);
        }
        catch (AttachmentUploadException ex)
        {
            return PeopleResult.Conflict(FileFailed, new Dictionary<string, object?> { ["reason"] = ex.ErrorKey });
        }
        finally
        {
            files.Revoke(batchId);
        }

        batch.FileId = stored.Id;
        batch.FileChecksum = checksum;
        batch.DownloadedAt = now;
        batch.DownloadedBy = user;
        batch.Status = "downloaded";
        EmploymentApplier.Bump(batch, now, user);
        db.Add(Event(PaymentEvents.BatchDownloaded, batch, new { batchId, batchNo = batch.BatchNo, fileId = stored.Id, checksum, by = user }, now, user));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await accessLog.RecordAsync("hrm.payment_batches", batchId, ["file", "account_number", "iban"], "export", batch.LineCount, cancellationToken).ConfigureAwait(false); // before the file leaves (GHR-02)
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { batchId, fileId = stored.Id, checksum, downloadedAt = now, downloadedBy = user, first = true });
    }

    // ================================================================== cancel

    public async Task<PeopleResult> CancelAsync(Guid batchId, PaymentBatchCancelRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (probe, refusal) = await BatchAsync(batchId, PaymentPermissions.BatchesCreate, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 500)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonRequired] });
        }

        var now = clock.UtcNow;
        var user = actor.UserId;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (probe!.PayRunId is { } runId)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {runId} for update", cancellationToken).ConfigureAwait(false);
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.payment_batches where id = {batchId} for update", cancellationToken).ConfigureAwait(false);
        var batch = await db.Set<PaymentBatch>().FirstAsync(b => b.Id == batchId, cancellationToken).ConfigureAwait(false);
        if (batch.Status is "cancelled" or "paid")
        {
            return PeopleResult.Conflict(NotCancellable, new Dictionary<string, object?> { ["status"] = batch.Status });
        }

        // The run's regular batches are cancelled together, so a run is never left half covered (review S1.40a M4), and only while nothing has left the building: a downloaded file, an issued
        // cheque or any decided line stops it (review H1: the bank may already be processing the file; after that, unpaid lines leave only through the bank's reply and a re-payment).
        // A repayment is cancelled on its own (G23, R-3634): what it was to pay is owed again and is paid again from it (PaymentsOwed.Waiting).
        var batches = batch.BatchKind == "regular" && batch.PayRunId is { } rid
            ? await db.Set<PaymentBatch>().Where(b => b.PayRunId == rid && b.BatchKind == "regular" && b.Status != "cancelled").ToListAsync(cancellationToken).ConfigureAwait(false)
            : [batch];
        var ids = batches.Select(b => b.Id).ToList();
        var lines = await db.Set<PaymentLine>().Where(l => ids.Contains(l.BatchId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (batches.Exists(b => b.DownloadedAt is not null || b.Status is "downloaded" or "partially_paid" or "paid") || lines.Exists(l => l.Status != "pending"))
        {
            return PeopleResult.Conflict(NotCancellable, new Dictionary<string, object?> { ["status"] = batch.Status });
        }

        foreach (var l in lines)
        {
            l.BatchStatus = "cancelled";
            EmploymentApplier.Bump(l, now, user);
        }

        foreach (var b in batches)
        {
            b.Status = "cancelled";
            b.CancelledAt = now;
            b.CancelReason = reason;
            EmploymentApplier.Bump(b, now, user);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { cancelled = batches.Select(b => Summary(b, true)).ToList() });
    }

    // ================================================================== reveal (GHR-02)

    public async Task<PeopleResult> RevealAsync(Guid lineId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PaymentPermissions.Reveal, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(PaymentPermissions.LinesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var line = await db.Set<PaymentLine>().AsNoTracking().FirstOrDefaultAsync(l => l.Id == lineId, cancellationToken).ConfigureAwait(false);
        if (line is null || !await scope.AllowsActionAsync(line, PaymentLineAccess.Scope, PaymentPermissions.Reveal, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        string? number, iban;
        try
        {
            number = line.AccountNumber is null ? null : Encoding.UTF8.GetString(enc.Decrypt(line.AccountNumber, NumberPurpose));
            iban = line.Iban is null ? null : Encoding.UTF8.GetString(enc.Decrypt(line.Iban, IbanPurpose));
        }
        catch (CryptographicException)
        {
            return PeopleResult.Conflict(Unreadable);
        }

        var shown = new List<string>();
        if (number is not null)
        {
            shown.Add("account_number");
        }

        if (iban is not null)
        {
            shown.Add("iban");
        }

        if (shown.Count > 0)
        {
            await accessLog.RecordAsync("hrm.payment_lines", line.Id, shown, "view", 1, cancellationToken).ConfigureAwait(false); // before the answer
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { id = line.Id, accountNumber = number, iban });
    }

    // ================================================================== helpers

    internal async Task<(PayRun? Run, PeopleResult? Refusal)> RunAsync(Guid runId, string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        return run is null || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, permission, Source, ct).ConfigureAwait(false) ? (null, PeopleResult.NotFound) : (run, null);
    }

    internal async Task<(PaymentBatch? Batch, PeopleResult? Refusal)> BatchAsync(Guid batchId, string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var batch = await db.Set<PaymentBatch>().AsNoTracking().FirstOrDefaultAsync(b => b.Id == batchId, ct).ConfigureAwait(false);
        return batch is null || !await scope.AllowsActionAsync(batch, PaymentBatchAccess.Scope, permission, Source, ct).ConfigureAwait(false) ? (null, PeopleResult.NotFound) : (batch, null);
    }

    /// <summary>The currency's minor-unit digits, never more than the four a money column holds (numeric(19,4)).</summary>
    private async Task<int> DecimalsAsync(string currency, CancellationToken ct) =>
        Math.Clamp((await db.Database.SqlQuery<int>($"select decimals as \"Value\" from ref.currencies where code = {currency}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault(2), 0, 4);

    internal static Dictionary<string, object?> Summary(PaymentBatch b, bool amounts = true)
    {
        var row = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = b.Id, ["batchNo"] = b.BatchNo, ["payRunId"] = b.PayRunId, ["companyId"] = b.CompanyId, ["mode"] = b.PaymentMode, ["kind"] = b.BatchKind, ["status"] = b.Status,
            ["lineCount"] = b.LineCount, ["currencyCode"] = b.CurrencyCode, ["valueDate"] = b.ValueDate, ["companyBankAccountId"] = b.CompanyBankAccountId, ["templateId"] = b.TemplateId,
            ["validatedAt"] = b.ValidatedAt, ["downloadedAt"] = b.DownloadedAt, ["downloadedBy"] = b.DownloadedBy, ["fileId"] = b.FileId, ["fileChecksum"] = b.FileChecksum,
            ["cancelledAt"] = b.CancelledAt, ["cancelReason"] = b.CancelReason, ["rowVersion"] = b.RowVersion,
        };
        if (amounts)
        {
            row["totalAmount"] = b.TotalAmount;
        }

        return row;
    }

    internal static OutboxMessage Event(string eventType, PaymentBatch batch, object payload, DateTimeOffset now, Guid by) => new()
    {
        Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = eventType, AggregateType = "hrm.payment_batch", AggregateId = batch.Id,
        Payload = JsonSerializer.SerializeToDocument(payload, JsonSerializerOptions.Web), Headers = JsonSerializer.SerializeToDocument(new { actor = by }, JsonSerializerOptions.Web),
    };
}
