using Erp.Kernel.Contracts.Access;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Api.Access;

/// <summary>
/// The approval permission of every kind of held change this host serves. The menu asks for it every minute for every signed-in person, and the kinds are fixed when the host starts, so the handlers
/// (about thirty, each with its services) are made once for it and not at every request (review S1.86 L7).
/// </summary>
public sealed class HeldChangePermissions
{
    private IReadOnlyList<string>? _codes;

    internal IReadOnlyList<string> Of(IServiceProvider request) =>
        _codes ??= [.. request.GetServices<IHeldChangeHandler>().Select(h => h.ApprovePermission).Distinct(StringComparer.Ordinal)];
}
