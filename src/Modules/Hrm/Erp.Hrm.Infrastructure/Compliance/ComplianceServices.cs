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
        services.AddScoped<IComplianceRiskService, ComplianceRiskService>(); // S1.75c the compliance risk dashboard
        services.AddScoped<IReturnTemplateService, ReturnTemplateService>();
        services.AddScoped<IReturnObjectCatalogue, ReturnObjectCatalogue>(); // R-582: the read-only list of loaded return and certificate objects
        services.AddSingleton<Kernel.Contracts.Packs.IPackObjectHandler, ReturnTemplatePackHandler>();
        services.AddScoped<Kernel.Contracts.Documents.IAttachmentOwner, ComplianceFileOwner>();
        services.AddScoped<Kernel.Contracts.Packs.IPackTakeGuard, ReturnTemplatePackTakeGuard>();
        services.AddScoped<IReturnService, Returns.ReturnService>(); // S1.46b returns over locked runs
        services.AddScoped<ITaxCertificateService, Returns.TaxCertificateService>(); // S1.46b annual tax statements and certificates
        return services.AddHrmComplianceExports();
    }

    /// <summary>Both generic registers as exportable lists (both hosts: the worker makes the file).</summary>
    public static IServiceCollection AddHrmComplianceExports(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IRegisterService, RegisterService>();
        services.AddHrmReturnsCore();
        foreach (var kind in ComplianceRules.RegisterKinds)
        {
            services.AddScoped<Kernel.Contracts.Itg.IExportRowReader>(sp => new RegisterExportReader(sp, kind));
        }

        return services;
    }

    /// <summary>The generator, template data, file owner and access of returns and certificates (both hosts: the worker makes the certificates, the API makes the returns and serves the files; S1.46b).</summary>
    public static IServiceCollection AddHrmReturnsCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<Returns.ReturnFiles>();
        services.AddScoped<Returns.ReturnAccess>();
        services.AddScoped<Returns.TaxCertificateGenerator>();
        services.AddScoped<Kernel.Contracts.Documents.IAttachmentOwner, Returns.StatutoryReturnFileOwner>();
        services.AddScoped<Kernel.Contracts.Documents.ITemplateDataProvider, Returns.ReturnTemplateData>();
        return services;
    }

    /// <summary>The daily job (the worker host).</summary>
    public static IServiceCollection AddHrmComplianceWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IJobHandler, ComplianceDailyJob>();
        services.AddSingleton<IJobHandler, Returns.TaxCertificateJob>(); // S1.46b tax certificates of a tax year
        return services;
    }
}
