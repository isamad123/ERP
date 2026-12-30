using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Metadata;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// The own fields of an employment, changed on the web (gap part G16, B84; R-3848, R-3853): a hire from a file or a transfer cannot send them, so HR fills them here. The right to
/// hire in the record's scope, field security per field, the customer's definitions (a compulsory one is demanded), never on an employment of one's own.
/// </summary>
internal sealed partial class EmploymentService
{
    public const string OwnCustom = "errors.hrm.employment.own_fields";

    public async Task<PeopleResult> ChangeCustomAsync(Guid employmentId, EmploymentCustomRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await HasAsync(EmploymentPermissions.EmploymentsCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await ReadableAsync(employmentId, cancellationToken).ConfigureAwait(false) is not { } seen
            || !await scope.AllowsActionAsync(seen, EmploymentAccess.Scope, EmploymentPermissions.EmploymentsCreate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnEmployment.IsAsync(db, seen, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(OwnCustom);
        }

        if (request.RowVersion is not { } expected)
        {
            return Field("rowVersion", RowVersionRequired);
        }

        if (request.Custom is null)
        {
            return Field("custom", Required);
        }

        return await InTransactionAsync(async () =>
        {
            var row = await db.Set<Employment>().FirstAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
            // Employments have no "update" action of their own: the roles that cover the row decide what may be written, as for every other employment write.
            var plan = await fields.PlanAsync(EmploymentAccess.Fields, EmploymentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
            var map = (await plan.ResolveAsync([row], Source, cancellationToken).ConfigureAwait(false))[0];
            var denied = new List<string>();
            var values = FieldShaping.MergeCustom(request.Custom, row.Custom, map, denied);
            if (denied.Count > 0)
            {
                return NotEditable(denied);
            }

            await using var check = await customFields.CheckAsync(
                new CustomWrite("hrm.employments", row.Id, row.CompanyId, values, row.Custom, key => map.CanEdit(FieldAccessMap.CustomPrefix + key), true), cancellationToken).ConfigureAwait(false);
            if (check.Errors.Count > 0)
            {
                return PeopleResult.Fields(check.Errors.ToDictionary(e => e.Key, e => new[] { e.Value }, StringComparer.Ordinal));
            }

            Touch(row, expected);
            row.Custom = check.Values;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, rowVersion = row.RowVersion });
        }, cancellationToken).ConfigureAwait(false);
    }
}
