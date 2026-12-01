using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Kernel.Infrastructure.Itg.Journal;

/// <summary>Registers the posting stub and the journal export service (slice S1.45); both hosts call it.</summary>
public static class JournalRegistration
{
    public static IServiceCollection AddKernelJournals(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<ExportFiles>();
        services.TryAddScoped<AccountingEventStore>();
        services.TryAddScoped<IAccountingEvents>(sp => sp.GetRequiredService<AccountingEventStore>());
        services.TryAddScoped<IJournalExports, JournalExportService>();
        return services;
    }
}
