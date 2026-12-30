using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Tax;

/// <summary>A new statutory table version as planned (and, while held, sealed): who asked for it and what it holds.</summary>
internal sealed record TaxTablePlan(string Code, string Kind, Guid? CompanyId, DateOnly ValidFrom, Dictionary<string, string> Description, string Source, string? PackVersion, IReadOnlyList<TaxTableRowInput> Rows);

/// <summary>
/// Writes a statutory table version whole (slice S1.36b; R-405): the header and its rows in one transaction (a version dated on or before tomorrow is fixed at once
/// and takes rows only with itself, S1.36a), the version of the same code and scope in force at its start ended there (never one a run used after that date: the
/// database refuses it), and no version of the same code and scope starting on or after it. Shared by the customer's override and the pack handler. Shapes only:
/// no value is judged (AS-4).
/// </summary>
internal static partial class TaxTableWriter
{
    public const string Overlap = "errors.hrm.tax.table_overlap";
    public const string Fixed = "errors.hrm.tax.table_fixed";

    private const string EmptyObject = "{}";

    public static readonly string[] Kinds = ["slab", "rate", "ceiling", "lookup"];

    [GeneratedRegex("^[a-z0-9][a-z0-9_.-]{0,59}$", RegexOptions.CultureInvariant)]
    public static partial Regex CodeShape();

