using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Api.Identity;

/// <summary>
/// The phone check of pay for the kernel's own addresses (R-2680; the HR module has its <c>DeviceGate</c>): an address that may answer a person's pay asks it before it runs. A browser passes untouched; the
/// address's own permission and field rules apply after it.
/// </summary>
public static class PayGate
{
    public static RouteHandlerBuilder RequirePayGate(this RouteHandlerBuilder endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return endpoint.WithMetadata(new DeviceGateMetadata(MobileCodes.PayFunction)).AddEndpointFilter(async (context, next) =>
            await WithoutPermissionAsync(context.HttpContext).ConfigureAwait(false)
                ? await next(context).ConfigureAwait(false)
                : await RefusalAsync(context.HttpContext).ConfigureAwait(false) ?? await next(context).ConfigureAwait(false));
    }

    /// <summary>
    /// The same check decided per request (R-2698, R-3190), for all addresses of the application: what an address answers is pay from the moment the customer says so, and neither the generator nor a page written
    /// by hand can know that. Without a class of the customer's own nothing is looked up. Three parts:
    /// a generated address asks when its table holds pay with the classes in force (one that asks by its design does so itself); an address that shows a table without asking its field rules
    /// (<see cref="PlainTablesMetadata"/>) asks when the customer made a field of that table pay; everywhere else the field rules leave the value out (<see cref="IPhoneFieldClosure"/>), and a change that is refused
    /// because of it asks the phone for the check, not for a right the person already has.
    /// For every caller, a browser's included, an address that shows a table without asking its field rules then leaves out what the caller may not read (<see cref="PlainAnswers"/>, R-3202).
    /// </summary>
    public static RouteGroupBuilder AskWherePayIsClassed(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (FieldClassOverlay.Current is not { IsEmpty: false } classes || http.GetEndpoint() is not { Metadata: { } metadata } endpoint)
            {
                return await next(context).ConfigureAwait(false);
            }

            if (metadata.GetMetadata<DeviceGateMetadata>() is null)
            {
                var asks = metadata.GetMetadata<GeneratedEndpointMetadata>() is { } generated
                    ? await HoldsPayAsync(http, generated.Resource, generated.Permission).ConfigureAwait(false)
                    : metadata.GetMetadata<PlainTablesMetadata>() is { } plain && plain.Tables.Any(t => classes.PayKeys(t.Table).Any(t.Shows));
                if (asks && await RefusalAsync(http).ConfigureAwait(false) is { } refused)
                {
                    return refused;
                }
            }

            var plainly = await PlainAnswers.OfAsync(context, classes, http.RequestAborted).ConfigureAwait(false);
            var phone = http.RequestServices.GetRequiredService<IPhoneFieldClosure>();
            if (plainly is not null)
            {
                foreach (var (table, keys) in plainly.NotTyped)
                {
                    phone.LeftOut[table] = keys;
                }
            }

            phone.Deciding = endpoint is RouteEndpoint { RoutePattern.RawText: { } route } && Decisions.Any(d => route.StartsWith(d, StringComparison.Ordinal));
            try
            {
                var answer = await next(context).ConfigureAwait(false);
                return phone.Closed && answer is IValueHttpResult { Value: ProblemDetails { Title: FieldShaping.NotEditable } }
                    ? await RefusalAsync(http).ConfigureAwait(false) ?? answer
                    : plainly is null ? answer : await plainly.ApplyAsync(http, answer).ConfigureAwait(false);
            }
            catch (HiddenPayChangedException)
            {
                if (await RefusalAsync(http).ConfigureAwait(false) is { } refused)
                {
                    return refused;
                }

                if (plainly?.NotTyped.Count > 0)
                {
                    return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: FieldShaping.NotEditable); // R-3202
                }

                throw;
            }
        });
    }

    /// <summary>For addresses written by hand that answer one table whole: the check when that table holds pay with the classes in force.</summary>
    public static RouteGroupBuilder AskWherePayIsClassed(this RouteGroupBuilder group, string resource)
    {
        ArgumentNullException.ThrowIfNull(group);
        return group.AddEndpointFilter(async (context, next) =>
            FieldClassOverlay.Current is { IsEmpty: false } && context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<AccessEndpointMetadata>() is { } hand
                && await HoldsPayAsync(context.HttpContext, resource, hand.Permission).ConfigureAwait(false) && await RefusalAsync(context.HttpContext).ConfigureAwait(false) is { } refused
                ? refused
                : await next(context).ConfigureAwait(false));
    }

    /// <summary>Addresses that decide what another person asked for.</summary>
    private static readonly string[] Decisions = ["/api/wf/", "/api/iam/maker-checker-requests"];

    /// <summary>Whether the table holds pay now and the caller has the right to it: without the right the address gives its ordinary refusal, whatever the phone's state.</summary>
    private static async Task<bool> HoldsPayAsync(HttpContext http, string table, string permission) =>
        http.RequestServices.GetRequiredService<ResourceCatalog>().Find(table) is { HoldsPay: true }
        && await http.RequestServices.GetRequiredService<IPermissionChecker>().HasPermissionAsync(permission, http.RequestAborted).ConfigureAwait(false);

    /// <summary>
    /// A generated address asks exactly the permission of its metadata, so a caller without it goes on to the ordinary refusal, whatever the phone's state (as in the HR module's <c>DeviceGate</c>). At a
    /// hand-written address the phone check always comes first.
    /// </summary>
    private static async Task<bool> WithoutPermissionAsync(HttpContext http) =>
        http.GetEndpoint()?.Metadata.GetMetadata<GeneratedEndpointMetadata>() is { } generated
        && !await http.RequestServices.GetRequiredService<IPermissionChecker>().HasPermissionAsync(generated.Permission, http.RequestAborted).ConfigureAwait(false);

    /// <summary>The refusal of a phone that has not passed the check, or null.</summary>
    internal static async Task<IResult?> RefusalAsync(HttpContext http) =>
        await http.RequestServices.GetRequiredService<IDeviceSessionGate>().CheckAsync(MobileCodes.PayFunction, http.RequestAborted).ConfigureAwait(false) is { Allowed: false } refused
            ? Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: refused.ErrorKey, extensions: new Dictionary<string, object?> { ["function"] = MobileCodes.PayFunction }) : null;
}
