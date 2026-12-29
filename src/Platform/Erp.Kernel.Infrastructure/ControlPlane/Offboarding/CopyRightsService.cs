using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.Kernel.Infrastructure.ControlPlane.Offboarding;

/// <inheritdoc cref="ICopyRights"/>
public sealed class CopyRightsService(ICustomerClosing closing, IAssignmentService roles, IMakerCheckerService held, ITenantConnectionProvider tenant, IPermissionChecker permissions, ICallerAccess access, IClock clock) : ICopyRights
{
    public async Task<CopyRights> GetAsync(CancellationToken cancellationToken)
    {
        await RequireClosedAsync(cancellationToken).ConfigureAwait(false);
        var pending = await held.PendingAsync(AccessChange.Assign, cancellationToken).ConfigureAwait(false);
        CopyRoleWaiting Of(ChangeRequestView c, bool mine) => new(c.Id, c.RequestedByName, c.Subject, c.Details.FirstOrDefault(d => d.Names is not null)?.Names, c.Reason, mine, !mine && c.CanApprove, mine ? null : c.ApproveProblem);
        var waiting = pending.ToDecide.Select(c => Of(c, false)).Concat(pending.Mine.Select(c => Of(c, true))).ToList();
        if (!await permissions.HasPermissionAsync(AccessControlPermissions.AssignRoles, cancellationToken).ConfigureAwait(false) || !await access.CoversCompanyAsync(AccessControlPermissions.AssignRoles, null, cancellationToken).ConfigureAwait(false))
        {
            return new CopyRights(false, [], waiting);
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var all = await ApiClientService.ReadAsync(c, null, "select id, name_i18n::text from iam.roles where is_active and not is_deleted order by source = 'tenant', lower(code) limit 500",
            r => new CopyRole(r.GetGuid(0), JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(1))!), cancellationToken).ConfigureAwait(false);
        return new CopyRights(true, all, waiting);
    }

    public async Task<AccessResult> GiveAsync(string? user, Guid? roleId, string? reason, CancellationToken cancellationToken)
    {
        await RequireClosedAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        // A user name never equals somebody else's e-mail address, so one typed word names one person. Who is not found is refused as any unknown user.
        var userId = await IdentityDb.ScalarAsync<Guid?>(c, null, $"select id from iam.users u where (lower(username) = lower($1) or lower(email) = lower($1)) and status = 'active' and not is_deleted and not is_system and {AccountEnd.OpenSql("u", "$2")}",
            cancellationToken, user?.Trim() ?? string.Empty, await AccountEnd.TodayAsync(c, null, clock.UtcNow, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        return await roles.AssignAsync(userId, roleId, null, null, null, reason, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccessResult> ApproveAsync(Guid requestId, string? reason, CancellationToken cancellationToken)
    {
        await RequireClosedAsync(cancellationToken).ConfigureAwait(false);
        var pending = await held.PendingAsync(AccessChange.Assign, cancellationToken).ConfigureAwait(false);
        return pending.ToDecide.Concat(pending.Mine).Any(c => c.Id == requestId) ? await held.ApproveAsync(requestId, reason, cancellationToken).ConfigureAwait(false) : AccessResult.NotFound;
    }

    private async Task RequireClosedAsync(CancellationToken ct)
    {
        if (await closing.GetAsync(ct).ConfigureAwait(false) is not { Closed: true, CanState: true })
        {
            throw new PortableExportException("errors.portable_export.not_closed", 409);
        }
    }
}
