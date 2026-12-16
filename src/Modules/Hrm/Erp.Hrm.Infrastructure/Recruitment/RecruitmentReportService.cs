using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The recruitment analytics (slice S1.66d item 21; FR-HRM-REC-14, FR-HRM-RPT; R-1324): six reports over the read-only views <c>hrm.rpt_rec_*</c>, each row one requisition (or one requisition and
/// stage, source or month), none with a column that names a person. The permission <c>hrm.recruitment_reports.read</c> opens them and the data scope of the requisition (company, unit,
/// hiring manager) decides the rows, as it does for the requisition list; a role limited to a unit sees that unit. Rates are exact decimals shown as text (percent, two places), a cost is
/// the amount the company typed, and cost per hire is that total over the hires of the requisition (nothing when there is no hire).
/// </summary>
internal sealed class RecruitmentReportService(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope) : IRecruitmentReportService
{
    public const string RangeOrder = "errors.hrm.report.range_order";
    public const int MostRows = 500;
    public const int DefaultRows = 100;

    private static readonly IReadOnlyList<RecDef> Reports =
    [
        new RecDef<TimeToFillRow>(RecruitmentReportCodes.TimeToFill, "select * from hrm.rpt_rec_time_to_fill",
            ["requisitionId", "requisitionNo", "jobTitle", "headcount", "status", "approvedAt", "firstHireAt", "lastHireAt", "hires", "daysToFirstHire", "daysToFill"],
            (q, f) => Narrow(q, f, r => r.CompanyId, r => r.OrgUnitId, r => r.RequisitionId).Where(r => (f.From == null || r.ApprovedAt >= f.FromUtc!.Value) && (f.To == null || r.ApprovedAt < f.ToUtc!.Value)),
            q => q.OrderBy(r => r.ApprovedAt).ThenBy(r => r.RequisitionId),
            r => new JsonObject
            {
                ["requisitionId"] = r.RequisitionId, ["requisitionNo"] = r.RequisitionNo, ["jobTitle"] = r.JobTitle, ["headcount"] = r.Headcount, ["status"] = r.Status, ["approvedAt"] = r.ApprovedAt,
                ["firstHireAt"] = r.FirstHireAt, ["lastHireAt"] = r.LastHireAt, ["hires"] = r.Hires, ["daysToFirstHire"] = Dec(r.DaysToFirstHire), ["daysToFill"] = Dec(r.DaysToFill),
            },
            async (q, ct) => new JsonObject
            {
                ["requisitions"] = await q.LongCountAsync(ct).ConfigureAwait(false),
                ["filled"] = await q.LongCountAsync(r => r.DaysToFill != null, ct).ConfigureAwait(false),
                ["averageDaysToFill"] = Dec(await q.Where(r => r.DaysToFill != null).Select(r => r.DaysToFill).AverageAsync(ct).ConfigureAwait(false)),
            }),
        new RecDef<StageTimeRow>(RecruitmentReportCodes.TimeInStage, "select * from hrm.rpt_rec_stage_time",
            ["requisitionId", "stageId", "stageCode", "sortOrder", "stays", "finished", "avgDays", "maxDays"],
            (q, f) => Narrow(q, f, r => r.CompanyId, r => r.OrgUnitId, r => r.RequisitionId),
            q => q.OrderBy(r => r.RequisitionId).ThenBy(r => r.SortOrder).ThenBy(r => r.StageId),
            r => new JsonObject
            {
                ["requisitionId"] = r.RequisitionId, ["stageId"] = r.StageId, ["stageCode"] = r.StageCode, ["sortOrder"] = r.SortOrder, ["stays"] = r.Stays, ["finished"] = r.Finished,
                ["avgDays"] = Dec(r.AvgDays), ["maxDays"] = Dec(r.MaxDays),
            },
            async (q, ct) => new JsonObject { ["stays"] = await q.SumAsync(r => r.Stays, ct).ConfigureAwait(false), ["finished"] = await q.SumAsync(r => r.Finished, ct).ConfigureAwait(false) }),
        new RecDef<SourceRow>(RecruitmentReportCodes.Sources, "select * from hrm.rpt_rec_sources",
            ["requisitionId", "source", "applications", "rejected", "withdrawn", "offered", "hired", "hireRate"],
            (q, f) => Narrow(q, f, r => r.CompanyId, r => r.OrgUnitId, r => r.RequisitionId),
            q => q.OrderBy(r => r.RequisitionId).ThenBy(r => r.Source),
            r => new JsonObject
            {
                ["requisitionId"] = r.RequisitionId, ["source"] = r.Source, ["applications"] = r.Applications, ["rejected"] = r.Rejected, ["withdrawn"] = r.Withdrawn, ["offered"] = r.Offered,
                ["hired"] = r.Hired, ["hireRate"] = Rate(r.Hired, r.Applications),
            },
            async (q, ct) =>
            {
                var applications = await q.SumAsync(r => r.Applications, ct).ConfigureAwait(false);
                var hired = await q.SumAsync(r => r.Hired, ct).ConfigureAwait(false);
                return new JsonObject { ["applications"] = applications, ["hired"] = hired, ["hireRate"] = Rate(hired, applications) };
            }),
        new RecDef<OfferMonthRow>(RecruitmentReportCodes.OfferAcceptance, "select * from hrm.rpt_rec_offers",
            ["requisitionId", "month", "sent", "accepted", "declined", "expired", "withdrawn", "acceptanceRate"],
            (q, f) => Narrow(q, f, r => r.CompanyId, r => r.OrgUnitId, r => r.RequisitionId).Where(r => (f.From == null || r.Month >= f.FirstOfFromMonth!.Value) && (f.To == null || r.Month <= f.To.Value)),
            q => q.OrderBy(r => r.Month).ThenBy(r => r.RequisitionId),
            r => new JsonObject
            {
                ["requisitionId"] = r.RequisitionId, ["month"] = r.Month.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["sent"] = r.Sent, ["accepted"] = r.Accepted, ["declined"] = r.Declined,
                ["expired"] = r.Expired, ["withdrawn"] = r.Withdrawn, ["acceptanceRate"] = Rate(r.Accepted, r.Sent),
            },
            async (q, ct) =>
            {
                var sent = await q.SumAsync(r => r.Sent, ct).ConfigureAwait(false);
                var accepted = await q.SumAsync(r => r.Accepted, ct).ConfigureAwait(false);
                return new JsonObject { ["sent"] = sent, ["accepted"] = accepted, ["acceptanceRate"] = Rate(accepted, sent) };
            }),
        new RecDef<PipelineStageRow>(RecruitmentReportCodes.PipelineConversion, "select * from hrm.rpt_rec_pipeline",
            ["requisitionId", "stageId", "stageCode", "sortOrder", "reached", "advanced", "rejected", "conversionRate"],
            (q, f) => Narrow(q, f, r => r.CompanyId, r => r.OrgUnitId, r => r.RequisitionId),
            q => q.OrderBy(r => r.RequisitionId).ThenBy(r => r.SortOrder).ThenBy(r => r.StageId),
            r => new JsonObject
            {
                ["requisitionId"] = r.RequisitionId, ["stageId"] = r.StageId, ["stageCode"] = r.StageCode, ["sortOrder"] = r.SortOrder, ["reached"] = r.Reached, ["advanced"] = r.Advanced,
                ["rejected"] = r.Rejected, ["conversionRate"] = Rate(r.Advanced, r.Reached),
            },
            async (q, ct) => new JsonObject { ["reached"] = await q.SumAsync(r => r.Reached, ct).ConfigureAwait(false), ["advanced"] = await q.SumAsync(r => r.Advanced, ct).ConfigureAwait(false) }),
        new RecDef<CostPerHireRow>(RecruitmentReportCodes.CostPerHire, "select * from hrm.rpt_rec_cost_per_hire",
            ["requisitionId", "requisitionNo", "jobTitle", "currencyCode", "totalCost", "costLines", "hires", "costPerHire"],
            (q, f) => Narrow(q, f, r => r.CompanyId, r => r.OrgUnitId, r => r.RequisitionId),
            q => q.OrderBy(r => r.RequisitionNo).ThenBy(r => r.RequisitionId).ThenBy(r => r.CurrencyCode),
            r => new JsonObject
            {
                ["requisitionId"] = r.RequisitionId, ["requisitionNo"] = r.RequisitionNo, ["jobTitle"] = r.JobTitle, ["currencyCode"] = r.CurrencyCode, ["totalCost"] = Dec(r.TotalCost),
                ["costLines"] = r.CostLines, ["hires"] = r.Hires, ["costPerHire"] = PerHire(r.TotalCost, r.Hires),
            },
            async (q, ct) =>
            {
                var perCurrency = await q.GroupBy(r => r.CurrencyCode).Select(g => new { Currency = g.Key, Total = g.Sum(r => r.TotalCost), Hires = g.Sum(r => r.Hires) }).OrderBy(x => x.Currency).ToListAsync(ct).ConfigureAwait(false);
                return new JsonObject
                {
                    ["byCurrency"] = new JsonArray([.. perCurrency.Select(x => (JsonNode)new JsonObject { ["currencyCode"] = x.Currency, ["totalCost"] = Dec(x.Total), ["hires"] = x.Hires, ["costPerHire"] = PerHire(x.Total, x.Hires) })]),
                };
            }),
    ];

    private DbContextScopeSource Source => new(db);

    public IReadOnlyList<string>? ColumnsOf(string code) => Reports.FirstOrDefault(r => r.Code == code)?.Columns;

    public async Task<PeopleResult> RunAsync(string code, RecruitmentReportQuery query, int? limit, int? offset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RecruitmentReportsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var report = Reports.FirstOrDefault(r => r.Code == code);
        if (report is null)
        {
            return PeopleResult.NotFound;
        }

        if (query.From is { } from && query.To is { } to && to < from)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["to"] = [RangeOrder] });
        }

        var take = Math.Clamp(limit ?? DefaultRows, 1, MostRows);
        var skip = Math.Max(0, offset ?? 0);
        var page = await report.RunAsync(db, scope, Source, Filters.Of(query), skip, take, summary: true, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            code,
            columns = report.Columns,
            items = page.Rows,
            more = page.More,
            next = page.More ? skip + take : (int?)null,
            total = page.Total,
            summary = page.Summary,
        });
    }

    public async Task<(IReadOnlyList<JsonObject> Rows, int? Next)?> ReadRowsAsync(string code, RecruitmentReportQuery query, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RecruitmentReportsRead, cancellationToken).ConfigureAwait(false) || Reports.FirstOrDefault(r => r.Code == code) is not { } report)
        {
            return null;
        }

        var take = Math.Clamp(limit, 1, MostRows);
        var page = await report.RunAsync(db, scope, Source, Filters.Of(query), Math.Max(0, offset), take, summary: false, cancellationToken).ConfigureAwait(false);
        return (page.Rows, page.More ? offset + take : null);
    }

    private static IQueryable<T> Narrow<T>(IQueryable<T> q, Filters f, Expression<Func<T, Guid>> company, Expression<Func<T, Guid?>> unit, Expression<Func<T, Guid>> requisition)
    {
        if (f.CompanyId is { } c)
        {
            q = q.Where(Expression.Lambda<Func<T, bool>>(Expression.Equal(company.Body, Expression.Constant(c)), company.Parameters));
        }

        if (f.UnitId is { } u)
        {
            q = q.Where(Expression.Lambda<Func<T, bool>>(Expression.Equal(unit.Body, Expression.Constant(u, typeof(Guid?))), unit.Parameters));
        }

        if (f.RequisitionId is { } r)
        {
            q = q.Where(Expression.Lambda<Func<T, bool>>(Expression.Equal(requisition.Body, Expression.Constant(r)), requisition.Parameters));
        }

        return q;
    }

    internal static string? Dec(decimal? value) => value?.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>A share as percent with two decimals (half away from zero), exact; null when there is nothing to divide by.</summary>
    internal static string? Rate(long part, long whole) => whole <= 0 ? null : Math.Round(100m * part / whole, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>The total over the hires with four decimals (half away from zero); null when nobody was hired.</summary>
    internal static string? PerHire(decimal total, long hires) => hires <= 0 ? null : Math.Round(total / hires, 4, MidpointRounding.AwayFromZero).ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>The query as the views use it: the dates as the moments they bound, the first day of the month of the start date for month rows.</summary>
    internal sealed record Filters(Guid? CompanyId, Guid? UnitId, Guid? RequisitionId, DateOnly? From, DateOnly? To, DateTimeOffset? FromUtc, DateTimeOffset? ToUtc, DateOnly? FirstOfFromMonth)
    {
        public static Filters Of(RecruitmentReportQuery q) => new(q.CompanyId, q.UnitId, q.RequisitionId, q.From, q.To,
            q.From is { } f ? new DateTimeOffset(f.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null,
            q.To is { } t ? new DateTimeOffset(t.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null,
            q.From is { } m ? new DateOnly(m.Year, m.Month, 1) : null);
    }

    internal sealed record RecPage(IReadOnlyList<JsonObject> Rows, bool More, long Total, JsonObject? Summary);

    internal abstract class RecDef(string code, IReadOnlyList<string> columns)
    {
        public string Code { get; } = code;

        public IReadOnlyList<string> Columns { get; } = columns;

        public abstract Task<RecPage> RunAsync(HrmDbContext db, IDataScopeFilter scope, IScopeQuerySource source, Filters filters, int skip, int take, bool summary, CancellationToken ct);
    }

    internal sealed class RecDef<T>(
        string code,
        string sql,
        IReadOnlyList<string> columns,
        Func<IQueryable<T>, Filters, IQueryable<T>> filter,
        Func<IQueryable<T>, IOrderedQueryable<T>> order,
        Func<T, JsonObject> project,
        Func<IQueryable<T>, CancellationToken, Task<JsonObject>> totals) : RecDef(code, columns)
        where T : class, IScopedRow
    {
        public override async Task<RecPage> RunAsync(HrmDbContext db, IDataScopeFilter scope, IScopeQuerySource source, Filters filters, int skip, int take, bool summary, CancellationToken ct)
        {
            // The view's text is a constant of this class (never built from input); the scope, filters and order are composed on top of it.
            var all = db.Database.SqlQueryRaw<T>(sql).AsNoTracking();
            var scoped = await scope.ApplyAsync(all, RequisitionScope<T>.Target, "read", source, ct).ConfigureAwait(false);
            var filtered = filter(scoped, filters);
            var rows = await order(filtered).Skip(skip).Take(take + 1).ToListAsync(ct).ConfigureAwait(false);
            var more = rows.Count > take;
            if (more)
            {
                rows.RemoveAt(rows.Count - 1);
            }

            var total = summary ? await filtered.LongCountAsync(ct).ConfigureAwait(false) : 0;
            return new RecPage([.. rows.Select(project)], more, total, summary ? await totals(filtered, ct).ConfigureAwait(false) : null);
        }
    }
}

/// <summary>The three locators every recruitment view row carries: the requisition's company, unit and hiring manager (the data scope of the requisition).</summary>
internal interface IScopedRow
{
    Guid CompanyId { get; }

    Guid? OrgUnitId { get; }

    Guid? HiringManagerEmploymentId { get; }
}

internal static class RequisitionScope<T>
    where T : class, IScopedRow
{
    public static ScopeTarget<T> Target { get; } = new(
        "hrm.requisitions",
        new Dictionary<ScopeDimension, Expression<Func<T, Guid?>>>
        {
            [ScopeDimension.Company] = r => r.CompanyId,
            [ScopeDimension.OrgUnit] = r => r.OrgUnitId,
            [ScopeDimension.Employment] = r => r.HiringManagerEmploymentId,
        },
        new Dictionary<string, Expression<Func<T, string?>>>());
}
