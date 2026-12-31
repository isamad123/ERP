using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts.Reports;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>Registration of the standard HR reports and the report catalogue (slice S1.51a; both hosts: the worker makes the export files).</summary>
public static class HrReportServices
{
    /// <summary>The registry of standard reports (embedded <c>Access/report-catalogue.json</c>).</summary>
    public static string CatalogueManifest { get; } = Embedded("Erp.Hrm.Infrastructure.Access.report-catalogue.json");

    /// <summary>The executive indicators (embedded <c>Access/executive-indicators.json</c>, slice S1.69c).</summary>
    public static string ExecutiveManifest { get; } = Embedded("Erp.Hrm.Infrastructure.Access.executive-indicators.json");

    public static IServiceCollection AddHrmReports(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(new ReportCatalogue(CatalogueManifest));
        services.AddSingleton(Erp.Kernel.Contracts.Itg.PortableExportMasking.Load(typeof(HrReportServices).Assembly, "Erp.Hrm.Infrastructure.Access.masking-profile.json"));
        services.AddSingleton(new Erp.Kernel.Contracts.Itg.PortableExportAreas(Generated.HrmDataAreas.All)); // S1.74d3: a copy of all data names areas
        services.TryAddScoped<VaultAccess>(); // the document expiry report asks the vault which papers the caller may see (the API host registers it with the vault; the worker needs it for exports)
        services.TryAddTransient<NamedRows>(); // each report service remembers the names it showed itself
        services.AddScoped<HrReportService>();
        services.TryAddScoped<ReportFiles>(); // G35: names and the company's own time in the files of the attendance, leave, task and recruitment reports
        services.AddScoped<IHrReportService>(sp => sp.GetRequiredService<HrReportService>());
        services.AddScoped<IHrDashboardService>(sp => sp.GetRequiredService<HrReportService>());
        foreach (var code in HrReportCodes.All)
        {
            services.AddScoped<IExportRowReader>(sp => new HrReportExportReader(sp, code));
        }

        services.TryAddSingleton(new Executive.ExecutiveIndicatorRegistry(ExecutiveManifest)); // S1.69c: the executive indicators as data
        services.AddScoped<IExecutiveDashboard, Executive.ExecutiveIndicatorService>();
        services.AddScoped<IReportCloneService, ReportCloneService>(); // S1.69d item 20: a standard report cloned into the person's own saved view (RPT-03)
        services.AddScoped<IMobileReportService, MobileReportService>(); // S1.69d: the administrators' mobile reports of 13A.3
        foreach (var code in Erp.Kernel.Contracts.Sync.MobileAdminReportCodes.All)
        {
            services.AddScoped<IExportRowReader>(sp => new MobileReportExportReader(sp, code));
        }

        services.AddScoped<IAllowanceReportService, Compensation.AllowanceReportService>(); // S1.44a item 4: allowances and perquisites report and its export (both hosts)
        services.AddScoped<IExportRowReader, Compensation.AllowanceExportReader>();
        services.AddScoped<IExportRowReader, Relations.Helpdesk.HelpdeskExportReader>(); // S1.72c R-1560: the helpdesk report's export (both hosts)
        return services;
    }

    private static string Embedded(string name)
    {
        using var stream = typeof(HrReportServices).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException(name + " is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
