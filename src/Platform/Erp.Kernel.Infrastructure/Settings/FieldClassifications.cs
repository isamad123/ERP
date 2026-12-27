using System.Data.Common;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Settings;

/// <summary>
/// Administrators' field classes (FR-ADM-SEC-05; slice S1.74a, R-1266). A class is given to a field of a resource the host knows, standard or custom, only where
/// <see cref="FieldClassOverlay.MayGive"/> allows it (no class yet, or personal raised to restricted), so a class from the data design is never removed or lowered
/// and no field is opened to a role that could not see it before. Giving a class tightens and applies at once (the settings snapshot carries it to every host);
/// ending one loosens and is held for a second person (kind <see cref="EndKind"/>). Rows are never changed or deleted (database rule <c>ck_field_classifications_fixed</c>).
/// A class counts for the whole customer: every right is asked for all companies (S1.98).
/// </summary>
public sealed class FieldClassificationService(
    ITenantConnectionProvider tenant,
    ITenantContext context,
    IClock clock,
    ICurrentActor actor,
    ICallerAccess caller,
    ResourceCatalog resources,
    IHeldChanges held,
    SettingsCache cache) : IFieldClassifications
{
    public const string EndKind = "cfg.field_classification.end";
    public const string Given = "cfg.field_class_given";
    public const string Ended = "cfg.field_class_ended";
    private const string Aggregate = "cfg.field_classification";

    public async Task<IReadOnlyList<FieldClassificationView>?> ListAsync(CancellationToken cancellationToken)
    {
        if (!await caller.CoversCompanyAsync(SecurityAdminPermissions.ClassificationsRead, null, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await ApiClientService.ReadAsync(c, null, """
            select f.id, f.resource_type, f.field_key, f.field_class, f.reason, f.created_at, f.created_by, f.ended_at,
                   (select r.id from iam.maker_checker_requests r where r.action_type = $1 and r.status = 'pending' and r.subject_id = f.id limit 1)
            from cfg.field_classifications f order by f.ended_at is not null, f.resource_type, f.field_key, f.created_at desc
            """, r => new FieldClassificationView(r.GetGuid(0), r.GetString(1), r.GetString(2), DesignClass(r.GetString(1), r.GetString(2)), r.GetString(3), r.GetString(4),
                r.GetFieldValue<DateTimeOffset>(5), r.GetGuid(6), r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetGuid(8)),
            cancellationToken, EndKind).ConfigureAwait(false);
    }

    public async Task<AccessResult> AddAsync(FieldClassificationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await caller.CoversCompanyAsync(SecurityAdminPermissions.ClassificationsManage, null, cancellationToken).ConfigureAwait(false))
        {
            return AccessResult.Forbidden("errors.access.forbidden");
        }

        var resource = request.Resource?.Trim() ?? string.Empty;
        var key = request.FieldKey?.Trim() ?? string.Empty;
        var given = request.FieldClass?.Trim() ?? string.Empty;
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 500)
        {
            return AccessResult.Invalid("errors.field_classes.reason_required");
        }

        if (resources.Find(resource) is not { } target)
        {
            return AccessResult.Invalid("errors.field_classes.field_unknown");
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        string? design;
        if (key.StartsWith(FieldAccessMap.CustomPrefix, StringComparison.Ordinal))
        {
            // Review S1.74a1 M2: a custom field's values travel in one column, so the access log and the export approval cannot follow a class given to one of them yet;
            // a class that would only seem to work is refused instead of stored.
            return AccessResult.Invalid("errors.field_classes.custom_not_supported");
        }

        if (target.Fields.DesignFields.FirstOrDefault(f => f.Key == key && !f.IsCustom) is { } field)
        {
            design = field.FieldClass;
        }
        else
        {
            return AccessResult.Invalid("errors.field_classes.field_unknown");
        }

        if (!FieldClassOverlay.MayGive(design, given))
        {
            return AccessResult.Invalid("errors.field_classes.not_tighter");
        }

        if (await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from cfg.field_classifications where resource_type = $1 and field_key = $2 and ended_at is null)",
                cancellationToken, resource, key).ConfigureAwait(false))
        {
            return AccessResult.Conflict("errors.field_classes.already_classed");
        }

        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        var by = actor.UserId;
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into cfg.field_classifications (id, resource_type, field_key, field_class, reason, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, $7, $6, $7)
            """, cancellationToken, id, resource, key, given, reason, now, by).ConfigureAwait(false);
        await AccessDb.RaiseAsync(c, tx, Given, Aggregate, id, by, now, new { resource, field = key, field_class = given, design_class = design, reason }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        cache.Invalidate(context.TenantCode);
        return AccessResult.Done(id);
    }

    public async Task<AccessResult> EndAsync(Guid id, string? reason, CancellationToken cancellationToken)
    {
        if (!await caller.CoversCompanyAsync(SecurityAdminPermissions.ClassificationsManage, null, cancellationToken).ConfigureAwait(false))
        {
            return AccessResult.Forbidden("errors.access.forbidden");
        }

        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500)
        {
            return AccessResult.Invalid("errors.field_classes.reason_required");
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var state = await IdentityDb.ScalarAsync<string?>(c, tx, "select case when ended_at is null then 'active' else 'ended' end from cfg.field_classifications where id = $1 for update",
            cancellationToken, id).ConfigureAwait(false);
        if (state is null)
        {
            return AccessResult.NotFound;
        }

        if (state == "ended")
        {
            return AccessResult.Conflict("errors.field_classes.ended");
        }

        if (await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.maker_checker_requests where action_type = $1 and status = 'pending' and subject_id = $2)",
                cancellationToken, EndKind, id).ConfigureAwait(false))
        {
            return AccessResult.Conflict("errors.field_classes.end_pending");
        }

        var request = await held.SubmitAsync(new HeldChangeRequest(EndKind, "cfg.field_classifications", id, new JsonObject { ["id"] = id.ToString() }.ToJsonString(), reason.Trim()), tx, cancellationToken)
            .ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Pending(request);
    }

    private string? DesignClass(string resource, string key) =>
        resources.Find(resource)?.Fields.DesignFields.FirstOrDefault(f => f.Key == key && !f.IsCustom)?.FieldClass;
}

/// <summary>
/// The second person's approval of ending a field class (FR-ADM-SEC-05, R-1266): the class stops applying on every host within one refresh interval. The kernel's
/// approval refuses the person who asked (FR-XM-32); the approver needs <see cref="SecurityAdminPermissions.ClassificationsManage"/>.
/// </summary>
public sealed class FieldClassificationEndHandler(IServiceProvider services) : IHeldChangeHandler, Access.ICustomerWideHeldChange
{
    public string Kind => FieldClassificationService.EndKind;

    public string ApprovePermission => SecurityAdminPermissions.ClassificationsManage;

    // It belongs to the whole customer: somebody else must be able to decide it for all companies (R-2980).
    Task<IReadOnlyList<string>?> Access.ICustomerWideHeldChange.NeededForAllCompaniesAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>?>([ApprovePermission]);

    // It belongs to the whole customer, so only an approver for all companies sees or decides it (S1.94, R-2860).
    public Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        services.GetRequiredService<ICallerAccess>().CoversCompanyAsync(ApprovePermission, null, cancellationToken).AsTask();

    public async Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        await ActiveAsync(change, transaction, cancellationToken).ConfigureAwait(false) is null ? new HeldChangeProblem("errors.field_classes.ended") : null;

    public async Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ActiveAsync(change, transaction, cancellationToken).ConfigureAwait(false) is not { } row)
        {
            return new HeldChangeProblem("errors.field_classes.ended");
        }

        var tx = (NpgsqlTransaction)transaction;
        var now = services.GetRequiredService<IClock>().UtcNow;
        var by = services.GetRequiredService<ICurrentActor>().UserId;
        await IdentityDb.ExecuteAsync(tx.Connection!, tx, "update cfg.field_classifications set ended_at = $2, ended_by = $3, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1",
            cancellationToken, row.Id, now, by).ConfigureAwait(false);
        await AccessDb.RaiseAsync(tx.Connection!, tx, FieldClassificationService.Ended, "cfg.field_classification", row.Id, by, now,
            new { resource = row.Resource, field = row.Key, field_class = row.Class, requested_by = change.RequestedBy, reason = change.Reason }, cancellationToken).ConfigureAwait(false);
        services.GetRequiredService<SettingsCache>().Invalidate(services.GetRequiredService<ITenantContext>().TenantCode);
        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var found = await ActiveAsync(change, transaction, cancellationToken).ConfigureAwait(false);
        var details = new List<HeldChangeDetail>();
        if (found is { } row)
        {
            details.Add(new HeldChangeDetail("fieldClasses.held.field", "text", Text: row.Resource + "." + row.Key));
            details.Add(new HeldChangeDetail("fieldClasses.held.class", "key", Text: "fieldClasses.class." + row.Class));
        }

        return new HeldChangeDescription(found is { } r ? new Dictionary<string, string> { ["en"] = r.Resource + "." + r.Key, ["ur"] = r.Resource + "." + r.Key } : null, details);
    }

    private static async Task<(Guid Id, string Resource, string Key, string Class)?> ActiveAsync(HeldChange change, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        var tx = (NpgsqlTransaction)transaction;
        if (JsonNode.Parse(change.Payload)?["id"]?.GetValue<string>() is not { } text || !Guid.TryParse(text, out var id))
        {
            return null;
        }

        var rows = await ApiClientService.ReadAsync(tx.Connection!, tx, "select id, resource_type, field_key, field_class from cfg.field_classifications where id = $1 and ended_at is null",
            r => (r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3)), ct, id).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }
}
