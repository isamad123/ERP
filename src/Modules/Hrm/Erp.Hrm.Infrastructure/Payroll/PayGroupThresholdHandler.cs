using System.Data.Common;
using System.Globalization;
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

/// <summary>A held change of a pay group's approval threshold: the group, its company, the threshold when it was asked for and the one asked for (null clears it).</summary>
internal sealed record PayGroupThresholdPlan(Guid GroupId, Guid CompanyId, decimal? Before, decimal? Threshold);

/// <summary>
/// Applies a held change of a pay group's approval threshold when a second person approves it (slice S1.38a review finding 1; FR-HRM-PAY-13, FR-XM-32: the
/// threshold decides whether a run needs two approvers, so one person never changes it alone; the kernel refuses the requester). The approver needs
/// <c>hrm.pay.change.approve</c>, the group inside their data scope and sight of the salary-class threshold; the change is refused when the threshold was
/// changed in between (the request no longer describes what it replaces).
/// </summary>
internal sealed class PayGroupThresholdHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor, IFieldAccess fields, IFieldEncryptorProvider keys) : IHeldChangeHandler
{
    public const string Changed = "errors.hrm.pay.threshold_changed";

    public string Kind => PayHeldChanges.ThresholdKind;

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

        // The second person decides on an amount, so they must be able to see it (GHR-06).
        var map = await fields.ForAsync(PayGroupAccess.Fields, "read", plan.CompanyId, ct).ConfigureAwait(false);
        if (map.Of("approval_threshold") < FieldAccessLevel.ReadOnly)
        {
            return new HeldChangeProblem(PayHeldChanges.ApproverCannotSee, Forbidden: true);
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

        if (group.ApprovalThreshold != plan.Before)
        {
            return new HeldChangeProblem(Changed);
        }

        if (!apply)
        {
            return null;
        }

        group.ApprovalThreshold = plan.Threshold;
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
        var map = await fields.ForAsync(PayGroupAccess.Fields, "read", plan.CompanyId, cancellationToken).ConfigureAwait(false);
        if (map.Of("approval_threshold") < FieldAccessLevel.ReadOnly)
        {
            return new HeldChangeDescription(subject, []); // the amounts only for someone who may see them (GHR-06)
        }

        static string Amount(decimal? value) => value?.ToString("0.####", CultureInfo.InvariantCulture) ?? "–";
        return new HeldChangeDescription(subject,
        [
            new HeldChangeDetail("hrm.pay.change.detail.threshold_before", "text", Text: Amount(plan.Before)),
            new HeldChangeDetail("hrm.pay.change.detail.threshold_after", "text", Text: Amount(plan.Threshold)),
        ],
        Shown: [new HeldChangeShown("hrm.pay_groups", plan.GroupId, ["approval_threshold"])]);
    }

    private async Task<PayGroupThresholdPlan?> ReadAsync(HeldChange change, CancellationToken ct) =>
        PayHeldChanges.Open<PayGroupThresholdPlan>(await keys.GetAsync(ct).ConfigureAwait(false), change.Payload);
}
