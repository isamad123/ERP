using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Reports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Reports;

/// <summary>
/// The executive workspace (slice S1.69c; FR-HRM-WSP-27 to -33, RPT-08, RPT-10): the dashboard of indicators, one indicator drilled to a level, the definitions of the indicators and the executive
/// map. The permission <c>hrm.executive_dashboard.read</c> opens every route; the data scope of that permission's resource bounds every figure; a level, department, location or region outside it
/// answers 404. Answers are as for the person endpoints.
/// </summary>
public static class ExecutiveEndpoints
{
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmExecutiveEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Tag(app.MapGet("/api/hrm/executive/dashboard", async ([AsParameters] ExecutiveParameters p, IExecutiveDashboard s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DashboardAsync(p.ToQuery(), ct).ConfigureAwait(false))));
        Tag(app.MapGet("/api/hrm/executive/indicators/{code}", async (string code, [AsParameters] ExecutiveParameters p, IExecutiveDashboard s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.IndicatorAsync(code, p.ToQuery(), ct).ConfigureAwait(false))));
        Tag(app.MapGet("/api/hrm/executive/definitions", async (IExecutiveDashboard s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DefinitionsAsync(ct).ConfigureAwait(false))));
        Tag(app.MapGet("/api/hrm/executive/map", async (Guid? companyId, DateOnly? date, string? purpose, IExecutiveDashboard s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MapAsync(new ExecutiveMapQuery(companyId, date, purpose), ct).ConfigureAwait(false))));
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint) =>
        endpoint.WithTags(ExecutivePermissions.Resource).WithMetadata(new HrmEndpointMetadata("catalog", ExecutivePermissions.Resource, ExecutivePermissions.Read), Core);

    /// <summary>The query string of the dashboard and of a drill-down.</summary>
    internal sealed class ExecutiveParameters
    {
        public Guid? CompanyId { get; init; }

        public DateOnly? From { get; init; }

        public DateOnly? To { get; init; }

        public string? Level { get; init; }

        public Guid? UnitId { get; init; }

        public Guid? LocationId { get; init; }

        public string? Region { get; init; }

        /// <summary>The dashboard's indicators to evaluate, comma separated (none: every indicator).</summary>
        public string? Codes { get; init; }

        public ExecutiveQuery ToQuery() => new(CompanyId, From, To, string.IsNullOrWhiteSpace(Level) ? null : Level.Trim(), UnitId, LocationId, string.IsNullOrWhiteSpace(Region) ? null : Region.Trim(),
            string.IsNullOrWhiteSpace(Codes) ? null : [.. Codes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).Take(20)]);
    }
}