    /// <summary>The refusals of a plan's shape, by field (empty when valid).</summary>
    public static Dictionary<string, string[]> Check(string? code, string? kind, DateOnly? validFrom, IReadOnlyDictionary<string, string>? description, IReadOnlyList<TaxTableRowInput>? rows)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(code) || !CodeShape().IsMatch(code))
        {
            errors["code"] = [string.IsNullOrWhiteSpace(code) ? TaxDeclarationRules.Required : "errors.hrm.tax.table_code_invalid"];
        }

        if (kind is null || !Kinds.Contains(kind, StringComparer.Ordinal))
        {
            errors["kind"] = ["errors.hrm.tax.table_kind_invalid"];
        }

        if (validFrom is null)
        {
            errors["validFrom"] = [TaxDeclarationRules.Required];
        }

        if (description is null || !description.TryGetValue("en", out var en) || string.IsNullOrWhiteSpace(en) || description.Any(p => p.Key is not ("en" or "ur") || p.Value.Length > 200))
        {
            errors["description"] = ["errors.hrm.tax.table_description_invalid"];
        }

        if (rows is not { Count: > 0 } || rows.Count > 200)
        {
            errors["rows"] = ["errors.hrm.tax.table_rows_invalid"];
            return errors;
        }

        for (var n = 0; n < rows.Count; n++)
        {
            var r = rows[n];
            if (r.Seq is not { } seq || seq < 1 || rows.Count(x => x.Seq == seq) > 1)
            {
                errors[$"rows[{n}].seq"] = ["errors.hrm.tax.table_row_invalid"];
            }

            if (r.LowerBound is { } lo && r.UpperBound is { } up && lo >= up)
            {
                errors[$"rows[{n}].upperBound"] = ["errors.hrm.tax.table_row_invalid"];
            }

            if (r.FixedAmount is null && r.Rate is null)
            {
                errors[$"rows[{n}].rate"] = ["errors.hrm.tax.table_row_invalid"];
            }

            if (r.CurrencyCode is { } c && (c.Length != 3 || !c.All(char.IsAsciiLetterUpper)))
            {
                errors[$"rows[{n}].currencyCode"] = ["errors.hrm.tax.table_row_invalid"];
            }

            if (r.Key is { Length: > 40 })
            {
                errors[$"rows[{n}].key"] = ["errors.hrm.tax.table_row_invalid"];
            }

            foreach (var (field, value, places) in new[] { ("lowerBound", r.LowerBound, TaxDeclarationRules.AmountPlaces), ("upperBound", r.UpperBound, TaxDeclarationRules.AmountPlaces), ("fixedAmount", r.FixedAmount, TaxDeclarationRules.AmountPlaces), ("rate", r.Rate, TaxDeclarationRules.RatePlaces) })
            {
                if (!TaxDeclarationRules.Fits(value, places))
                {
                    errors[$"rows[{n}].{field}"] = ["errors.hrm.tax.table_row_invalid"];
                }
            }
        }

        return errors;
    }


    /// <summary>The refusal writing the plan would give now (a version of the same code and scope starting on or after it), or null.</summary>
    public static async Task<string?> ConflictAsync(HrmDbContext db, TaxTablePlan plan, CancellationToken ct) =>
        await db.Set<StatutoryTable>().AsNoTracking().AnyAsync(t => t.Code == plan.Code && t.CompanyId == plan.CompanyId && t.ValidFrom >= plan.ValidFrom, ct).ConfigureAwait(false)
            ? Overlap
            : null;

    /// <summary>
    /// Whether the new version changes a value of the version before it that the person was not shown (R-3198): the lines are compared in their order, in the closed columns.
    /// </summary>
    public static async Task<bool> ChangesUnseenAsync(HrmDbContext db, TaxTablePlan plan, CancellationToken ct) =>
        await db.Set<StatutoryTable>().AsNoTracking().Where(t => t.Code == plan.Code && t.CompanyId == plan.CompanyId && t.ValidFrom < plan.ValidFrom).OrderByDescending(t => t.ValidFrom)
            .Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } before
        && await ReplacesUnseenAsync(db, before, plan.Rows, ct).ConfigureAwait(false);

    /// <summary>Whether <paramref name="replacement"/> (null: none at all) changes a value of a version the person was not shown (R-3198; G7 also asks it of the version being corrected).</summary>
    public static async Task<bool> ReplacesUnseenAsync(HrmDbContext db, Guid version, IReadOnlyList<TaxTableRowInput>? replacement, CancellationToken ct)
    {
        var unseen = await db.UnseenAsync("hrm.statutory_table_rows", ct).ConfigureAwait(false);
        if (unseen.Count == 0)
        {
            return false;
        }

        var rows = await db.Set<StatutoryTableRow>().AsNoTracking().Where(r => r.TableId == version).OrderBy(r => r.Seq).ToListAsync(ct).ConfigureAwait(false);
        object?[] Closed(decimal? lower, decimal? upper, decimal? fixedAmount, decimal? rate, string? currency, string? key) =>
            [.. new (string Column, object? Value)[] { ("lower_bound", lower), ("upper_bound", upper), ("fixed_amount", fixedAmount), ("rate", rate), ("currency_code", currency), ("key", key) }.Where(c => unseen.Contains(c.Column)).Select(c => c.Value)];
        return replacement is null || rows.Count != replacement.Count || !rows.Zip(replacement.OrderBy(r => r.Seq)).All(p =>
            Closed(p.First.LowerBound, p.First.UpperBound, p.First.FixedAmount, p.First.Rate, p.First.CurrencyCode, p.First.Key).SequenceEqual(Closed(p.Second.LowerBound, p.Second.UpperBound, p.Second.FixedAmount, p.Second.Rate, p.Second.CurrencyCode, p.Second.Key)));
    }

    /// <summary>Writes the version on the context's open transaction and answers its id; the database's refusals come back as <see cref="PostgresException"/>.</summary>
    /// <summary>
    /// Ends the version in force at the new one's start and adds the new version with its rows, through the context so every change is in the change log
    /// (review S1.36b finding 4). The database still refuses a fixed version (<c>ck_statutory_table_fixed</c>) and an overlap.
    /// </summary>
    public static async Task<Guid> WriteAsync(HrmDbContext db, TaxTablePlan plan, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var ending = await db.Set<StatutoryTable>()
            .Where(t => t.Code == plan.Code && t.CompanyId == plan.CompanyId && t.ValidFrom < plan.ValidFrom && (t.ValidTo == null || t.ValidTo > plan.ValidFrom))
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var e in ending)
        {
            e.ValidTo = plan.ValidFrom;
            EmploymentApplier.Bump(e, now, actor);
        }

        if (ending.Count > 0)
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false); // the earlier version ends first, so the new one never overlaps it
        }

        var id = Guid.CreateVersion7(now);
        db.Add(new StatutoryTable
        {
            Id = id, Code = plan.Code, CompanyId = plan.CompanyId, Source = plan.Source, Kind = plan.Kind, DescriptionI18n = JsonSerializer.SerializeToDocument(plan.Description),
            PackVersion = plan.PackVersion, ValidFrom = plan.ValidFrom, CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor,
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        AddRows(db, id, plan.Rows, now, actor);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return id;
    }

    /// <summary>Adds the rows of a version to the context; the caller saves.</summary>
    public static void AddRows(HrmDbContext db, Guid id, IReadOnlyList<TaxTableRowInput> rows, DateTimeOffset now, Guid actor)
    {
        foreach (var r in rows)
        {
            db.Add(new StatutoryTableRow
            {
                Id = Guid.CreateVersion7(now), TableId = id, Seq = r.Seq!.Value, LowerBound = r.LowerBound, UpperBound = r.UpperBound, FixedAmount = r.FixedAmount,
                CurrencyCode = r.CurrencyCode, Rate = r.Rate, Key = r.Key, Attributes = JsonDocument.Parse(EmptyObject), CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor,
            });
        }
    }
}

