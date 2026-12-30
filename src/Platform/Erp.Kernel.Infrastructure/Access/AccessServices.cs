using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Contracts.Access;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>Registers the access engine (slice S1.06) as the permission checker, data-scope filter and field access of a request.</summary>
public static class AccessServices
{
    public static IServiceCollection AddKernelAccess(this IServiceCollection services)
    {
        services.AddScoped<IPhoneFieldClosure, PhoneFieldClosure>(); // R-3190
        services.AddSingleton<HiddenPayInterceptor>();
        services.AddSingleton(new Contracts.Access.LeaverPermissions("kernel", [Contracts.Identity.IdentityPermissions.SelfManage])); // G24 (R-3861): the page's own frame asks it
        services.AddScoped<AccessEngine>();
        services.TryAddScoped<Jobs.JobRunContext>(); // S1.11a: unbound in requests; a job run binds its actor (R-009)
        services.AddScoped<IPermissionChecker>(sp => sp.GetRequiredService<AccessEngine>());
        services.AddScoped<IDataScopeFilter>(sp => sp.GetRequiredService<AccessEngine>());
        services.AddScoped<IFieldAccess>(sp => sp.GetRequiredService<AccessEngine>());
        services.AddScoped<ICallerAccess>(sp => sp.GetRequiredService<AccessEngine>());
        services.AddScoped<ICallerRoles>(sp => sp.GetRequiredService<AccessEngine>()); // S1.81b
        services.TryAddScoped<IWorkforceDirectory, NoWorkforce>();
        services.AddScoped<IHeldChanges, HeldChangeService>(); // modules' changes held for a second person (S1.20a)
        return services;
    }
}

/// <summary>Used when the HR module is not installed: nobody has a team or a department, so those scopes match nothing.</summary>
internal sealed class NoWorkforce : IWorkforceDirectory
{
    public Task<WorkforcePosition> PositionOfUserAsync(Guid userId, DateOnly asOf, CancellationToken cancellationToken) => Task.FromResult(WorkforcePosition.None);

    public Task<IReadOnlyList<Guid>> DirectReportsAsync(IReadOnlyCollection<Guid> managerEmploymentIds, DateOnly asOf, CancellationToken cancellationToken) => Empty();

    public Task<IReadOnlyList<Guid>> InOrgUnitsAsync(IReadOnlyCollection<Guid> orgUnitIds, DateOnly asOf, CancellationToken cancellationToken) => Empty();

    public Task<IReadOnlyList<Guid>> InBranchesAsync(IReadOnlyCollection<Guid> branchIds, DateOnly asOf, CancellationToken cancellationToken) => Empty();

    public Task<IReadOnlyList<Guid>> InCompaniesAsync(IReadOnlyCollection<Guid> companyIds, CancellationToken cancellationToken) => Empty();

    public Task<IReadOnlyList<Guid>> PersonsOfAsync(IReadOnlyCollection<Guid> employmentIds, CancellationToken cancellationToken) => Empty();

    private static Task<IReadOnlyList<Guid>> Empty() => Task.FromResult<IReadOnlyList<Guid>>([]);
}
