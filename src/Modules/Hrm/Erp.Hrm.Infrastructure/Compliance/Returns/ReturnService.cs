using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance.Returns;

/// <summary>
/// Returns over locked pay runs (slice S1.46b Build item 5; FR-HRM-CPL-02, FR-XM-05, AS-4). A return template (pack or customer data) names a data source and the kernel document template that carries the
/// layout; this service reads the locked runs' results (or contribution shares) <b>through the services that apply permission, data scope and the salary class</b>, renders the document as the person who asked,
/// stores it and records the run ids it came from. A regeneration after a correction is a new version of the same return and period: the earlier versions stay (an issued document never changes). No layout
/// and no statutory value is in code.
/// </summary>
internal sealed class ReturnService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISensitiveAccessLog accessLog,
    IPayRunService runs,
    IContributionLines contributions,
    ITemplateDocuments templates,
    IAttachmentReader reader,
    ReturnFiles files,
    ReturnAccess access) : IReturnService
{
    private const int Most = 500;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> GenerateAsync(ReturnGenerateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(ReturnPermissions.Generate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>();
        if (request.TemplateId is null)
        {
            errors["templateId"] = [ReturnErrors.TemplateInvalid];
        }

        var period = request.PeriodLabel?.Trim();
        if (string.IsNullOrEmpty(period) || period.Length > 40)
        {
            errors["periodLabel"] = [ReturnErrors.PeriodRequired];
        }

        var runIds = request.PayRunIds?.Distinct().ToList() ?? [];
        if (runIds.Count == 0)
        {
            errors["payRunIds"] = [ReturnErrors.RunsRequired];
        }
        else if (runIds.Count > ReturnRules.MostRuns)
        {
            errors["payRunIds"] = [ReturnErrors.RunsTooMany];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var template = await db.Set<StatutoryReturnTemplate>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == request.TemplateId, cancellationToken).ConfigureAwait(false);
        if (template is null || !await scope.AllowsActionAsync(template, StatutoryReturnTemplateAccess.Scope, ReturnPermissions.Generate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (template.Kind != ReturnEvents.Return)
        {
            return PeopleResult.Conflict(ReturnErrors.TemplateNotReturn);
        }

        if (!template.IsActive)
        {
            return PeopleResult.Conflict(ReturnErrors.TemplateInactive);
        }

        var layout = JsonNode.Parse(template.Layout.RootElement.GetRawText()) as JsonObject;
        var sources = template.FieldSources is null ? null : JsonNode.Parse(template.FieldSources.RootElement.GetRawText()) as JsonObject;
        if (ReturnRules.CheckTemplate(template.Kind, template.FileType, layout, sources) is not null)
        {
            return PeopleResult.Conflict(ReturnErrors.TemplateInvalid);
        }

        if (request.ComplianceTaskId is { } taskId && !await db.Set<ComplianceTask>().AsNoTracking().AnyAsync(t => t.Id == taskId && t.CompanyId == template.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var found = await db.Set<PayRun>().AsNoTracking().Where(r => runIds.Contains(r.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (found.Count != runIds.Count)
        {
            return PeopleResult.NotFound;
        }

        foreach (var run in found)
        {
            if (!await scope.AllowsAsync(run, PayRunAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (run.CompanyId != template.CompanyId)
            {
                return PeopleResult.Conflict(ReturnErrors.RunOtherCompany);
            }

            if (!ReturnRules.FinalRunStatuses.Contains(run.Status))
            {
                return PeopleResult.Conflict(ReturnErrors.RunNotFinal, new Dictionary<string, object?> { ["status"] = run.Status });
            }
        }

        // S1.62b (review S1.62 finding 3, R-743): the salary a held-salary release run pays is reported by its held run; taking both would count it twice.
        if (found.Where(r => Erp.Hrm.Contracts.Payroll.PayRunKinds.PassThrough(r.Kind)).Select(r => r.RunNo).ToList() is { Count: > 0 } passing)
        {
            return PeopleResult.Conflict(ReturnErrors.RunPassThrough, new Dictionary<string, object?> { ["runNos"] = passing });
        }

        if (found.Where(r => r.Kind == Erp.Hrm.Contracts.Payroll.PayRunKinds.EarlySalary).Select(r => r.RunNo).ToList() is { Count: > 0 } early)
        {
            return PeopleResult.Conflict(ReturnErrors.RunEarlySalary, new Dictionary<string, object?> { ["runNos"] = early });
        }

        var documentCode = layout!["documentTemplate"]!.GetValue<string>();
        if (await templates.FindActiveAsync(documentCode, "en", ReturnEvents.OwnerType, template.CompanyId, cancellationToken).ConfigureAwait(false) is not { } document
            || !string.Equals(document.Kind, ReturnEvents.ReturnTemplateKind, StringComparison.Ordinal))
        {
            return PeopleResult.Conflict(ReturnErrors.NoDocumentTemplate);
        }

        var source = sources!["source"]!.GetValue<string>();
        var scheme = sources["scheme"]?.GetValue<string>();
        var (lines, failure) = await ReadLinesAsync(source, scheme, found.OrderBy(r => r.RunNo, StringComparer.Ordinal).ToList(), cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (lines.Count == 0)
        {
            return PeopleResult.Conflict(ReturnErrors.NoResults);
        }

        var company = await db.Database.SqlQuery<string>($"select coalesce(name_i18n->>'en', code) as \"Value\" from org.companies where id = {template.CompanyId}").ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.statutory_returns:" + template.CompanyId + ":" + template.Code + ":" + period}, 0))", cancellationToken).ConfigureAwait(false);
        var highest = await db.Set<StatutoryReturn>().AsNoTracking().Where(r => r.CompanyId == template.CompanyId && r.Kind == ReturnEvents.Return && r.ReturnCode == template.Code && r.PeriodLabel == period)
            .MaxAsync(r => (int?)r.VersionNo, cancellationToken).ConfigureAwait(false);
        var version = ReturnRules.NextVersion(highest);
        var currency = found[0].CurrencyCode;
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["company"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = company.FirstOrDefault() ?? string.Empty },
            ["return"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = template.Code, ["name"] = NameOf(template.NameI18n, "en"), ["name_ur"] = NameOf(template.NameI18n, "ur"), ["authority"] = template.Authority,
                ["period_label"] = period, ["version"] = version, ["currency"] = currency, ["generated_on"] = now.UtcDateTime.Date, ["run_count"] = found.Count, ["line_count"] = lines.Count,
            },
            ["lines"] = lines.Select(l => (object?)l).ToList(),
            ["totals"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["gross"] = Sum(lines, "gross"), ["deductions"] = Sum(lines, "deductions"), ["net"] = Sum(lines, "net"), ["employer_cost"] = Sum(lines, "employer_cost"), ["amount"] = Sum(lines, "amount"),
            },
        };
        files.Prepare(id, new TemplateData(template.CompanyId, values));
        GeneratedDocumentInfo info;
        try
        {
            info = await templates.GenerateAsync(new GenerateRequest(document.Id, id, StoreText: true), cancellationToken).ConfigureAwait(false);
        }
        catch (TemplateDocumentException ex)
        {
            return PeopleResult.Conflict(ReturnErrors.RenderFailed, new Dictionary<string, object?> { ["reason"] = ex.ErrorKey });
        }
        finally
        {
            files.Revoke(id);
        }

        db.Add(new StatutoryReturn
        {
            Id = id, CompanyId = template.CompanyId, ReturnCode = template.Code, PeriodLabel = period!, ComplianceTaskId = request.ComplianceTaskId, GeneratedDocumentId = info.Id,
            SourceRunIds = [.. found.Select(r => r.Id).Order()], Kind = ReturnEvents.Return, TemplateCode = template.Code, TemplateVersion = template.VersionNo, VersionNo = version, FileId = info.FileId,
            RowCount = lines.Count, Reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(), CreatedAt = now, CreatedBy = actor.UserId,
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.Set<StatutoryReturn>().AsNoTracking().FirstAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: View(row));
    }

    public async Task<PeopleResult> ListAsync(ReturnListQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(ReturnPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<StatutoryReturn>().AsNoTracking().Where(r => r.Kind == ReturnEvents.Return), StatutoryReturnAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (query.CompanyId is { } company)
        {
            q = q.Where(r => r.CompanyId == company);
        }

        if (!string.IsNullOrWhiteSpace(query.ReturnCode))
        {
            q = q.Where(r => r.ReturnCode == query.ReturnCode);
        }

        if (!string.IsNullOrWhiteSpace(query.PeriodLabel))
        {
            q = q.Where(r => r.PeriodLabel == query.PeriodLabel);
        }

        if (!query.IncludeSuperseded)
        {
            q = q.Where(r => !db.Set<StatutoryReturn>().Any(n => n.CompanyId == r.CompanyId && n.Kind == r.Kind && n.ReturnCode == r.ReturnCode && n.PeriodLabel == r.PeriodLabel && n.VersionNo > r.VersionNo));
        }

        var rows = await q.OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id).Skip(Math.Max(0, query.Offset)).Take(Math.Clamp(query.Limit, 1, Most)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(View).ToList() });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await OpenAsync(id, cancellationToken).ConfigureAwait(false);
        return row is null ? PeopleResult.NotFound : new PeopleResult(PeopleOutcome.Done, Body: View(row));
    }

    public async Task<PeopleResult> FileAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await OpenAsync(id, cancellationToken).ConfigureAwait(false);
        if (row?.FileId is not { } fileId)
        {
            return PeopleResult.NotFound;
        }

        AttachmentContent content;
        try
        {
            content = await reader.ReadAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (AttachmentUploadException e)
        {
            return e.Status == 404 ? PeopleResult.NotFound : PeopleResult.Conflict(e.ErrorKey); // refused and unknown read alike (review S1.84 L1)
        }

        await accessLog.RecordAsync(ReturnEvents.OwnerType, row.Id, ["file"], "export", 1, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new ReturnFile(content.FileName, content.ContentType, content.Content));
    }

    private async Task<StatutoryReturn?> OpenAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await db.Set<StatutoryReturn>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.Kind == ReturnEvents.Return, cancellationToken).ConfigureAwait(false);
        return row is null || !await access.CanSeeAsync(row, cancellationToken).ConfigureAwait(false) ? null : row;
    }

    internal static object View(StatutoryReturn r) => new
    {
        r.Id, r.CompanyId, r.Kind, returnCode = r.ReturnCode, r.PeriodLabel, r.VersionNo, r.SourceRunIds, r.ComplianceTaskId, r.TemplateCode, r.TemplateVersion, r.RowCount, r.Reason, r.CreatedAt, r.CreatedBy, hasFile = r.FileId is not null,
    };

    // ------------------------------------------------------------------ the lines

    private async Task<(List<Dictionary<string, object?>> Lines, PeopleResult? Failure)> ReadLinesAsync(string source, string? scheme, List<PayRun> found, CancellationToken cancellationToken)
    {
        var lines = new List<Dictionary<string, object?>>();
        var components = await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == found[0].CompanyId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var byCode = components.GroupBy(c => c.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var run in found)
        {
            // The results service answers with the caller's permission, data scope and salary class: nothing is read around it.
            var answer = await runs.ResultsAsync(run.Id, null, cancellationToken).ConfigureAwait(false);
            if (answer.Outcome != PeopleOutcome.Done)
            {
                return ([], answer);
            }

            var items = JsonSerializer.SerializeToNode(answer.Body, Web)!["items"]!.AsArray().Select(i => i!.AsObject()).ToList();
            var ids = items.Select(i => i["employmentId"]!.GetValue<Guid>()).ToList();
            var names = await (from e in db.Set<Employment>().AsNoTracking() join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id where ids.Contains(e.Id) select new { e.Id, e.EmployeeNo, p.FirstName, p.LastName })
                .ToDictionaryAsync(x => x.Id, x => (x.EmployeeNo, Name: (x.FirstName + " " + x.LastName).Trim()), cancellationToken).ConfigureAwait(false);
            if (source == ReturnRules.RunResults)
            {
                foreach (var item in items)
                {
                    var employment = item["employmentId"]!.GetValue<Guid>();
                    var (no, name) = names.GetValueOrDefault(employment);
                    var parts = new List<object?>();
                    foreach (var line in item["lines"]?.AsArray().Select(l => l!.AsObject()) ?? [])
                    {
                        if (line["componentCode"]?.GetValue<string>() is { } code && line["amount"] is { } amount)
                        {
                            byCode.TryGetValue(code, out var component);
                            parts.Add(new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code, ["name"] = component is null ? code : NameOf(component.NameI18n, "en"), ["kind"] = component?.Kind, ["amount"] = Money(amount) });
                        }
                    }

                    lines.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["employee_no"] = no ?? item["employeeNo"]?.GetValue<string>(), ["employee_name"] = name, ["run_no"] = run.RunNo, ["gross"] = Money(item["gross"]), ["deductions"] = Money(item["deductions"]),
                        ["net"] = Money(item["net"]), ["employer_cost"] = Money(item["employerCost"]), ["components"] = parts,
                    });
                }
            }
            else
            {
                var visible = ids.ToHashSet();
                foreach (var c in await contributions.ForRunAsync(run.Id, scheme, cancellationToken).ConfigureAwait(false))
                {
                    if (!visible.Contains(c.EmploymentId))
                    {
                        continue; // only the people the results service showed this caller
                    }

                    var (no, name) = names.GetValueOrDefault(c.EmploymentId);
                    lines.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["employee_no"] = no, ["employee_name"] = name, ["run_no"] = run.RunNo, ["scheme"] = c.Scheme, ["purpose"] = c.Purpose, ["share"] = c.Share, ["region"] = c.Region, ["base"] = c.Base, ["rate"] = c.Rate, ["amount"] = c.Amount,
                    });
                }
            }
        }

        return (lines, null);
    }

    internal static string NameOf(JsonDocument? names, string language)
    {
        var all = ComplianceService.Names(names);
        return all.TryGetValue(language, out var own) && !string.IsNullOrWhiteSpace(own) ? own : all.GetValueOrDefault("en") ?? string.Empty;
    }

    internal static string NameOf(IReadOnlyDictionary<string, string> names, string language) =>
        names.TryGetValue(language, out var own) && !string.IsNullOrWhiteSpace(own) ? own : names.GetValueOrDefault("en") ?? string.Empty;

    private static decimal? Money(JsonNode? node) =>
        node is null ? null : node is JsonValue v && v.TryGetValue<string>(out var s) ? decimal.Parse(s, CultureInfo.InvariantCulture) : node.GetValue<decimal>();

    private static decimal Sum(List<Dictionary<string, object?>> lines, string key) => lines.Sum(l => l.GetValueOrDefault(key) as decimal? ?? 0m);
}
