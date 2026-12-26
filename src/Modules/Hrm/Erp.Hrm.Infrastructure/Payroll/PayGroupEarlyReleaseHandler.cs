using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Access;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>A held change of a pay group's early salary switch: the group, its company and whether early runs may be made.</summary>
internal sealed record PayGroupEarlyReleasePlan(Guid GroupId, Guid CompanyId, bool Enabled);

/// <summary>
/// Switches early salary release on or off for a pay group when a second person approves it (slice S1.82a Build item 1; CR-201, R-2099; FR-XM-32: the kernel refuses the requester). The approver needs
/// <c>hrm.pay.change.approve</c> and the group inside their data scope; a change that is already in place is refused, because the request no longer describes anything.
/// </summary>
internal sealed class PayGroupEarlyReleaseHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor, IFieldEncryptorProvider keys) : IHeldChangeHandler
{
    public const string Changed = "errors.hrm.pay.early.switch_changed";

    public string Kind => PayHeldChanges.EarlyReleaseKind;

    public string ApprovePermission => PayPermissions.ChangeApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan)
        {
            return false;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var group = await db.Set<PayGroup>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == plan.GroupId && g.CompanyId == plan.CompanyId, cancellationToken).ConfigureAwait(false);
        return group is not null && await scope.AllowsActionAsync(group, PayGroupAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        RunAsync(change, transaction, apply: false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        RunAsync(change, transaction, apply: true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(transaction);
        if (await ReadAsync(change, ct).ConfigureAwait(false) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        if (apply)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_groups where id = {plan.GroupId} for update", ct).ConfigureAwait(false);
        }

        var group = await db.Set<PayGroup>().FirstOrDefaultAsync(g => g.Id == plan.GroupId && g.CompanyId == plan.CompanyId && !g.IsDeleted, ct).ConfigureAwait(false);
        if (group is null)
        {
            return new HeldChangeProblem("errors.data.not_found");
        }

        if (group.EarlyReleaseEnabled == plan.Enabled)
        {
            return new HeldChangeProblem(Changed);
        }

        if (!apply)
        {
            return null;
        }

        group.EarlyReleaseEnabled = plan.Enabled;
        EmploymentApplier.Bump(group, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var group = await db.Set<PayGroup>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == plan.GroupId, cancellationToken).ConfigureAwait(false);
        var subject = group?.NameI18n.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => $"{group.Code} {p.Value.GetString()}", StringComparer.Ordinal);
        return new HeldChangeDescription(subject, [new HeldChangeDetail(plan.Enabled ? "hrm.pay.change.detail.early_release_on" : "hrm.pay.change.detail.early_release_off", "text", Text: group?.Code)]);
    }

    private async Task<PayGroupEarlyReleasePlan?> ReadAsync(HeldChange change, CancellationToken ct) =>
        PayHeldChanges.Open<PayGroupEarlyReleasePlan>(await keys.GetAsync(ct).ConfigureAwait(false), change.Payload);
}
