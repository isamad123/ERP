using System.Globalization;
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
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

/// <summary>
/// The customer's mappings for the parallel-run tool (slice S1.62a Build item 2; FR-HRM-PAY-35): which pay component (or net pay) a legacy component code means and which employment a legacy
/// employee key means, effective-dated. The tool never guesses: a code without a mapping is reported as unmapped. A later mapping from a date ends the one in force; nothing is deleted.
/// </summary>
internal sealed class ParallelMappingService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ITabularFiles files) : IParallelMappingService
{
    public const string KindUnknown = "errors.hrm.parallel.mapping_kind_unknown";
    public const string TargetRequired = "errors.hrm.parallel.mapping_target_required";
    public const string ComponentUnknown = "errors.hrm.parallel.mapping_component_unknown";
    public const string EmploymentUnknown = "errors.hrm.parallel.mapping_employment_unknown";
    public const string NotLater = "errors.hrm.parallel.mapping_not_later";
    public const string DateInvalid = "errors.hrm.parallel.mapping_date_invalid";
    public const string ImportHasErrors = "errors.hrm.parallel.import_has_errors";
    public const string ColumnMissing = "errors.hrm.parallel.column_missing";

    private const int MostRows = 5_000;
    private static readonly string[] Columns = ["kind", "legacy_code", "target", "from"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid companyId, string? kind, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ParallelPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // The right to read comparisons (the code of this call) is what names the scope; the mapping table has no grant of its own to ask.
        var probe = new ParallelRun { CompanyId = companyId, CurrencyCode = string.Empty, Status = ParallelStatuses.Draft };
        if (!await scope.AllowsAsync(probe, ParallelRunAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var query = db.Set<ParallelRunMapping>().AsNoTracking().Where(m => m.CompanyId == companyId);
        if (kind is { Length: > 0 })
        {
            query = query.Where(m => m.Kind == kind);
        }

        var rows = await query.OrderBy(m => m.Kind).ThenBy(m => m.LegacyCode).ThenBy(m => m.ValidFrom).ToListAsync(cancellationToken).ConfigureAwait(false);
        var components = rows.Where(r => r.ComponentId is not null).Select(r => r.ComponentId!.Value).Distinct().ToList();
        var employments = rows.Where(r => r.EmploymentId is not null).Select(r => r.EmploymentId!.Value).Distinct().ToList();
        var codes = await db.Set<PayComponent>().AsNoTracking().Where(c => components.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Code, cancellationToken).ConfigureAwait(false);
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => employments.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId,
            mappings = rows.Select(r => new
            {
                id = r.Id, kind = r.Kind, legacyCode = r.LegacyCode, componentId = r.ComponentId, componentCode = r.ComponentId is { } c ? codes.GetValueOrDefault(c) : null, employmentId = r.EmploymentId,
                employeeNo = r.EmploymentId is { } e ? numbers.GetValueOrDefault(e) : null, isNet = r.IsNet, validFrom = r.ValidFrom, validTo = r.ValidTo, rowVersion = r.RowVersion,
            }),
        });
    }

