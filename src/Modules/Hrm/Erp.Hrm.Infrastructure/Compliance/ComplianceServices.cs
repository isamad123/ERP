using Erp.Hrm.Application.Compliance;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>Registration of the compliance calendar and registers (slice S1.46a).</summary>
public static class ComplianceServices
{
    /// <summary>The services of the endpoints, the proof-file owner, the register exports and the pack handler (the API host).</summary>
    public static IServiceCollection AddHrmCompliance(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IComplianceService, ComplianceService>();
        services.AddScoped<IReturnTemplateService, ReturnTemplateService>();
        services.AddSingleton<Kernel.Contracts.Packs.IPackObjectHandler, ReturnTemplatePackHandler>();
        services.AddScoped<Kernel.Contracts.Documents.IAttachmentOwner, ComplianceFileOwner>();
        services.AddScoped<Kernel.Contracts.Packs.IPackTakeGuard, ReturnTemplatePackTakeGuard>();
        return services.AddHrmComplianceExports();
    }

    /// <summary>Both generic registers as exportable lists (both hosts: the worker makes the file).</summary>
    public static IServiceCollection AddHrmComplianceExports(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IRegisterService, RegisterService>();
        foreach (var kind in ComplianceRules.RegisterKinds)
        {
            services.AddScoped<Kernel.Contracts.Itg.IExportRowReader>(sp => new RegisterExportReader(sp, kind));
        }

        return services;
    }

    /// <summary>The daily job (the worker host).</summary>
    public static IServiceCollection AddHrmComplianceWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IJobHandler, ComplianceDailyJob>();
        return services;
    }
}
