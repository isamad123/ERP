using System.Data.Common;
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
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Tax;

/// <summary>
/// The correction of a table version as asked for (sealed while it waits): the version with the row version the person saw, its new rows from the same first day, or no rows: the version is taken away and
/// the one before goes on.
/// </summary>
internal sealed record TableCorrectionPlan(Guid TableId, int RowVersion, Dictionary<string, string>? Description, IReadOnlyList<TaxTableRowInput>? Rows);

/// <summary>
/// The correction of the newest version of a statutory table from its first day (gap part G7, R-3764; FR-HRM-PAY-17, FR-XM-05, R-409, R-475). It is allowed only while no run that calculated anything reaches
/// that day and no approved company fund year was worked out with it (database function <c>hrm.statutory_table_correction_refusal</c>, asked here and again by the trigger): then no result, payslip, certificate or fund rests on the version. The version keeps its code,
/// kind, scope, source, start and id, so a content pack still knows it and treats the new values as the customer's own. No value is judged (AS-4).
/// </summary>
internal static class TableCorrections
{
    public const string NewerVersion = "errors.hrm.tax.table_correct_newer_version";
    public const string FinalRun = "errors.hrm.tax.table_correct_final_run";
    public const string OpenRun = "errors.hrm.tax.table_correct_open_run";
    public const string CompanyFund = "errors.hrm.tax.table_correct_company_fund";
    public const string OfPack = "errors.hrm.tax.table_correct_of_pack";
    public const string Changed = "errors.hrm.tax.table_correct_changed";