internal sealed partial class TaxPreviewService
{
    public async Task<PeopleResult> TablesAsync(string? code, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxPermissions.TablesRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<StatutoryTable>().AsNoTracking(), StatutoryTableAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(code))
        {
            q = q.Where(t => t.Code == code);
        }

        var heads = await q.OrderBy(t => t.Code).ThenBy(t => t.CompanyId).ThenBy(t => t.ValidFrom).Take(500).ToListAsync(ct).ConfigureAwait(false);
        var ids = heads.Select(h => h.Id).ToList();
        var rows = await db.Set<StatutoryTableRow>().AsNoTracking().Where(r => ids.Contains(r.TableId)).OrderBy(r => r.Seq).ToListAsync(ct).ConfigureAwait(false);
        var fixedReasons = new Dictionary<Guid, string?>();
        var refusals = new Dictionary<Guid, string?>();
        foreach (var id in ids)
        {
            refusals[id] = await TableCorrections.RefusalAsync(db, id, ct).ConfigureAwait(false);
            fixedReasons[id] = await db.Database.SqlQuery<string?>($"select hrm.statutory_table_fixed_reason({id}) as \"Value\"").FirstOrDefaultAsync(ct).ConfigureAwait(false);
        }

        static string? N(decimal? v) => v?.ToString(CultureInfo.InvariantCulture);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = heads.Select(h => new
            {
                id = h.Id,
                code = h.Code,
                kind = h.Kind,
                companyId = h.CompanyId,
                source = h.Source,
                packVersion = h.PackVersion,
                validFrom = h.ValidFrom,
                validTo = h.ValidTo,
                description = h.DescriptionI18n.RootElement.Clone(),
                fixedReason = fixedReasons[h.Id],
                correctable = refusals[h.Id] is null, // G7 (R-3764): the newest version, while no run that calculated anything reaches its first day
                rowVersion = h.RowVersion,
                rows = rows.Where(r => r.TableId == h.Id).Select(r => new
                {
                    seq = r.Seq, lowerBound = N(r.LowerBound), upperBound = N(r.UpperBound), fixedAmount = N(r.FixedAmount), rate = N(r.Rate), key = r.Key, currencyCode = r.CurrencyCode,
                }).ToList(),
            }).ToList(),
        });
    }

    public async Task<PeopleResult> AddTableAsync(TaxTableInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxPermissions.TablesCreate, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = TaxTableWriter.Check(input.Code, input.Kind, input.ValidFrom, input.Description, input.Rows);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        // A company's own version needs the company in the scope of the create grant; a tenant-wide one needs a grant for all companies (company scope of every
        // company is not enough to decide it; review S1.36b finding 6).
        if (input.CompanyId is { } company)
        {
            if (!await scope.AllowsAsync(new StatutoryTable { CompanyId = company }, StatutoryTableAccess.Scope, "create", Source, ct).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }
        }
        else if (!await caller.CoversCompanyAsync(TaxPermissions.TablesCreate, null, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(TenantWide);
        }

        var plan = new TaxTablePlan(input.Code!, input.Kind!, input.CompanyId, input.ValidFrom!.Value, input.Description!.ToDictionary(p => p.Key, p => p.Value.Trim(), StringComparer.Ordinal), "tenant", null,
            [.. input.Rows!.OrderBy(r => r.Seq)]);
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult result = PeopleResult.NotFound;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                if (await TaxTableWriter.ConflictAsync(db, plan, ct).ConfigureAwait(false) is { } conflict)
                {
                    result = PeopleResult.Conflict(conflict);
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    return;
                }

                if (await TaxTableWriter.ChangesUnseenAsync(db, plan, ct).ConfigureAwait(false))
                {
                    result = PeopleResult.Forbidden(FieldShaping.NotEditable);
                    return;
                }

                var approval = await settingsReader.GetAsync(HrmSettingKeys.HrmPayChangeApproval, plan.CompanyId, ct).ConfigureAwait(false);
                if (approval.Value.ValueKind != JsonValueKind.False)
                {
                    var payload = PayHeldChanges.Seal(await keys.GetAsync(ct).ConfigureAwait(false), plan);
                    var requestId = await held.SubmitAsync(new HeldChangeRequest(TaxNames.TableVersionKind, StatutoryTableAccess.Fields.Resource, plan.CompanyId ?? Guid.Empty, payload, null), tx.GetDbTransaction(), ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    result = new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId });
                    return;
                }

                var id = await TaxTableWriter.WriteAsync(db, plan, clock.UtcNow, actor.UserId, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Created, Body: new { id, status = "applied" });
            }).ConfigureAwait(false);
            return result;
        }
        catch (PostgresException pg) when (pg.SqlState is "23514" or "23P01" or "23505")
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName == "ck_statutory_table_fixed" ? TaxTableWriter.Fixed : TaxTableWriter.Overlap);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }
}

