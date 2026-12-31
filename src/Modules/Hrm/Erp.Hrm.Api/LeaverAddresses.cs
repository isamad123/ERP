using Erp.BuildingBlocks.Contracts.Api;
using Microsoft.AspNetCore.Builder;

namespace Erp.Hrm.Api;

/// <summary>The HR addresses a person who left still reaches with the limited sign-in (gap part G24, R-3861): their own settlement, payslips and tax certificates. Every other address refuses them by itself.</summary>
internal static class LeaverAddresses
{
    /// <summary>Opens an address to leavers. The address must answer only the caller's own things to somebody who holds no more than <c>LeaverRights</c>; the test <c>LeaverAccessTests</c> keeps the list.</summary>
    public static RouteHandlerBuilder OpenToLeavers(this RouteHandlerBuilder endpoint) => endpoint.WithMetadata(new OpenToLeaversMetadata());
}
