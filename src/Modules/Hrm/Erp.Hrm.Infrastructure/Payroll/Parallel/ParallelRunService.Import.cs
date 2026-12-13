using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

internal sealed partial class ParallelRunService
{
    public const string ColumnMissing = "errors.hrm.parallel.column_missing";
    public const string ImportHasErrors = "errors.hrm.parallel.import_has_errors";
    public const string FileEmpty = "errors.hrm.parallel.file_empty";
    public const string FileTooLarge = "errors.hrm.parallel.file_too_large";

    private const int MostBytes = 20 * 1024 * 1024;
    private const int MostRows = 200_000;
    private const int MostShown = 50;
    private const int SaveEvery = 2_000;

    private sealed record FileRow(int RowNo, string Key, string Code, decimal Amount);

    private sealed record RowError(int RowNo, string? Field, string Key);

    public async Task<PeopleResult> ImportAsync(Guid id, ParallelImportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (run, failure) = await FindAsync(id, ParallelPermissions.Manage, "update", cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (run!.Status == ParallelStatuses.Superseded)
        {
            return PeopleResult.Conflict(NotEditable, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        // The mapping of the file's columns (finding 4): header names; none is guessed.
        var mapping = request.Mapping ?? [];
        string? Text(string name) => mapping[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        var keyHeader = Text("employeeKey");
        var codeHeader = Text("componentCode");
        var amountHeader = Text("amount");
        var currencyHeader = Text("currency");
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (keyHeader is null) { errors["mapping.employeeKey"] = [PersonService.Required]; }
        if (codeHeader is null) { errors["mapping.componentCode"] = [PersonService.Required]; }
        if (amountHeader is null) { errors["mapping.amount"] = [PersonService.Required]; }
        if (request.Content is not { Length: > 0 }) { errors["file"] = [FileEmpty]; }
        else if (request.Content.Length > MostBytes) { errors["file"] = [FileTooLarge]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var format = files.Detect(request.Content, request.FileName);
        if (format is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = ["errors.import.unsupported_file"] });
        }

        char? delimiter = Text("delimiter") is { Length: 1 } d && d[0] is ',' or ';' or '\t' or '|' ? Text("delimiter")![0] : null;
        var rows = new List<FileRow>();
        var rowErrors = new List<RowError>();
        try
        {
            using var sheet = files.Open(request.Content, format, delimiter, Text("sheet"), MostBytes, MostRows);
            int Index(string? header) => header is null ? -1 : sheet.Headers.ToList().FindIndex(h => string.Equals(h?.Trim(), header, StringComparison.OrdinalIgnoreCase));
            int keyAt = Index(keyHeader), codeAt = Index(codeHeader), amountAt = Index(amountHeader), currencyAt = Index(currencyHeader);
            var missing = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (keyAt < 0) { missing["mapping.employeeKey"] = [ColumnMissing]; }
            if (codeAt < 0) { missing["mapping.componentCode"] = [ColumnMissing]; }
            if (amountAt < 0) { missing["mapping.amount"] = [ColumnMissing]; }
            if (currencyHeader is not null && currencyAt < 0) { missing["mapping.currency"] = [ColumnMissing]; }
            if (missing.Count > 0)
            {
                return PeopleResult.Fields(missing);
            }

            foreach (var (rowNo, cells) in sheet.Rows())
            {
                string Cell(int at) => at >= 0 && at < cells.Length ? cells[at]?.Trim() ?? string.Empty : string.Empty;
                var key = Cell(keyAt);
                var code = Cell(codeAt);
                var amountText = Cell(amountAt);
                if (key.Length == 0 && code.Length == 0 && amountText.Length == 0)
                {
                    continue; // a blank line
                }

                if (key.Length == 0 || key.Length > 100) { rowErrors.Add(new RowError(rowNo, "employeeKey", key)); continue; }
                if (code.Length == 0) { rowErrors.Add(new RowError(rowNo, "componentCode", key)); continue; }
                if (code.Length > 40) { rowErrors.Add(new RowError(rowNo, "componentCode", key)); continue; }
                if (!decimal.TryParse(amountText, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || Math.Abs(amount) >= 1_000_000_000_000_000m)
                {
                    rowErrors.Add(new RowError(rowNo, "amount", key));
                    continue;
                }

                if (currencyAt >= 0 && Cell(currencyAt) is { Length: > 0 } currency && !string.Equals(currency, run.CurrencyCode, StringComparison.OrdinalIgnoreCase))
                {
                    rowErrors.Add(new RowError(rowNo, "currency", key));
                    continue;
                }

                rows.Add(new FileRow(rowNo, key, code, Money(amount)));
            }
        }
        catch (TabularFileException ex)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = [ex.ErrorKey] });
        }

        if (rows.Count == 0 && rowErrors.Count == 0)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = [FileEmpty] });
        }

        // How the rows meet the customer's mappings today (a preview and the commit both say it; the comparison reads the mappings again).
        var day = run.PeriodEnd ?? DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var mappings = await matcher.LoadAsync(run.CompanyId, day, cancellationToken).ConfigureAwait(false);
        var people = await matcher.EmploymentsAsync(run.CompanyId, [.. rows.Select(r => r.Key)], mappings, cancellationToken).ConfigureAwait(false);
        var unmatchedKeys = rows.Select(r => r.Key).Where(k => people.GetValueOrDefault(ParallelMatcher.Normal(k)) is null).Distinct(StringComparer.Ordinal).ToList();
        var unmappedCodes = rows.Select(r => r.Code).Where(c => !mappings.Components.ContainsKey(ParallelMatcher.Normal(c))).Distinct(StringComparer.Ordinal).ToList();
        var report = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["rows"] = rows.Count, ["errors"] = rowErrors.Count, ["errorRows"] = rowErrors.Take(MostShown).Select(e => new { e.RowNo, e.Field, key = e.Key }).ToList(),
            ["employees"] = rows.Select(r => ParallelMatcher.Normal(r.Key)).Distinct(StringComparer.Ordinal).Count(), ["unmatchedEmployees"] = unmatchedKeys.Count, ["unmatchedKeys"] = unmatchedKeys.Take(MostShown).ToList(),
            ["codes"] = rows.Select(r => r.Code).Distinct(StringComparer.Ordinal).Count(), ["unmappedCodes"] = unmappedCodes.Count, ["unmappedCodeList"] = unmappedCodes.Take(MostShown).ToList(),
        };
        if (request.Preview)
        {
            report["preview"] = true;
            return new PeopleResult(PeopleOutcome.Done, Body: report);
        }

        if (rowErrors.Count > 0)
        {
            return PeopleResult.Conflict(ImportHasErrors, report);
        }

        // Commit: the draft takes the lines, or a new version is made and the earlier one is superseded (R-651). The file is stored first, on its own connection and before this transaction
        // takes the audit log's lock (a second connection that writes an audited row while this one holds the lock would wait for it); a refused or failed import leaves a file nobody owns.
        var now = clock.UtcNow;
        var targetId = run.Status == ParallelStatuses.Draft ? run.Id : Guid.CreateVersion7(now);
        AttachmentInfo info;
        try
        {
            using var _ = uploading.Begin(targetId, run.CompanyId);
            info = await uploader.UploadAsync(new AttachmentUpload(ParallelNames.OwnerType, targetId, SafeName(request.FileName), request.Content, "parallel_run", null, true, null), cancellationToken).ConfigureAwait(false);
        }
        catch (AttachmentUploadException ex)
        {
            return ex.Status == 403 ? PeopleResult.Forbidden() : PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = [ex.ErrorKey] });
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.parallel_runs where id = {run.Id} for update", cancellationToken).ConfigureAwait(false);
            await db.Entry(run).ReloadAsync(cancellationToken).ConfigureAwait(false);
            if (run.Status == ParallelStatuses.Superseded || (run.Status == ParallelStatuses.Draft) != (targetId == run.Id))
            {
                return PeopleResult.Conflict(NotEditable, new Dictionary<string, object?> { ["status"] = run.Status });
            }

            var target = run;
            if (run.Status != ParallelStatuses.Draft)
            {
                var latest = await db.Set<ParallelRun>().Where(r => r.PayRunId == run.PayRunId).MaxAsync(r => r.VersionNo, cancellationToken).ConfigureAwait(false);
                target = new ParallelRun
                {
                    Id = targetId, CompanyId = run.CompanyId, PayRunId = run.PayRunId, CurrencyCode = run.CurrencyCode, LegacyLabel = run.LegacyLabel, PeriodStart = run.PeriodStart,
                    PeriodEnd = run.PeriodEnd, Tolerance = run.Tolerance, TolerancePercent = run.TolerancePercent, VersionNo = latest + 1, CompareNo = 0, Status = ParallelStatuses.Draft,
                    CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                };
                db.Set<ParallelRun>().Add(target);
                run.SupersededAt = now;
                if (run.Status != ParallelStatuses.SignedOff)
                {
                    run.Status = ParallelStatuses.Superseded;
                }

                EmploymentApplier.Bump(run, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            var mapped = mappings.Components;
            var batch = 0;
            foreach (var r in rows)
            {
                var component = mapped.TryGetValue(ParallelMatcher.Normal(r.Code), out var m) ? m.ComponentId : null;
                db.Set<ParallelRunLine>().Add(new ParallelRunLine
                {
                    Id = Guid.CreateVersion7(now), CompanyId = target.CompanyId, ParallelRunId = target.Id, EmploymentId = people.GetValueOrDefault(ParallelMatcher.Normal(r.Key)), LegacyEmployeeNo = r.Key, ComponentCode = r.Code,
                    LegacyAmount = r.Amount, RowNo = r.RowNo, MappedComponentId = component, CurrencyCode = target.CurrencyCode, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                });
                if (++batch % SaveEvery == 0)
                {
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    db.ChangeTracker.Clear();
                    target = await db.Set<ParallelRun>().FirstAsync(x => x.Id == target.Id, cancellationToken).ConfigureAwait(false);
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            target = await db.Set<ParallelRun>().FirstAsync(x => x.Id == target.Id, cancellationToken).ConfigureAwait(false);
            target.Status = ParallelStatuses.Imported;
            target.ImportedBy = actor.UserId;
            target.ImportedAt = now;
            target.RowCount = rows.Count;
            target.FileId = info.Id;
            target.ColumnMap = JsonDocument.Parse(mapping.ToJsonString());
            EmploymentApplier.Bump(target, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            report["id"] = target.Id;
            report["versionNo"] = target.VersionNo;
            report["status"] = target.Status;
            return new PeopleResult(PeopleOutcome.Created, Body: report);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName ?? "errors.data.conflict");
        }
    }

    private static string SafeName(string? name)
    {
        var plain = Path.GetFileName(name ?? string.Empty);
        return string.IsNullOrWhiteSpace(plain) ? "legacy.csv" : plain;
    }
}