/// <summary>
/// Applies a held statutory table version when a second person approves it (FR-XM-32: the kernel refuses the requester): <c>hrm.pay.change.approve</c>, the company in scope
/// for a company's version; refused when a version of the same code and scope now starts on or after it, or when the database refuses it (a run used the period).
/// </summary>
internal sealed class TaxTableVersionHandler(IServiceProvider services, IDataScopeFilter scope, ICallerAccess caller, IClock clock, ICurrentActor actor, IFieldEncryptorProvider keys) : IHeldChangeHandler
{
    public string Kind => TaxNames.TableVersionKind;

    public string ApprovePermission => PayPermissions.ChangeApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan)
        {
            return false;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        // A tenant-wide version is decided only by an approver whose grant covers all companies (review S1.36b finding 6).
        return plan.CompanyId is null
            ? await caller.CoversCompanyAsync(PayPermissions.ChangeApprove, null, cancellationToken).ConfigureAwait(false)
            : await scope.AllowsActionAsync(new StatutoryTable { CompanyId = plan.CompanyId }, StatutoryTableAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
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

        if (plan.CompanyId is null && !await caller.CoversCompanyAsync(PayPermissions.ChangeApprove, null, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(TaxPreviewService.TenantWide, Forbidden: true);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        if (await TaxTableWriter.ConflictAsync(db, plan, ct).ConfigureAwait(false) is { } conflict)
        {
            return new HeldChangeProblem(conflict);
        }

        if (apply)
        {
            await TaxTableWriter.WriteAsync(db, plan, clock.UtcNow, actor.UserId, ct).ConfigureAwait(false);
        }

        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        var subject = new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = $"{plan.Code} ({plan.Kind})", ["ur"] = $"{plan.Code} ({plan.Kind})" };
        return new HeldChangeDescription(subject,
        [
            new HeldChangeDetail("hrm.tax.change.detail.valid_from", "date", Date: plan.ValidFrom),
            new HeldChangeDetail("hrm.tax.change.detail.rows", "list", Items: [.. plan.Rows.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Seq}: [{r.LowerBound}, {r.UpperBound}) {r.FixedAmount} {r.Rate} {r.Key}"))]),
        ]);
    }

    private async Task<TaxTablePlan?> ReadAsync(HeldChange change, CancellationToken ct) =>
        change.Kind == Kind ? PayHeldChanges.Open<TaxTablePlan>(await keys.GetAsync(ct).ConfigureAwait(false), change.Payload) : null;
}
