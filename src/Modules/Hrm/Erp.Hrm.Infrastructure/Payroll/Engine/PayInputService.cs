using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Engine;

/// <summary>
/// One-time payroll inputs (slice S1.35a Build item 1, ruling Q5; FR-HRM-PAY-07, -08): the validated bulk insert of <c>hrm.pay_inputs</c> (all rows or
/// none) and the cancellation of an input no run has used. An input names an employment, one of its pay periods (of the pay group the employment is
/// in during it), a component that takes one-time amounts (or whose method is manual; never a statutory one) and an amount or units paid at the
/// component's rate, in the pay group's currency. Amounts are salary-class data: entering one needs edit access to the class (GHR-06). Nobody enters
/// inputs to their own pay (FR-XM-32). While <c>hrm.pay.change_approval</c> is on every entry waits for a payroll manager other than the person who entered it, amounts and units alike,
/// typed or from a file (R-3415): the row is written only when that person approves, by the same checks (<see cref="PayInputsHandler"/>). So does the cancellation of an input in force by somebody who
/// may not approve pay (<see cref="PayInputCancelHandler"/>); the person who asked takes a waiting request back themselves. A period whose run is locked takes no new input (corrections go to a later period, FR-XM-05).
/// </summary>
internal sealed class PayInputService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    IFormulaValidator formulas,
    IServiceProvider services) : IPayInputService
{
    public const int MaxItems = 1000;
    public const string TooMany = "errors.hrm.pay.input.too_many";

    /// <summary>A second person reads every amount before approving, so an entry that waits stays readable.</summary>
    public const int MaxHeld = 100;
    public const string TooManyHeld = "errors.hrm.pay.input.too_many_held";
    public const string CancelWaiting = "errors.hrm.pay.input.cancel_waiting";
    public const string AmountOrUnits = "errors.hrm.pay.input.amount_or_units";
    public const string AmountAndUnits = "errors.hrm.pay.input.amount_and_units";
    public const string TooLarge = "errors.hrm.pay.input.too_large";
    public const string Negative = "errors.hrm.pay.input.negative";
    public const string SourceTypeInvalid = "errors.hrm.pay.input.source_type";
    public const string NotInGroup = "errors.hrm.pay.input.not_in_group";
    public const string PeriodClosed = "errors.hrm.pay.input.period_closed";
    public const string PeriodGone = "errors.hrm.pay.input.period_gone";
    public const string RunLocked = "errors.hrm.pay.input.run_locked";
    public const string ComponentNotAllowed = "errors.hrm.pay.input.component_not_allowed";
    public const string Statutory = "errors.hrm.pay.input.statutory";
    public const string OwnPay = "errors.hrm.pay.input.own_pay";
    public const string Duplicate = "errors.hrm.pay.input.duplicate";
    public const string Consumed = "errors.hrm.pay.input.consumed";
    public const string Cancelled = "errors.hrm.pay.input.cancelled";
    public const string OfBenefitClaim = "errors.hrm.pay.input.of_benefit_claim";

    /// <summary>The source types a person may enter (the import centre writes <c>import</c>; providers of later slices use their own sources).</summary>
    public static readonly string[] EnteredSources = ["manual", "bonus"];

    /// <summary>What <c>numeric(19,4)</c> holds: fifteen digits before the decimal sign.</summary>
    private const decimal Limit = 1_000_000_000_000_000m;

    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    /// <summary>The request the rows of a file are collected in, for each batch and period: a file is looked through like a page, not row by row.</summary>
    private readonly Dictionary<(Guid Batch, Guid Period), (Guid Request, List<PayInputLine> Lines)> _file = [];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> AddAsync(PayInputsRequest request, Guid? importBatchId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PayRunPermissions.InputsCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.Items is not { Count: > 0 } items)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["items"] = [PersonService.Required] });
        }

        if (items.Count > MaxItems)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["items"] = [TooMany] });
        }

        var (rows, errors) = await BuildAsync(items, importBatchId, actor.UserId, PayRunPermissions.InputsCreate, cancellationToken).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (await WaitsAsync(rows, cancellationToken).ConfigureAwait(false))
        {
            return importBatchId is { } batch ? await HoldFileAsync(items, batch, cancellationToken).ConfigureAwait(false) : await HoldAsync(items, cancellationToken).ConfigureAwait(false);
        }

        return await SaveAsync(rows, cancellationToken).ConfigureAwait(false) is { } refusal
            ? refusal
            : new PeopleResult(PeopleOutcome.Created, Body: new { items = rows.Select(r => new { id = r.Id, r.EmploymentId, r.PayPeriodId, r.ComponentId, r.Status }).ToList() });
    }

    /// <summary>The refusal of a row another entry already stands for, or null once every row is saved.</summary>
    internal async Task<PeopleResult?> SaveAsync(IReadOnlyList<PayInput> rows, CancellationToken cancellationToken)
    {
        try
        {
            db.AddRange(rows);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(Duplicate);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation, ConstraintName: var name } && name?.Contains("pay_period", StringComparison.Ordinal) == true)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PeriodGone); // the pay year was taken away between the look and the save (R-3821)
        }
    }

    /// <summary>Whether entries wait in a company of the rows (R-3415): whoever enters them, since nobody approves what they entered themselves (FR-XM-32).</summary>
    private async Task<bool> WaitsAsync(IReadOnlyList<PayInput> rows, CancellationToken ct)
    {
        foreach (var company in rows.Select(r => r.CompanyId).Distinct())
        {
            if (await ApprovalOnAsync(company, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> ApprovalOnAsync(Guid companyId, CancellationToken ct) =>
        (await services.GetRequiredService<ISettings>().GetAsync(HrmSettingKeys.HrmPayChangeApproval, (Guid?)companyId, ct).ConfigureAwait(false)).Value.ValueKind != System.Text.Json.JsonValueKind.False;

    /// <summary>Keeps the entry, sealed, for a second person: one request for each pay period, so the page of the period can say that something waits.</summary>
    private async Task<PeopleResult> HoldAsync(IReadOnlyList<PayInputLine> items, CancellationToken ct)
    {
        if (items.Count > MaxHeld)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["items"] = [TooManyHeld] });
        }

        var held = services.GetRequiredService<IHeldChanges>();
        var enc = await services.GetRequiredService<IFieldEncryptorProvider>().GetAsync(ct).ConfigureAwait(false);
        var requests = new List<Guid>();
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        foreach (var period in items.GroupBy(i => i.PayPeriodId!.Value))
        {
            requests.Add(await held.SubmitAsync(
                new HeldChangeRequest(PayHeldChanges.InputsKind, PayInputAccess.Scope.Resource, period.Key, PayHeldChanges.Seal(enc, new HeldPayInputs([.. period])), null), tx.GetDbTransaction(), ct).ConfigureAwait(false));
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestIds = requests });
    }

    /// <summary>
    /// Keeps the rows of a file in requests of at most <see cref="MaxHeld"/> lines for each period, on the import's own transaction: a row joins the request the same transaction made, so nobody has
    /// looked at a request that still grows (<see cref="IHeldChanges.AmendAsync"/>).
    /// </summary>
    private async Task<PeopleResult> HoldFileAsync(IReadOnlyList<PayInputLine> items, Guid batch, CancellationToken ct)
    {
        var held = services.GetRequiredService<IHeldChanges>();
        var enc = await services.GetRequiredService<IFieldEncryptorProvider>().GetAsync(ct).ConfigureAwait(false);
        var tx = db.Database.CurrentTransaction?.GetDbTransaction() ?? throw new InvalidOperationException("The rows of a file are kept in the import's transaction.");
        foreach (var item in items)
        {
            var key = (batch, item.PayPeriodId!.Value);
            if (_file.TryGetValue(key, out var open) && open.Lines.Count < MaxHeld)
            {
                List<PayInputLine> grown = [.. open.Lines, item];
                if (await held.AmendAsync(open.Request, PayHeldChanges.Seal(enc, new HeldPayInputs(grown, batch)), tx, ct).ConfigureAwait(false))
                {
                    _file[key] = (open.Request, grown);
                    continue;
                }
            }

            var request = await held.SubmitAsync(
                new HeldChangeRequest(PayHeldChanges.InputsKind, PayInputAccess.Scope.Resource, key.Item2, PayHeldChanges.Seal(enc, new HeldPayInputs([item], batch)), null), tx, ct).ConfigureAwait(false);
            _file[key] = (request, [item]);
        }

        return new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending" });
    }

    public async Task<PeopleResult> TakeBackAsync(Guid requestId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayRunPermissions.InputsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // Only what the caller asked for themselves and nobody has decided, ended or not: anything else reads as not there.
        return await services.GetRequiredService<IHeldChanges>().WithdrawAsync([PayHeldChanges.InputsKind, PayHeldChanges.InputCancelKind], requestId, cancellationToken).ConfigureAwait(false)
            ? new PeopleResult(PeopleOutcome.Done, Body: new { requestId, status = "withdrawn" })
            : PeopleResult.NotFound;
    }

    public async Task<PeopleResult> WaitingAsync(Guid payPeriodId, CancellationToken cancellationToken)
    {
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == payPeriodId, cancellationToken).ConfigureAwait(false);
        if (!await permissions.HasPermissionAsync(PayRunPermissions.InputsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (period is null || !await scope.AllowsActionAsync(period, PayPeriodAccess.Scope, PayRunPermissions.InputsRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // How many wait and how many ended undecided (R-3612), never for whom or how much; the reader's own requests with their size, to take one back.
        var waiting = await PayInputsHeld.OfPeriodAsync(db, services, payPeriodId, cancellationToken).ConfigureAwait(false);
        var own = waiting.Where(w => w.RequestedBy == actor.UserId).OrderBy(w => w.RequestedAt)
            .Select(w => new { requestId = w.RequestId, kind = w.CancelsInputId is null ? "entry" : "cancellation", requestedAt = w.RequestedAt, lines = w.CancelsInputId is null ? w.Items.Count : 1, ended = w.Ended }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            requests = waiting.Count(w => !w.Ended), mine = own.Count(o => !o.ended), ended = waiting.Count(w => w.Ended), own,
            cancelling = waiting.Where(w => !w.Ended).Select(w => w.CancelsInputId).OfType<Guid>().ToList(),
        });
    }

    /// <summary>
    /// Checks every item and makes its row, for the person who enters it or, when a held entry is approved, once more for the approver: <paramref name="permission"/> is the right asked for each
    /// employee, <paramref name="maker"/> the person the rows are recorded for.
    /// </summary>
    internal async Task<(List<PayInput> Rows, Dictionary<string, string[]> Errors)> BuildAsync(IReadOnlyList<PayInputLine> items, Guid? importBatchId, Guid maker, string permission, CancellationToken cancellationToken)
    {
        var entering = permission == PayRunPermissions.InputsCreate;
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var now = clock.UtcNow;
        var user = actor.UserId;
        var rows = new List<PayInput>();
        var employmentIds = items.Where(i => i.EmploymentId is not null).Select(i => i.EmploymentId!.Value).Distinct().ToList();
        var periodIds = items.Where(i => i.PayPeriodId is not null).Select(i => i.PayPeriodId!.Value).Distinct().ToList();
        var componentIds = items.Where(i => i.ComponentId is not null).Select(i => i.ComponentId!.Value).Distinct().ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, cancellationToken).ConfigureAwait(false);
        var periods = await db.Set<PayPeriod>().AsNoTracking().Where(p => periodIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken).ConfigureAwait(false);
        var groupIds = periods.Values.Select(p => p.PayGroupId).Distinct().ToList();
        var groups = await db.Set<PayGroup>().AsNoTracking().Where(g => groupIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id, cancellationToken).ConfigureAwait(false);
        var components = await db.Set<PayComponent>().AsNoTracking().Where(c => componentIds.Contains(c.Id) && !c.IsDeleted).ToDictionaryAsync(c => c.Id, cancellationToken).ConfigureAwait(false);
        var versions = await db.Set<PayComponentVersion>().AsNoTracking().Where(v => componentIds.Contains(v.ComponentId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        // S1.39b: only the period's regular run closes it to inputs (an off-cycle run of the period does not).
        var lockedRuns = (await db.Set<PayRun>().AsNoTracking().Where(r => periodIds.Contains(r.PayPeriodId) && r.Kind == "regular" && Final.Contains(r.Status)).Select(r => r.PayPeriodId).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var own = await OwnEmployment.IdsAsync(db, user, cancellationToken).ConfigureAwait(false);
        if (maker != user)
        {
            own.UnionWith(await OwnEmployment.IdsAsync(db, maker, cancellationToken).ConfigureAwait(false));
        }

        for (var n = 0; n < items.Count; n++)
        {
            var item = items[n];
            var at = $"items[{n}]";
            void Fail(string field, string key) => errors[$"{at}.{field}"] = [key];
            if (item.EmploymentId is not { } employmentId || !employments.TryGetValue(employmentId, out var employment))
            {
                Fail("employmentId", item.EmploymentId is null ? PersonService.Required : "errors.data.not_found");
                continue;
            }

            var probe = new PayInput { CompanyId = employment.CompanyId, EmploymentId = employment.Id, CurrencyCode = string.Empty, SourceType = string.Empty, Status = "pending" };
            if (!await scope.AllowsActionAsync(probe, PayInputAccess.Scope, permission, Source, cancellationToken).ConfigureAwait(false))
            {
                Fail("employmentId", "errors.data.not_found");
                continue;
            }

            if (own.Contains(employment.Id))
            {
                Fail("employmentId", OwnPay);
                continue;
            }

            if (item.PayPeriodId is not { } periodId || !periods.TryGetValue(periodId, out var period) || period.CompanyId != employment.CompanyId)
            {
                Fail("payPeriodId", item.PayPeriodId is null ? PersonService.Required : "errors.data.not_found");
                continue;
            }

            if (period.Status == "closed")
            {
                Fail("payPeriodId", PeriodClosed);
                continue;
            }

            if (lockedRuns.Contains(period.Id))
            {
                Fail("payPeriodId", RunLocked);
                continue;
            }

            var (from, to) = (period.StartDate, period.EndDate);
            var inGroup = await db.Set<EmploymentAssignment>().AsNoTracking()
                .AnyAsync(a => a.EmploymentId == employment.Id && a.PayGroupId == period.PayGroupId && a.ValidFrom <= to && (a.ValidTo == null || a.ValidTo > from), cancellationToken).ConfigureAwait(false);
            if (!inGroup)
            {
                Fail("payPeriodId", NotInGroup);
                continue;
            }

            if (item.ComponentId is not { } componentId || !components.TryGetValue(componentId, out var component) || component.CompanyId != employment.CompanyId || !component.IsActive)
            {
                Fail("componentId", item.ComponentId is null ? PersonService.Required : "errors.data.not_found");
                continue;
            }

            var version = versions.Where(v => v.ComponentId == component.Id && v.ValidFrom <= to && (v.ValidTo == null || v.ValidTo > to)).OrderByDescending(v => v.ValidFrom).FirstOrDefault();
            if (version is null)
            {
                Fail("componentId", PayEngine.ComponentIncomplete);
                continue;
            }

            if (version.StatutoryFlags.RootElement.TryGetProperty(SnapshotVersion.StatutoryFlag, out var flag) && flag.ValueKind == System.Text.Json.JsonValueKind.True)
            {
                Fail("componentId", Statutory);
                continue;
            }

            if (!component.IsOneTimeAllowed && version.Method != "manual")
            {
                Fail("componentId", ComponentNotAllowed);
                continue;
            }

            if (item.Amount is null && item.Units is null)
            {
                Fail("amount", AmountOrUnits);
                continue;
            }

            // Payroll takes the amount and never looks at the units beside it: one of the two, so nobody expects both (review S1.86 L4).
            if (item.Amount is not null && item.Units is not null)
            {
                Fail("units", AmountAndUnits);
                continue;
            }

            if (item.Amount is >= Limit || item.Units is >= Limit)
            {
                Fail(item.Amount is >= Limit ? "amount" : "units", TooLarge);
                continue;
            }

            if (item.Amount is < 0 || item.Units is < 0)
            {
                Fail(item.Amount is < 0 ? "amount" : "units", Negative);
                continue;
            }

            var sourceType = importBatchId is null ? item.SourceType ?? "manual" : "import";
            if (importBatchId is null && !EnteredSources.Contains(sourceType, StringComparer.Ordinal))
            {
                Fail("sourceType", SourceTypeInvalid);
                continue;
            }

            if (entering && item.Amount is not null)
            {
                // An amount is salary-class data: entering it needs edit access to the class (GHR-06).
                var map = await fields.ForAsync(PayInputAccess.Fields, "create", employment.CompanyId, cancellationToken).ConfigureAwait(false);
                if (!map.CanEdit("amount"))
                {
                    Fail("amount", FieldShaping.NotEditable);
                    continue;
                }
            }

            rows.Add(new PayInput
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = employment.CompanyId,
                EmploymentId = employment.Id,
                PayPeriodId = period.Id,
                ComponentId = component.Id,
                Amount = item.Amount is { } a ? PayRounding.Internal(a) : null,
                CurrencyCode = groups[period.PayGroupId].CurrencyCode,
                Units = item.Units,
                SourceType = sourceType,
                SourceId = item.SourceId,
                ImportBatchId = importBatchId,
                Status = "pending",
                CreatedAt = now,
                CreatedBy = maker,
                UpdatedAt = now,
                UpdatedBy = user,
            });
        }

        return (rows, errors);
    }

    public async Task<PeopleResult> CancelAsync(Guid inputId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayRunPermissions.InputsCancel, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // Held for update, so a cancel and a calculation that uses the input never pass each other (review S1.35a finding 5).
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = (await db.Set<PayInput>().FromSqlInterpolated($"select * from hrm.pay_inputs where id = {inputId} for update").ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        if (row is null || !await scope.AllowsActionAsync(row, PayInputAccess.Scope, PayRunPermissions.InputsCancel, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // Nobody changes their own pay, cancelling an input included (FR-XM-32).
        if (await OwnEmployment.IsAsync(db, await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false), actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(OwnPay);
        }

        if (row.SourceType == Erp.Hrm.Contracts.Compensation.BenefitClaimEvents.PayInputSource && row.Status == "pending")
        {
            return PeopleResult.Conflict(OfBenefitClaim); // G8: the claim would stay approved and never be paid, and nobody would be told
        }

        switch (row.Status)
        {
            case "consumed":
                return PeopleResult.Conflict(Consumed, new Dictionary<string, object?> { ["runId"] = row.ConsumedByRunId });
            case "cancelled":
                return PeopleResult.Conflict(Cancelled);
        }

        // An input in force was approved, so somebody who may not approve pay does not undo it alone; whoever may, does.
        if (await ApprovalOnAsync(row.CompanyId, cancellationToken).ConfigureAwait(false)
            && !(await permissions.HasPermissionAsync(PayPermissions.ChangeApprove, cancellationToken).ConfigureAwait(false)
                && await scope.AllowsActionAsync(row, PayInputAccess.Scope, PayPermissions.ChangeApprove, Source, cancellationToken).ConfigureAwait(false)))
        {
            // One that ended undecided is asked again here (R-3612).
            if ((await PayInputsHeld.OfPeriodAsync(db, services, row.PayPeriodId, cancellationToken).ConfigureAwait(false)).Any(w => w.CancelsInputId == row.Id && !w.Ended))
            {
                return PeopleResult.Conflict(CancelWaiting);
            }

            var enc = await services.GetRequiredService<IFieldEncryptorProvider>().GetAsync(cancellationToken).ConfigureAwait(false);
            var request = await services.GetRequiredService<IHeldChanges>().SubmitAsync(
                new HeldChangeRequest(PayHeldChanges.InputCancelKind, PayInputAccess.Scope.Resource, row.PayPeriodId, PayHeldChanges.Seal(enc, new HeldPayInputCancel(row.Id)), null), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestIds = new[] { request } });
        }

        row.Status = "cancelled";
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, row.Status, row.RowVersion });
    }

    public async Task<PeopleResult> InputNamesAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayPermissions.ComponentsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items = formulas.KnownInputs.Select(n => new { name = n, formula = "$" + n, labelKey = "hrm.pay.input." + n }).ToList() });
    }
}
