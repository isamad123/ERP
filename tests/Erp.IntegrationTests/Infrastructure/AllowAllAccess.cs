using Erp.BuildingBlocks.Application.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Infrastructure;

/// <summary>
/// Allow-all access doubles: every permission granted, every row visible, every field editable. The tenant-isolation
/// suite (S1.04) keeps them so its calls reach the data; with the real engine every probe would be a trivial 403.
/// Tests of access control itself use the real engine (slice S1.06).
/// </summary>
public static class AllowAllAccess
{
    public static IServiceCollection UseAllowAllAccess(this IServiceCollection services)
    {
        services.RemoveAll<IPermissionChecker>();
        services.AddSingleton<IPermissionChecker, AllowAll>();
        services.RemoveAll<IDataScopeFilter>();
        services.AddSingleton<IDataScopeFilter, AllRows>();
        services.RemoveAll<IFieldAccess>();
        services.AddSingleton<IFieldAccess, AllFields>();
        services.RemoveAll<ICallerAccess>();
        services.AddSingleton<ICallerAccess, AllowAll>();
        services.RemoveAll<ICallerRoles>();
        services.AddSingleton<ICallerRoles, LineManager>();
        services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, ActsElsewhere.Filter>();
        return services;
    }

    /// <summary>The caller acts as the shipped line manager with every row in scope (S1.81b).</summary>
    public sealed class LineManager : ICallerRoles
    {
        public ValueTask<IReadOnlyList<CallerRole<T>>> GrantingAsync<T>(ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
            where T : class => ValueTask.FromResult<IReadOnlyList<CallerRole<T>>>(ActsElsewhere.Refuses(target.Resource + "." + action, target.Resource == target.ScopeResource) ? [] : [new CallerRole<T>("line_manager", null)]);
    }

    public sealed class AllowAll : IPermissionChecker, ICallerAccess
    {
        public ValueTask<bool> HasPermissionAsync(string permission, CancellationToken cancellationToken) => ValueTask.FromResult(true);

        public ValueTask<bool> HoldsAsync(string permission, CancellationToken cancellationToken) => ValueTask.FromResult(true);

        public ValueTask<bool> CoversReachAsync(string permission, Guid? companyId, string? scopeKind, string? scopeDefinition, CancellationToken cancellationToken) => ValueTask.FromResult(!ActsElsewhere.Refuses(permission, reading: true));

        public ValueTask<bool> CoversReachAsync(string permission, Guid? companyId, string? scopeKind, string? scopeDefinition, IReadOnlyCollection<FieldReach> fields, CancellationToken cancellationToken) => ValueTask.FromResult(!ActsElsewhere.Refuses(permission, reading: true));

        public ValueTask<bool> CoversCompanyAsync(string permission, Guid? companyId, CancellationToken cancellationToken) => ValueTask.FromResult(!ActsElsewhere.Refuses(permission, reading: true));
    }

    public sealed class AllRows : IDataScopeFilter
    {
        public ValueTask<IQueryable<T>> ApplyAsync<T>(IQueryable<T> query, ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
            where T : class => ValueTask.FromResult(ActsElsewhere.Refuses(target.Resource + "." + action, target.Resource == target.ScopeResource) ? query.Where(_ => false) : query);

        public ValueTask<bool> AllowsAsync<T>(T row, ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
            where T : class => ValueTask.FromResult(!ActsElsewhere.Refuses(target.Resource + "." + action, target.Resource == target.ScopeResource));
    }

    public sealed class AllFields : IFieldAccess
    {
        public ValueTask<FieldAccessMap> ForAsync(FieldCatalog catalog, string action, Guid? companyId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(FieldAccessMap.Unrestricted(catalog));

        public ValueTask<FieldAccessPlan<T>> PlanAsync<T>(FieldCatalog catalog, ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
            where T : class => ValueTask.FromResult(FieldAccessPlans.Same<T>(FieldAccessMap.Unrestricted(catalog)));

        public ValueTask<FieldAccessMap?> ForEveryRowGrantedAsync(FieldCatalog catalog, bool isScoped, string permission, string scopeResource, CancellationToken cancellationToken) =>
            ValueTask.FromResult<FieldAccessMap?>(FieldAccessMap.Unrestricted(catalog));

        public ValueTask<FieldAccessMap> ForEveryRowAsync(FieldCatalog catalog, bool isScoped, string action, Guid? companyId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(FieldAccessMap.Unrestricted(catalog));
    }
}

/// <summary>Test double of the access log (slice S1.07) for hosts without a customer database: keeps the calls in memory.</summary>
public sealed class RecordingAccessLog : ISensitiveAccessLog
{
    public System.Collections.Concurrent.ConcurrentQueue<(string Resource, Guid? EntityId, IReadOnlyList<string> Fields, string Action, int Rows)> Calls { get; } = new();

    public Task RecordAsync(string resource, Guid? entityId, IReadOnlyList<string> fields, string action, int rowCount, CancellationToken cancellationToken)
    {
        Calls.Enqueue((resource, entityId, fields, action, rowCount));
        return Task.CompletedTask;
    }
}

/// <summary>
/// The doubles of one request answer for a caller who may read every record, and whose other rights, and the right named in the header <see cref="Header"/>, cover other records only
/// (slice S1.84c, R-2601): the right is held, but not for the rows or the company it is asked for.
/// </summary>
public static class ActsElsewhere
{
    public const string Header = "X-Test-Acts-Elsewhere";

    private static readonly AsyncLocal<string?> Current = new();

    private static readonly AsyncLocal<string?> Asking = new();

    /// <summary>Sends with the header on every client made inside: the caller's right (this permission) covers other companies.</summary>
    public static async Task<T> AsAsync<T>(string permission, Func<Task<T>> send)
    {
        Asking.Value = permission; // ends with this method: an async-local value never flows back to the caller
        return await send();
    }

    /// <summary>Marks a client made inside <see cref="AsAsync{T}"/>.</summary>
    public static void Mark(HttpClient client)
    {
        if (Asking.Value is { } permission)
        {
            client.DefaultRequestHeaders.Add(Header, permission);
        }
    }

    /// <param name="permission">The permission whose reach is asked.</param>
    /// <param name="reading">False when a right of another resource is asked for these rows, which is never plain reading.</param>
    public static bool Refuses(string permission, bool reading) =>
        Current.Value is { } named && (!reading || permission == named || !permission.EndsWith(".read", StringComparison.Ordinal));

    /// <summary>Takes the header into the request's flow, in front of the application.</summary>
    public sealed class Filter : Microsoft.AspNetCore.Hosting.IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
        {
            app.Use((context, rest) =>
            {
                Current.Value = context.Request.Headers.TryGetValue(Header, out var value) ? value.ToString() : null;
                return rest(context);
            });
            next(app);
        };
    }
}
