using System.Globalization;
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
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Payslips;

/// <summary>
/// Payslips (slice S1.40b Build items 7 to 9; FR-HRM-PAY-28, FR-HRM-DOC-08, FR-HRM-SSP-01, GHR-06). Making them is a job that runs as the payroll person who asked, for a run that is locked or
/// later. An employee reads only their own payslips (their employments are the signed-in user's, whatever their status); everybody else needs <c>hrm.pay.payslip.read_all</c>, the data scope of the
/// result and the salary class. The stored PDF opens after sign-in without a password; the protected copy is made on request with the company's password rule by the approved tool, and the password
/// is never stored in clear, returned, logged or e-mailed. Every payslip file is sensitive: each read is in the access log. A payslip that is not the caller's and not in their scope is "not found".
/// </summary>
internal sealed class PayslipService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISensitiveAccessLog accessLog,
    IJobRequests jobs,
    IAttachmentReader reader,
    IPdfProtector protector,
    PayslipAccess access,
    PayslipGenerator generator,
    PayslipNotifier notifier,
    PayslipPasswords passwords,
    PayslipYtd ytd,
    ISettings settings) : IPayslipService
{
    private DbContextScopeSource Source => new(db);

    // ================================================================== make

    public async Task<PeopleResult> GenerateAsync(Guid runId, PayslipGenerateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PayslipPermissions.Generate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (run is null || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, PayslipPermissions.Generate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!PayslipGenerator.FinalRunStatuses.Contains(run.Status))
        {
            return PeopleResult.Conflict(PayslipErrors.RunNotFinal, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        if (await generator.TemplateAsync(run.CompanyId, run.Kind, cancellationToken).ConfigureAwait(false) is null)
        {
            return PeopleResult.Conflict(PayslipErrors.NoTemplate);
        }

        var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["pay_run_id"] = run.Id.ToString(), ["regenerate"] = request.Regenerate, ["employment_id"] = request.EmploymentId?.ToString(),
        });
        var jobRunId = await jobs.QueueAsync(new JobRequest(PayslipEvents.GenerateJob, run.CompanyId, parameters, actor.UserId), null, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { runId = run.Id, jobRunId, regenerate = request.Regenerate });
    }

    // ================================================================== status of a run

    public async Task<PeopleResult> RunStatusAsync(Guid runId, int limit, int offset, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.ReadAll, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (run is null || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, PayslipPermissions.ReadAll, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // A reversed result has no payslip (review S1.39b finding 9): the run's status counts the others.
        var results = await scope.ApplyAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == runId && !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id)), PayResultAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var total = await results.CountAsync(cancellationToken).ConfigureAwait(false);
        var made = await results.CountAsync(r => db.Set<Payslip>().Any(p => p.ResultId == r.Id && p.Status == "generated"), cancellationToken).ConfigureAwait(false);
        var page = await (from r in results
                          join e in db.Set<Employment>().AsNoTracking() on r.EmploymentId equals e.Id
                          orderby e.EmployeeNo, r.Id
                          select new { r.Id, r.EmploymentId, e.EmployeeNo }).Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 500)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = page.Select(x => x.Id).ToList();
        var slips = (await db.Set<Payslip>().AsNoTracking().Where(p => ids.Contains(p.ResultId) && p.Status == "generated").ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(p => p.ResultId);
        var slipIds = slips.Values.Select(s => s.Id).ToList();
        var deliveries = (await db.Set<PayslipDelivery>().AsNoTracking().Where(d => slipIds.Contains(d.PayslipId)).ToListAsync(cancellationToken).ConfigureAwait(false))
            .GroupBy(d => d.PayslipId).ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.Attempt).First());
        var emailed = await db.Set<PayslipDelivery>().AsNoTracking().CountAsync(d => d.Status == "queued" && db.Set<Payslip>().Any(p => p.Id == d.PayslipId && p.PayRunId == runId && p.Status == "generated"), cancellationToken).ConfigureAwait(false);
        var skipped = await db.Set<PayslipDelivery>().AsNoTracking().CountAsync(d => d.Status == "skipped" && db.Set<Payslip>().Any(p => p.Id == d.PayslipId && p.PayRunId == runId && p.Status == "generated"), cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            runId, runStatus = run.Status, canGenerate = PayslipGenerator.FinalRunStatuses.Contains(run.Status),
            summary = new { results = total, generated = made, missing = total - made, noticesQueued = emailed, noticesSkipped = skipped },
            items = page.Select(x => new
            {
                resultId = x.Id, employmentId = x.EmploymentId, employeeNo = x.EmployeeNo,
                payslip = slips.TryGetValue(x.Id, out var s) ? new { id = s.Id, version = s.Version, generatedAt = s.GeneratedAt, readAt = s.ReadAt } : null,
                notice = slips.TryGetValue(x.Id, out var s2) && deliveries.TryGetValue(s2.Id, out var d) ? new { status = d.Status, reason = d.Reason, attempt = d.Attempt, at = d.DeliveredAt ?? d.CreatedAt } : null,
            }),
        });
    }

    // ================================================================== lists

    public async Task<PeopleResult> OfEmploymentAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.ReadAll, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return PeopleResult.NotFound;
        }

        var results = await scope.ApplyActionAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.EmploymentId == employmentId), PayResultAccess.Scope, PayslipPermissions.ReadAll, Source, cancellationToken).ConfigureAwait(false);
        var rows = await Rows(results.Select(r => r.Id), cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { employmentId, items = rows });
    }

    public async Task<PeopleResult> MineAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.OwnRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await access.OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var ids = db.Set<PayResult>().AsNoTracking().Where(r => own.Contains(r.EmploymentId)).Select(r => r.Id);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = await Rows(ids, cancellationToken, includeNet: true).ConfigureAwait(false) });
    }

    /// <summary>The current payslips of the given results, newest period first; the net only on the employee's own list.</summary>
    private async Task<List<object>> Rows(IQueryable<Guid> resultIds, CancellationToken ct, bool includeNet = false)
    {
        var rows = await (from s in db.Set<Payslip>().AsNoTracking()
                          join r in db.Set<PayResult>().AsNoTracking() on s.ResultId equals r.Id
                          join p in db.Set<PayPeriod>().AsNoTracking() on s.PayPeriodId equals p.Id
                          join run in db.Set<PayRun>().AsNoTracking() on s.PayRunId equals run.Id
                          where s.Status == "generated" && resultIds.Contains(s.ResultId)
                          orderby p.StartDate descending, s.GeneratedAt descending
                          select new { s, r.Net, r.TaxYear, p.PeriodNo, p.StartDate, p.EndDate, p.PaymentDate, run.RunNo, run.CurrencyCode, run.Kind, run.Id }).ToListAsync(ct).ConfigureAwait(false);
        var early = await EarlySalary.EarlySalaryReads.ReleaseDatesAsync(db, [.. rows.Where(x => x.Kind == PayRunKinds.EarlySalary).Select(x => x.Id)], ct).ConfigureAwait(false);
        return [.. rows.Select(x => (object)new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = x.s.Id, ["employmentId"] = x.s.EmploymentId, ["version"] = x.s.Version, ["runNo"] = x.RunNo, ["taxYear"] = x.TaxYear, ["periodNo"] = x.PeriodNo, ["startDate"] = x.StartDate, ["endDate"] = x.EndDate,
            ["runKind"] = x.Kind, ["provisional"] = x.Kind == PayRunKinds.EarlySalary, ["paymentDate"] = early.TryGetValue(x.Id, out var on) ? on : x.PaymentDate, ["currencyCode"] = x.CurrencyCode, ["generatedAt"] = x.s.GeneratedAt, ["readAt"] = x.s.ReadAt, ["net"] = includeNet ? x.Net : null,
        })];
    }

    // ================================================================== one payslip

    private async Task<(Payslip? Slip, PayResult? Result, PeopleResult? Refusal)> OpenAsync(Guid id, bool readAllOnly, CancellationToken ct)
    {
        var slip = await db.Set<Payslip>().FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false);
        var result = slip is null ? null : await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == slip.ResultId, ct).ConfigureAwait(false);
        if (slip is null || result is null)
        {
            return (null, null, PeopleResult.NotFound);
        }

        var allowed = readAllOnly ? await access.CanSeeAllAsync(result, ct).ConfigureAwait(false) : await access.CanSeeAsync(result, ct).ConfigureAwait(false);
        return allowed ? (slip, result, null) : (null, null, PeopleResult.NotFound);
    }

    public async Task<PeopleResult> GetAsync(Guid payslipId, CancellationToken cancellationToken)
    {
        var (slip, result, refusal) = await OpenAsync(payslipId, false, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == slip!.PayPeriodId, cancellationToken).ConfigureAwait(false);
        var totals = await ytd.TotalsAsync(result!, period, cancellationToken).ConfigureAwait(false);
        var deliveries = await db.Set<PayslipDelivery>().AsNoTracking().Where(d => d.PayslipId == slip!.Id).OrderByDescending(d => d.Attempt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var run = await db.Set<PayRun>().AsNoTracking().FirstAsync(r => r.Id == slip!.PayRunId, cancellationToken).ConfigureAwait(false);
        var trace = await EarlySalary.EarlySalaryReads.TraceAsync(db, result!.Id, cancellationToken).ConfigureAwait(false);
        var early = run.Kind == PayRunKinds.EarlySalary ? trace?.Release : null;
        var showTax = early is null || await EarlySalary.EarlySalaryReads.ShowsTaxAsync(settings, result.CompanyId, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            id = slip!.Id, employmentId = slip.EmploymentId, version = slip.Version, status = slip.Status, runNo = run.RunNo, taxYear = result!.TaxYear, periodNo = period.PeriodNo, startDate = period.StartDate,
            endDate = period.EndDate, runKind = run.Kind, provisional = early is not null, paymentDate = early?.ReleaseDate ?? period.PaymentDate, currencyCode = run.CurrencyCode, generatedAt = slip.GeneratedAt, readAt = slip.ReadAt, language = slip.Language,
            net = result.Net, gross = result.Gross, deductions = result.Deductions,
            yearToDate = new { gross = totals.Gross, deductions = totals.Deductions, net = totals.Net, taxableIncome = totals.TaxableIncomeYtd, tax = totals.TaxYtd, periods = totals.Periods },
            earlySalary = early is null ? null : new
            {
                releaseDate = early.ReleaseDate, projectedFrom = showTax ? early.ProjectedFrom : (DateOnly?)null, assumedDays = showTax ? early.AssumedDays : (int?)null, projectedGross = showTax ? early.Gross : (decimal?)null,
                projectedDeductions = showTax ? early.Deductions : (decimal?)null, projectedNet = showTax ? early.Net : (decimal?)null, amount = result.Net,
            },
            earlyReleases = trace?.Taken.Select(t => new { periodStart = t.PeriodStart ?? period.StartDate, balance = t.Balance, taken = t.Taken, carriedForward = t.CarriedForward }) ?? [],
            deliveries = deliveries.Select(d => new { d.Attempt, d.Channel, d.Status, d.Reason, requestedBy = d.RequestedBy, at = d.DeliveredAt ?? d.CreatedAt }),
        });
    }

    // ================================================================== the file

    public async Task<PeopleResult> FileAsync(Guid payslipId, bool protectedCopy, CancellationToken cancellationToken)
    {
        var (slip, result, refusal) = await OpenAsync(payslipId, false, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        AttachmentContent content;
        try
        {
            content = await reader.ReadAsync(slip!.FileId, cancellationToken).ConfigureAwait(false);
        }
        catch (AttachmentUploadException e)
        {
            return PeopleResult.Conflict(e.ErrorKey);
        }

        var bytes = content.Content;
        if (protectedCopy)
        {
            var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == slip.EmploymentId, cancellationToken).ConfigureAwait(false);
            var (password, error) = await passwords.ForAsync(employment, cancellationToken).ConfigureAwait(false);
            if (error is not null || password is null)
            {
                return PeopleResult.Conflict(error ?? PayslipErrors.PasswordUnavailable);
            }

            if (!protector.IsAvailable)
            {
                return PeopleResult.Conflict(PayslipErrors.ProtectorUnavailable);
            }

            try
            {
                bytes = await protector.ProtectAsync(bytes, password, cancellationToken).ConfigureAwait(false);
            }
            catch (PdfProtectionException e)
            {
                return PeopleResult.Conflict(e.ErrorKey);
            }
        }

        var now = clock.UtcNow;
        await accessLog.RecordAsync("hrm.payslips", slip.Id, ["file"], "export", 1, cancellationToken).ConfigureAwait(false);
        if (slip.ReadAt is null && await access.IsOwnAsync(slip.EmploymentId, cancellationToken).ConfigureAwait(false))
        {
            slip.ReadAt = now;
            EmploymentApplier.Bump(slip, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == slip.PayPeriodId, cancellationToken).ConfigureAwait(false);
        var name = string.Create(CultureInfo.InvariantCulture, $"payslip-{result!.TaxYear}-{period.PeriodNo:00}{(protectedCopy ? "-protected" : string.Empty)}.pdf");
        return new PeopleResult(PeopleOutcome.Done, Body: new PayslipFile(name, bytes, protectedCopy));
    }

    // ================================================================== resend

    public async Task<PeopleResult> ResendAsync(Guid payslipId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.Resend, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (slip, result, refusal) = await OpenAsync(payslipId, true, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (!await scope.AllowsActionAsync(result!, PayResultAccess.Scope, PayslipPermissions.Resend, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound; // the right to send for this company, not only to read here (S1.84c, R-2600)
        }

        if (slip!.Status != "generated")
        {
            return PeopleResult.Conflict(PayslipErrors.Superseded);
        }

        var now = clock.UtcNow;
        var user = actor.UserId;
        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == slip.EmploymentId, cancellationToken).ConfigureAwait(false);
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == slip.PayPeriodId, cancellationToken).ConfigureAwait(false);
        var attempt = (await db.Set<PayslipDelivery>().AsNoTracking().Where(d => d.PayslipId == slip.Id).MaxAsync(d => (int?)d.Attempt, cancellationToken).ConfigureAwait(false) ?? 0) + 1;
        var delivery = notifier.Queue(slip, employment, period, attempt, user, now, user);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { payslipId = slip.Id, attempt, status = delivery.Status, reason = delivery.Reason });
    }

    // ================================================================== the employee's own slip password

    public async Task<PeopleResult> PasswordStatusAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.OwnRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await access.OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var employment = await db.Set<Employment>().AsNoTracking().Where(e => own.Contains(e.Id)).OrderByDescending(e => e.IsPrimary).ThenBy(e => e.EmployeeNo).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            // A user with no employment has no payslips and no slip password: the screen says so (not an error of the request).
            return new PeopleResult(PeopleOutcome.Done, Body: new { hasEmployment = false, rule = PayslipPasswordRules.UserSet, isSet = false, setAt = (DateTimeOffset?)null, minLength = 8, maxLength = PayslipRules.MaxPasswordLength, protectorAvailable = protector.IsAvailable });
        }

        var rule = await passwords.RuleAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var row = await db.Set<PayslipPassword>().AsNoTracking().FirstOrDefaultAsync(p => p.EmploymentId == employment.Id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            hasEmployment = true, rule, isSet = row is not null, setAt = row?.SetAt, minLength = await passwords.MinLengthAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false), maxLength = PayslipRules.MaxPasswordLength,
            protectorAvailable = protector.IsAvailable,
        });
    }

    public async Task<PeopleResult> SetPasswordAsync(PayslipPasswordRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PayslipPermissions.OwnRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await access.OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => own.Contains(e.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (employments.Count == 0)
        {
            return new PeopleResult(PeopleOutcome.NotFound, PayslipErrors.NoEmployment);
        }

        foreach (var e in employments)
        {
            if (await passwords.RuleAsync(e.CompanyId, cancellationToken).ConfigureAwait(false) != PayslipPasswordRules.UserSet)
            {
                return PeopleResult.Conflict(PayslipErrors.PasswordRuleNotUserSet);
            }
        }

        var minLength = await passwords.MinLengthAsync(employments[0].CompanyId, cancellationToken).ConfigureAwait(false);
        if (PayslipRules.CheckChosen(request.Password, minLength) is { } problem)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["password"] = [problem] });
        }

        var now = clock.UtcNow;
        foreach (var e in employments)
        {
            await passwords.SetAsync(e.Id, request.Password, now, actor.UserId, cancellationToken).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { isSet = true, setAt = now });
    }
}