    /// <summary>Why the version cannot be corrected now (a word of the database function), or null.</summary>
    public static async Task<string?> RefusalAsync(HrmDbContext db, Guid table, CancellationToken ct) =>
        (await db.Database.SqlQuery<string?>($"select hrm.statutory_table_correction_refusal({table}) as \"Value\"").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault();

    public static string Key(string word) => word switch { "newer_version" => NewerVersion, "final_run" => FinalRun, "company_fund" => CompanyFund, _ => OpenRun };

    /// <summary>The refusal the plan meets now, or null; the version when it is found.</summary>
    public static async Task<(StatutoryTable? Table, string? Problem)> CheckAsync(HrmDbContext db, TableCorrectionPlan plan, CancellationToken ct)
    {
        var table = await db.Set<StatutoryTable>().FirstOrDefaultAsync(t => t.Id == plan.TableId, ct).ConfigureAwait(false);
        if (table is null)
        {
            return (null, "errors.data.not_found");
        }

        if (table.RowVersion != plan.RowVersion)
        {
            return (table, Changed);
        }

        if (plan.Rows is null && table.Source == "pack")
        {
            return (table, OfPack);
        }

        return (table, await RefusalAsync(db, table.Id, ct).ConfigureAwait(false) is { } word ? Key(word) : null);
    }

    /// <summary>
    /// Applies the plan on the context's open transaction. The runs the version could still reach are held first: a calculation that began meanwhile is waited for and then seen by the check. Without the key: what a run writes only names it, and a lock of the key would wait for
    /// that while the run waits for the table (R-3821).
    /// </summary>
    public static async Task<(StatutoryTable? Table, string? Problem)> ApplyAsync(HrmDbContext db, TableCorrectionPlan plan, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            select 1 from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id join hrm.statutory_tables t on t.id = {plan.TableId}
            where r.status not in ('cancelled', 'closed') and (t.company_id is null or r.company_id = t.company_id) and p.end_date >= t.valid_from order by r.id for no key update of r
            """, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.statutory_tables where id = {plan.TableId} for update", ct).ConfigureAwait(false);
        var (table, problem) = await CheckAsync(db, plan, ct).ConfigureAwait(false);
        if (problem is not null)
        {
            return (table, problem);
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"select set_config('erp.statutory_correction', {plan.TableId.ToString("D")}, true)", ct).ConfigureAwait(false);
        db.RemoveRange(await db.Set<StatutoryTableRow>().Where(r => r.TableId == plan.TableId).ToListAsync(ct).ConfigureAwait(false));
        await db.SaveChangesAsync(ct).ConfigureAwait(false); // the old rows first: a row's number is used once
        if (plan.Rows is null)
        {
            db.Remove(table!);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // The version before ended where this one began; it goes on.
            foreach (var before in await db.Set<StatutoryTable>().Where(t => t.Code == table!.Code && t.CompanyId == table.CompanyId && t.ValidTo == table.ValidFrom).ToListAsync(ct).ConfigureAwait(false))
            {
                before.ValidTo = table!.ValidTo;
                EmploymentApplier.Bump(before, now, actor);
            }
        }
        else
        {
            TaxTableWriter.AddRows(db, plan.TableId, plan.Rows, now, actor);
            if (plan.Description is { } description)
            {
                table!.DescriptionI18n = JsonSerializer.SerializeToDocument(description);
            }

            EmploymentApplier.Bump(table!, now, actor);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("select set_config('erp.statutory_correction', '', true)", ct).ConfigureAwait(false);
        return (table, null);
    }
}

internal sealed partial class TaxPreviewService
{
    public async Task<PeopleResult> CorrectTableAsync(Guid tableId, TaxTableCorrectionInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxPermissions.TablesCreate, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var table = await db.Set<StatutoryTable>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == tableId, ct).ConfigureAwait(false);
        if (table is null || !await scope.AllowsActionAsync(table, StatutoryTableAccess.Scope, TaxPermissions.TablesCreate, Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (table.CompanyId is null && !await caller.CoversCompanyAsync(TaxPermissions.TablesCreate, null, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(TenantWide);
        }

        var takeAway = input.TakeAway == true;
        var errors = takeAway
            ? new Dictionary<string, string[]>(StringComparer.Ordinal)
            : TaxTableWriter.Check(table.Code, table.Kind, table.ValidFrom, input.Description, input.Rows);
        var reason = input.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > OffCycleReasonRequest.MaxReason)
        {
            errors["reason"] = [string.IsNullOrEmpty(reason) ? TaxDeclarationRules.Required : "errors.hrm.field.too_long"];
        }

        if (input.RowVersion is null)
        {
            errors["rowVersion"] = [TaxDeclarationRules.Required];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var plan = new TableCorrectionPlan(tableId, input.RowVersion!.Value, takeAway ? null : input.Description!.ToDictionary(p => p.Key, p => p.Value.Trim(), StringComparer.Ordinal),
            takeAway ? null : [.. input.Rows!.OrderBy(r => r.Seq)]);
        if ((await TableCorrections.CheckAsync(db, plan, ct).ConfigureAwait(false)).Problem is { } problem)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(problem);
        }

        // R-3198: values of the version the person was not shown are not replaced by them, nor taken away.
        if (await TaxTableWriter.ReplacesUnseenAsync(db, tableId, plan.Rows, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(FieldShaping.NotEditable);
        }

        if ((await held.PendingAsync(TaxNames.TableCorrectionKind, tableId, ct).ConfigureAwait(false)).Count > 0)
        {
            return PeopleResult.Conflict("errors.hrm.tax.table_correct_waiting");
        }

        // Always a second person, whatever hrm.pay.change_approval says: this changes what was in force already (FR-XM-32).
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var payload = PayHeldChanges.Seal(await keys.GetAsync(ct).ConfigureAwait(false), plan);
        var requestId = await held.SubmitAsync(new HeldChangeRequest(TaxNames.TableCorrectionKind, StatutoryTableAccess.Fields.Resource, tableId, payload, reason), tx.GetDbTransaction(), ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId });
    }
}

/// <summary>
/// The second person's decision on the correction of a table version (kind <c>hrm.statutory_table.correct</c>; the rights of <see cref="TaxTableVersionHandler"/>). Everything is asked again; the applied
/// correction is a security event of kind <c>override</c> for the exception report (FR-XM-32).
/// </summary>
internal sealed class TaxTableCorrectionHandler(IServiceProvider services, IDataScopeFilter scope, ICallerAccess caller, IClock clock, ICurrentActor actor, IFieldEncryptorProvider keys, IAuditEvents audit) : IHeldChangeHandler
{
    public string Kind => TaxNames.TableCorrectionKind;

    public string ApprovePermission => PayPermissions.ChangeApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan
            || await db.Set<StatutoryTable>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == plan.TableId, cancellationToken).ConfigureAwait(false) is not { } table)
        {
            return false;
        }

        return table.CompanyId is null
            ? await caller.CoversCompanyAsync(ApprovePermission, null, cancellationToken).ConfigureAwait(false)
            : await scope.AllowsActionAsync(table, StatutoryTableAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, ct).ConfigureAwait(false) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        StatutoryTable? table;
        string? problem;
        try
        {
            (table, problem) = apply ? await TableCorrections.ApplyAsync(db, plan, now, actor.UserId, ct).ConfigureAwait(false) : await TableCorrections.CheckAsync(db, plan, ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { ConstraintName: "ck_statutory_table_fixed" })
        {
            return new HeldChangeProblem(TableCorrections.FinalRun);
        }

        if (problem is not null)
        {
            return new HeldChangeProblem(problem);
        }

        if (table!.CompanyId is null && !await caller.CoversCompanyAsync(ApprovePermission, null, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(TaxPreviewService.TenantWide, Forbidden: true);
        }

        if (apply)
        {
            await audit.RecordAsync("hrm.statutory_table.corrected", "hrm.statutory_table", plan.TableId, new
            {
                kind = "override",
                permission = ApprovePermission,
                table = table.Code,
                valid_from = table.ValidFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                company_id = table.CompanyId,
                taken_away = plan.Rows is null,
                reason = change.Reason?.Trim(),
                requested_by = change.RequestedBy,
                approved_by = actor.UserId,
                request_id = change.RequestId,
            }, transaction, ct).ConfigureAwait(false);
        }

        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan
            || await db.Set<StatutoryTable>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == plan.TableId, cancellationToken).ConfigureAwait(false) is not { } table)
        {
            return new HeldChangeDescription(null, []);
        }

        var subject = new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = $"{table.Code} ({table.Kind})", ["ur"] = $"{table.Code} ({table.Kind})" };
        var details = new List<HeldChangeDetail>
        {
            new("hrm.tax.change.detail.what", "key", Text: plan.Rows is null ? "hrm.tax.change.detail.take_away" : "hrm.tax.change.detail.correct"),
            new("hrm.tax.change.detail.valid_from", "date", Date: table.ValidFrom),
        };
        if (plan.Rows is not null)
        {
            details.Add(new HeldChangeDetail("hrm.tax.change.detail.rows", "list", Items: [.. plan.Rows.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Seq}: [{r.LowerBound}, {r.UpperBound}) {r.FixedAmount} {r.Rate} {r.Key}"))]));
        }

        return new HeldChangeDescription(subject, details);
    }

    private async Task<TableCorrectionPlan?> ReadAsync(HeldChange change, CancellationToken ct) =>
        change.Kind == Kind ? PayHeldChanges.Open<TableCorrectionPlan>(await keys.GetAsync(ct).ConfigureAwait(false), change.Payload) : null;
}
