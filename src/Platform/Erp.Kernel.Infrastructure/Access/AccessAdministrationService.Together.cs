using System.Data.Common;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// Approving several gifts of one kind in one step (G28, R-3455; line B111). Every request is decided by <see cref="ApproveAsync"/> itself, one after the other, each in a transaction of its own: nobody's own request or
/// gain, companies, what the approver holds and segregation of duties are asked for each on the state the ones before it left. A refused one stops nobody else and is named in the answer.
/// </summary>
public sealed partial class AccessAdministrationService
{
    public const string TogetherKinds = "errors.maker_checker.together_kinds";
    public const string TogetherCount = "errors.maker_checker.together_count";
    public const string TogetherFailed = "errors.maker_checker.together_failed";

    /// <summary>What may be approved together: a role given to a person, a role given to a group, a person joining a group.</summary>
    public static IReadOnlyList<string> Gifts { get; } = [AccessChange.Assign, AccessChange.AssignGroup, AccessChange.AddMember];

    public async Task<TogetherResult> ApproveTogetherAsync(IReadOnlyList<Guid>? requestIds, int? confirmedCount, string? reason, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(AccessControlPermissions.ApproveChanges, cancellationToken).ConfigureAwait(false))
        {
            return TogetherResult.Refuse(AccessOutcome.Forbidden, Forbidden);
        }

        Guid[] ids = [.. (requestIds ?? []).Distinct()];
        if (ids.Length is 0 or > PendingMaxItems || confirmedCount != ids.Length)
        {
            return TogetherResult.Refuse(AccessOutcome.Invalid, TogetherCount);
        }

        await using (var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false))
        await using (var command = IdentityDb.Command(c, null, "select distinct action_type from iam.maker_checker_requests where id = any($1)", (object)ids))
        {
            var kinds = await AccessDb.TextsAsync(command, cancellationToken).ConfigureAwait(false);
            if (kinds.Count > 1 || kinds.Except(Gifts, StringComparer.Ordinal).Any())
            {
                return TogetherResult.Refuse(AccessOutcome.Invalid, TogetherKinds);
            }
        }

        var results = new List<TogetherItem>(ids.Length);
        foreach (var id in ids)
        {
            try
            {
                var one = await ApproveAsync(id, reason, cancellationToken).ConfigureAwait(false);
                results.Add(one.Outcome == AccessOutcome.Done ? new TogetherItem(id, "approved", null, one.Sod)
                    : new TogetherItem(id, "refused", one.Outcome == AccessOutcome.NotFound ? "errors.data.not_found" : one.Error ?? InvalidRequest, one.Sod));
            }
            catch (DbException)
            {
                results.Add(new TogetherItem(id, "failed", TogetherFailed, [])); // the database gave no answer for this one: the page reads the list again
            }
        }

        return new TogetherResult(AccessOutcome.Done, null, results);
    }
}
