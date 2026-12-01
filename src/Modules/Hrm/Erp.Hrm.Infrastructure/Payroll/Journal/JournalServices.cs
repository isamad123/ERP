using Erp.Hrm.Application.Payroll;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Journal;

/// <summary>Registration of the payroll journal export (slice S1.45): the consumer of the financial events (both hosts) and the service of the endpoints.</summary>
public static class JournalServices
{
    /// <summary>The consumer that raises accounting events; the worker host needs it (the API host registers it too: tests dispatch in-process).</summary>
    public static IServiceCollection AddHrmJournalWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IEventConsumer, PayJournalConsumer>();
        return services;
    }

    public static IServiceCollection AddHrmJournal(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IPayJournalService, PayJournalService>();
        return services.AddHrmJournalWorker();
    }
}
