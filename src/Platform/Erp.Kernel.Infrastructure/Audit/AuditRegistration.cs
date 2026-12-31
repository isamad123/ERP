using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Infrastructure.Audit;

/// <summary>Registers the audit services of slice S1.07 (the host adds its <see cref="IAuditContext"/>).</summary>
public static class AuditRegistration
{
    /// <summary>The change-log writer, tamper recorder, access log, subject keys and the audit queries.</summary>
    public static IServiceCollection AddKernelAudit(this IServiceCollection services, IEnumerable<AuditedTable> tables)
    {
        services.AddSingleton(new AuditCatalog(tables));
        services.AddSingleton<ChangeAuditInterceptor>();
        services.AddSingleton<AuditTamperInterceptor>();
        services.AddScoped<ISensitiveAccessLog, SensitiveAccessLog>();
        services.AddScoped<SubjectKeyService>();
        services.AddScoped<Erp.Kernel.Contracts.Privacy.ISubjectAuditKeys, SubjectAuditKeys>();
        services.AddScoped<Erp.Kernel.Contracts.Privacy.IOutboundErasure, OutboundErasure>();
        services.AddScoped<Erp.Kernel.Contracts.Privacy.IRequestErasure, RequestErasure>();
        services.AddScoped<Erp.Kernel.Contracts.Privacy.IOutboundMessageLog, OutboundMessageLog>();
        services.AddScoped<Erp.Kernel.Contracts.Privacy.IPersonalDataSource, KernelPersonalData>(); // S1.53a: the kernel's part of a person's data (GHR-05)
        services.AddScoped<Contracts.Audit.IAuditEvents, AuditEventWriter>(); // modules' business events (S1.20a)
        services.AddScoped<Contracts.Audit.IExceptionLog, ExceptionLog>(); // G7 (R-3766): the overridden rules, for the audit page and for a module's own report
        services.AddScoped<Application.Audit.IExceptionReport, ExceptionReport>();
        services.AddScoped<AuditArchives>();
        services.AddScoped<Application.Audit.IAuditArchives>(sp => sp.GetRequiredService<AuditArchives>()); // S1.74a (FR-KRN-AUD-05): archive files of old months, their verification and the guarded drop
        return services;
    }

    /// <summary>Every save of the context writes its change-log entries in the same transaction (build item 1).</summary>
    public static DbContextOptionsBuilder UseErpAudit(this DbContextOptionsBuilder options, IServiceProvider services) =>
        options.AddInterceptors(services.GetRequiredService<ChangeAuditInterceptor>(), services.GetRequiredService<AuditTamperInterceptor>());
}
