using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Checklists;

/// <summary>
/// Makes the onboarding checklist when someone is hired (slice S1.25a Build item 2; FR-HRM-ONB-01): consumer <c>hrm.checklist_hire</c> of the event <c>hrm.employee_hired</c>, once per event in the
/// dispatcher's transaction, from the first template whose applies rule matches (no matching template: no checklist, HR starts one by hand), unless the company's setting
/// <c>hrm.onb.auto_create</c> is off. The anchor is the joining date. A rehire gets a checklist of its own (a new employment).
/// </summary>
public sealed class ChecklistHireConsumer(IServiceProvider services, IClock clock) : IEventConsumer
{
    public string Name => ChecklistEvents.HireConsumer;

    public bool Accepts(string eventType) => eventType == EmploymentEvents.EmployeeHired;

    public async Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var employmentId = message.Payload.GetProperty("employmentId").GetGuid();
        var actor = message.Headers.ValueKind == JsonValueKind.Object && message.Headers.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.String && Guid.TryParse(a.GetString(), out var g) ? g : Guid.Empty;
        await using var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || employment.Status is not ("pre_joining" or "active"))
        {
            return;
        }

        var settings = services.GetRequiredService<ISettings>();
        var enabled = await settings.GetAsync(Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmOnbAutoCreate, new SettingContext(employment.CompanyId, null), cancellationToken).ConfigureAwait(false);
        if (enabled.Value.ValueKind == JsonValueKind.False)
        {
            return;
        }

        var now = clock.UtcNow;
        var applier = new EmploymentApplier(db, settings, PolicyResolver.For(db, services));
        var today = await applier.TodayAsync(employment.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var launcher = new ChecklistLauncher(db, applier, services.GetRequiredService<IRoleDirectory>(), services.GetRequiredService<IOrgStructure>());
        var result = await launcher.LaunchAsync(employment, ChecklistStatuses.Onboarding, null, null, employment.JoiningDate, today, now, actor, transaction, cancellationToken).ConfigureAwait(false);
        if (result.Checklist is not null)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