    public async Task<PeopleResult> SetAsync(ParallelMappingRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(ParallelPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.CompanyId is null) { errors["companyId"] = [PersonService.Required]; }
        if (request.ValidFrom is null) { errors["validFrom"] = [PersonService.Required]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var company = request.CompanyId!.Value;
        var probe = new ParallelRun { CompanyId = company, CurrencyCode = string.Empty, Status = ParallelStatuses.Draft };
        if (!await scope.AllowsAsync(probe, ParallelRunAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var checkedRow = await CheckAsync(request, company, cancellationToken).ConfigureAwait(false);
        if (checkedRow.Errors.Count > 0)
        {
            return PeopleResult.Fields(checkedRow.Errors);
        }

        var now = clock.UtcNow;
        var row = checkedRow.Row!;
        var inForce = await db.Set<ParallelRunMapping>().Where(m => m.CompanyId == company && m.Kind == row.Kind).ToListAsync(cancellationToken).ConfigureAwait(false);
        var same = inForce.Where(m => string.Equals(ParallelMatcher.Normal(m.LegacyCode), ParallelMatcher.Normal(row.LegacyCode), StringComparison.Ordinal)).OrderBy(m => m.ValidFrom).ToList();
        if (same.Any(m => m.ValidFrom >= row.ValidFrom))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["validFrom"] = [NotLater] });
        }

        foreach (var open in same.Where(m => m.ValidTo is null || m.ValidTo > row.ValidFrom))
        {
            open.ValidTo = row.ValidFrom;
            EmploymentApplier.Bump(open, now, actor.UserId);
        }

        Fill(row, company, now);
        db.Set<ParallelRunMapping>().Add(row);
        return await SaveAsync(row, PeopleOutcome.Created, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> EndAsync(Guid id, DateOnly? validTo, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ParallelPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<ParallelRunMapping>().FirstOrDefaultAsync(m => m.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(new ParallelRun { CompanyId = row.CompanyId, CurrencyCode = string.Empty, Status = ParallelStatuses.Draft }, ParallelRunAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var end = validTo ?? DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        if (end <= row.ValidFrom || row.ValidTo is not null && row.ValidTo <= end)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["validTo"] = [DateInvalid] });
        }

        row.ValidTo = end;
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        return await SaveAsync(row, PeopleOutcome.Done, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>All or none: the rows of the file (columns kind, legacy_code, target, from), each as <see cref="SetAsync"/> would take it; a preview stores nothing.</summary>
    public async Task<PeopleResult> ImportAsync(Guid companyId, byte[] content, string fileName, bool preview, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!await permissions.HasPermissionAsync(ParallelPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var probe = new ParallelRun { CompanyId = companyId, CurrencyCode = string.Empty, Status = ParallelStatuses.Draft };
        if (!await scope.AllowsAsync(probe, ParallelRunAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var format = files.Detect(content, fileName);
        if (format is null || content.Length == 0)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = ["errors.import.unsupported_file"] });
        }

        var requests = new List<(int RowNo, ParallelMappingRequest Request)>();
        try
        {
            using var sheet = files.Open(content, format, null, null, 5 * 1024 * 1024, MostRows);
            var missing = Columns.Where(c => !sheet.Headers.Any(h => string.Equals(h, c, StringComparison.OrdinalIgnoreCase))).ToList();
            if (missing.Count > 0)
            {
                return PeopleResult.Fields(missing.ToDictionary(c => "columns." + c, _ => new[] { ColumnMissing }, StringComparer.Ordinal));
            }

            int At(string c) => sheet.Headers.ToList().FindIndex(h => string.Equals(h, c, StringComparison.OrdinalIgnoreCase));
            int kindAt = At("kind"), codeAt = At("legacy_code"), targetAt = At("target"), fromAt = At("from");
            foreach (var (rowNo, cells) in sheet.Rows())
            {
                string Cell(int at) => at < cells.Length ? cells[at]?.Trim() ?? string.Empty : string.Empty;
                var date = DateOnly.TryParseExact(Cell(fromAt), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateOnly?)null;
                requests.Add((rowNo, new ParallelMappingRequest(companyId, Cell(kindAt), Cell(codeAt), null, null, null, date, Cell(targetAt))));
            }
        }
        catch (TabularFileException ex)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = [ex.ErrorKey] });
        }

        var problems = new List<object>();
        var rows = new List<(int RowNo, ParallelRunMapping Row)>();
        foreach (var (rowNo, request) in requests)
        {
            var item = await CheckAsync(request, companyId, cancellationToken).ConfigureAwait(false);
            if (item.Errors.Count > 0 || request.ValidFrom is null)
            {
                problems.Add(new { rowNo, field = item.Errors.Keys.FirstOrDefault() ?? "from", error = item.Errors.Values.FirstOrDefault()?.FirstOrDefault() ?? PersonService.Required });
                continue;
            }

            rows.Add((rowNo, item.Row!));
        }

        var duplicate = rows.GroupBy(r => (r.Row.Kind, Code: ParallelMatcher.Normal(r.Row.LegacyCode), r.Row.ValidFrom)).Where(g => g.Count() > 1).ToList();
        problems.AddRange(duplicate.SelectMany(g => g.Skip(1)).Select(r => new { rowNo = r.RowNo, field = "legacy_code", error = NotLater }));
        var body = new Dictionary<string, object?>(StringComparer.Ordinal) { ["rows"] = requests.Count, ["errors"] = problems.Count, ["errorRows"] = problems.Take(50).ToList(), ["preview"] = preview };
        if (problems.Count > 0)
        {
            return PeopleResult.Conflict(ImportHasErrors, body);
        }

        if (preview)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: body);
        }

        var now = clock.UtcNow;
        var existing = await db.Set<ParallelRunMapping>().Where(m => m.CompanyId == companyId).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (_, row) in rows.OrderBy(r => r.Row.ValidFrom))
        {
            var same = existing.Where(m => m.Kind == row.Kind && string.Equals(ParallelMatcher.Normal(m.LegacyCode), ParallelMatcher.Normal(row.LegacyCode), StringComparison.Ordinal)).ToList();
            if (same.Any(m => m.ValidFrom >= row.ValidFrom))
            {
                return PeopleResult.Conflict(NotLater, body);
            }

            foreach (var open in same.Where(m => m.ValidTo is null || m.ValidTo > row.ValidFrom))
            {
                open.ValidTo = row.ValidFrom;
                EmploymentApplier.Bump(open, now, actor.UserId);
            }

            Fill(row, companyId, now);
            db.Set<ParallelRunMapping>().Add(row);
            existing.Add(row);
        }

        var saved = await SaveAsync(rows[^1].Row, PeopleOutcome.Done, cancellationToken).ConfigureAwait(false);
        if (saved.Outcome != PeopleOutcome.Done)
        {
            return saved;
        }

        body["created"] = rows.Count;
        return new PeopleResult(PeopleOutcome.Created, Body: body);
    }

    private sealed record Checked(ParallelRunMapping? Row, Dictionary<string, string[]> Errors);

    /// <summary>The row a request would make (not saved), or what is wrong with it. A target given as a code or number is resolved here.</summary>
    private async Task<Checked> CheckAsync(ParallelMappingRequest request, Guid company, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var kind = request.Kind?.Trim().ToLowerInvariant();
        var code = request.LegacyCode?.Trim();
        if (kind is not ("component" or "employee")) { errors["kind"] = [KindUnknown]; }
        if (string.IsNullOrEmpty(code)) { errors["legacyCode"] = [PersonService.Required]; }
        else if (code.Length > 100) { errors["legacyCode"] = [PersonService.TooLong]; }
        if (request.ValidFrom is null) { errors["validFrom"] = [PersonService.Required]; }
        if (errors.Count > 0)
        {
            return new Checked(null, errors);
        }

        var row = new ParallelRunMapping { Kind = kind!, LegacyCode = code!, ValidFrom = request.ValidFrom!.Value, CompanyId = company };
        var target = request.Target?.Trim();
        if (kind == "component")
        {
            var net = request.IsNet == true || string.Equals(target, "net", StringComparison.OrdinalIgnoreCase);
            var componentId = request.ComponentId;
            if (!net && componentId is null && target is { Length: > 0 })
            {
                componentId = await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == company && !c.IsDeleted && c.Code == target).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            }

            if (net && componentId is not null)
            {
                errors["componentId"] = [ComponentUnknown];
            }
            else if (!net && componentId is null)
            {
                errors["componentId"] = [TargetRequired];
            }
            else if (!net && !await db.Set<PayComponent>().AsNoTracking().AnyAsync(c => c.Id == componentId && c.CompanyId == company && !c.IsDeleted, cancellationToken).ConfigureAwait(false))
            {
                errors["componentId"] = [ComponentUnknown];
            }

            row.IsNet = net;
            row.ComponentId = net ? null : componentId;
        }
        else
        {
            var employmentId = request.EmploymentId;
            if (employmentId is null && target is { Length: > 0 })
            {
                var found = await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && EF.Functions.ILike(e.EmployeeNo, Like(target))).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
                employmentId = found.Count == 1 ? found[0] : null;
            }

            if (employmentId is null) { errors["employmentId"] = [TargetRequired]; }
            else if (!await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == employmentId && e.CompanyId == company, cancellationToken).ConfigureAwait(false)) { errors["employmentId"] = [EmploymentUnknown]; }
            row.EmploymentId = employmentId;
        }

        return new Checked(errors.Count > 0 ? null : row, errors);
    }

    private static string Like(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    private void Fill(ParallelRunMapping row, Guid company, DateTimeOffset now)
    {
        row.Id = Guid.CreateVersion7(now);
        row.CompanyId = company;
        row.CreatedAt = now;
        row.CreatedBy = actor.UserId;
        row.UpdatedAt = now;
        row.UpdatedBy = actor.UserId;
        row.RowVersion = 1;
    }

    private async Task<PeopleResult> SaveAsync(ParallelRunMapping row, PeopleOutcome outcome, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict("errors.data.concurrency_conflict");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName ?? "errors.data.conflict");
        }

        return new PeopleResult(outcome, Body: new { id = row.Id, kind = row.Kind, legacyCode = row.LegacyCode, validFrom = row.ValidFrom, validTo = row.ValidTo });
    }
}
