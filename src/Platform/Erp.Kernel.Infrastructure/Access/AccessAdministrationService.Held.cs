using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// Held changes of business modules (slice S1.20a, CR-076 S1.20a detail d): a module stores a change as a maker-checker request
/// through <see cref="IHeldChanges"/> and registers an <see cref="IHeldChangeHandler"/> for its kind. Approving and rejecting go
/// through the same endpoints and rules as the kernel's own requests (pending, not expired, never by the person who asked:
/// FR-KRN-IAM-14, FR-XM-32); the permission needed is the handler's, and the handler checks and applies the change in the
/// approval's transaction.
/// </summary>
public sealed partial class AccessAdministrationService
{
    private List<IHeldChangeHandler> HeldHandlers => services.GetServices<IHeldChangeHandler>().ToList();

    private IHeldChangeHandler? HandlerOf(string kind) => HeldHandlers.FirstOrDefault(h => string.Equals(h.Kind, kind, StringComparison.Ordinal));

    /// <summary>The handler of the request's kind when it is a module's held change; null for the kernel's own kinds.</summary>
    private async Task<IHeldChangeHandler?> HeldHandlerOfRequestAsync(Guid requestId, CancellationToken ct)
    {
        if (HeldHandlers.Count == 0)
        {
            return null;
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, ct).ConfigureAwait(false);
        var kind = await IdentityDb.ScalarAsync<string>(c, null, "select action_type from iam.maker_checker_requests where id = $1", ct, requestId).ConfigureAwait(false);
        return kind is null ? null : HandlerOf(kind);
    }

    /// <summary>Whether the person deciding is the one who asked, by whatever account of theirs (FR-XM-32; X4, R-3890).</summary>
    private async Task<bool> IsRequesterAsync(Guid requester, Guid by, DbTransaction tx, CancellationToken ct) =>
        requester == by || (services.GetService<IPersonAccounts>() is { } people && (await people.OfUsersAsync([requester], tx, ct).ConfigureAwait(false)).Contains(by));

    private Task<AccessResult> DecideHeldAsync(IHeldChangeHandler handler, Guid requestId, string? reason, bool approve, CancellationToken cancellationToken) =>
        RunAsync(handler.ApprovePermission, async (c, tx, now, by) =>
        {
            if (!approve && string.IsNullOrWhiteSpace(reason))
            {
                return AccessResult.Invalid(ReasonRequired);
            }

            if (await LockRequestAsync(c, tx, requestId, cancellationToken).ConfigureAwait(false) is not { } request || request.ActionType != handler.Kind)
            {
                return AccessResult.NotFound;
            }

            if (request.Status != "pending")
            {
                return AccessResult.Invalid(request.Status == "expired" ? Expired : NotPending);
            }

            if (await IsRequesterAsync(request.RequestedBy, by, tx, cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.Forbidden(OwnRequest); // nobody decides their own request (FR-XM-32; also a database check)
            }

            var requestReason = await IdentityDb.ScalarAsync<string>(c, tx, "select reason from iam.maker_checker_requests where id = $1", cancellationToken, requestId).ConfigureAwait(false);
            var change = new HeldChange(requestId, request.ActionType, request.RequestedBy, request.Payload, requestReason);
            if (!await handler.VisibleAsync(change, tx, cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.NotFound; // its records are outside the decider's data scope (review S1.20a finding 2)
            }

            // Slice S1.63c (R-831): approving a module's held change is a decision the document-scope rules apply to.
            if (approve && await SodApprovalAsync(c, tx, by, request.ActionType, request.SubjectId, cancellationToken).ConfigureAwait(false) is { } conflict)
            {
                return conflict;
            }

            if (await (approve ? handler.ApplyAsync(change, tx, cancellationToken) : handler.CheckRejectAsync(change, tx, cancellationToken)).ConfigureAwait(false) is { } problem)
            {
                return problem.Forbidden ? AccessResult.Forbidden(problem.ErrorKey) : AccessResult.Invalid(problem.ErrorKey);
            }

            var told = await handler.ToldAsync(change, tx, cancellationToken).ConfigureAwait(false);
            await IdentityDb.ExecuteAsync(c, tx, """
                update iam.maker_checker_requests set status = $5, decided_by = $2, decided_at = $3, reason = coalesce($4, reason), updated_at = $3, updated_by = $2,
                    row_version = row_version + 1 where id = $1
                """, cancellationToken, requestId, by, now, reason, approve ? "approved" : "rejected").ConfigureAwait(false);
            await AccessDb.RaiseAsync(c, tx, approve ? AccessEvents.ChangeApproved : AccessEvents.ChangeRejected, "iam.maker_checker_request", requestId, by, now,
                new { action = request.ActionType, requested_by = request.RequestedBy, told, told_as = told == request.RequestedBy ? "requester" : "subject", reason }, cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(requestId);
        }, cancellationToken);

    /// <summary>The module kinds the caller may decide (holds the handler's permission), and every module kind.</summary>
    private async Task<(string[] Decidable, string[] All)> HeldKindsAsync(CancellationToken ct)
    {
        var decidable = new List<string>();
        foreach (var handler in HeldHandlers)
        {
            if (await permissions.HasPermissionAsync(handler.ApprovePermission, ct).ConfigureAwait(false))
            {
                decidable.Add(handler.Kind);
            }
        }

        return ([.. decidable], [.. HeldHandlers.Select(h => h.Kind)]);
    }

    /// <summary>
    /// A module's pending request in the inbox: described by its handler, with the refusal approving would give now; null when the
    /// caller may not see it (its records are outside their scope; their own requests are always shown). A handler that fails
    /// on one request leaves the others listed: its work is rolled back to a savepoint and the request is shown as not decidable
    /// now (review S1.20a finding 11).
    /// </summary>
    private static async Task<(IReadOnlyDictionary<string, string>? Subject, IReadOnlyList<ChangeDetail> Details, string? Problem, Guid? VersionId, IReadOnlyList<HeldChangeShown> Shown)?> DescribeHeldAsync(
        IHeldChangeHandler handler, NpgsqlTransaction tx, Guid id, string kind, Guid by, string payload, string? reason, bool own, CancellationToken ct)
    {
        var change = new HeldChange(id, kind, by, payload, reason);
        await tx.SaveAsync("held_change", ct).ConfigureAwait(false);
        try
        {
            if (!own && !await handler.VisibleAsync(change, tx, ct).ConfigureAwait(false))
            {
                return null;
            }

            var description = await handler.DescribeAsync(change, tx, ct).ConfigureAwait(false);
            var details = description.Details.Select(d => new ChangeDetail(d.Label, d.Type, d.Text, d.Date, d.Names, d.Items)).ToList();
            var problem = own ? OwnRequest : (await handler.CheckAsync(change, tx, ct).ConfigureAwait(false))?.ErrorKey;
            return (description.Subject, details, problem, description.VersionId, description.Shown ?? []);
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or System.Text.Json.JsonException or System.Data.Common.DbException)
        {
            await tx.RollbackAsync("held_change", ct).ConfigureAwait(false);
            return (null, [], InvalidRequest, null, []);
        }
    }
}

/// <summary>Stores a module's change as a pending maker-checker request in the module's transaction (<see cref="IHeldChanges"/>).</summary>
internal sealed class HeldChangeService(IClock clock, ICurrentActor actor, IEnumerable<IHeldChangeHandler> handlers, Erp.BuildingBlocks.Application.Tenancy.ITenantConnectionProvider tenant) : IHeldChanges
{
    /// <summary>What this service submitted, with the database's number of that transaction (the driver uses its objects again): only there may the content still change.</summary>
    private readonly Dictionary<Guid, string> _submitted = [];

    public async Task<IReadOnlyList<HeldChange>> ContentAsync(string kind, Guid subjectId, CancellationToken cancellationToken)
    {
        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await Notifications.NotificationConsumer.ReadAsync(c, null,
            """
            select r.id, r.action_type, r.requested_by, r.payload::text, r.reason, r.created_at, r.status, case when r.status = 'expired' then r.updated_at end
            from iam.maker_checker_requests r
            where r.action_type = $1 and r.subject_id = $2
              and (r.status in ('pending', 'expired')
                   or exists (select 1 from iam.maker_checker_requests e where e.action_type = $1 and e.subject_id = $2 and e.status = 'expired' and e.updated_at < r.created_at))
            order by r.created_at, r.id
            """,
            r => new HeldChange(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetFieldValue<DateTimeOffset>(5), r.GetString(6),
                r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7)), cancellationToken, kind, subjectId).ConfigureAwait(false);
    }

    public async Task<bool> AmendAsync(Guid requestId, string payload, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        var tx = (NpgsqlTransaction)transaction;
        return _submitted.TryGetValue(requestId, out var submittedIn)
            && await IdentityDb.ScalarAsync<Guid?>(tx.Connection!, tx, "update iam.maker_checker_requests set payload = $2 where id = $1 and status = 'pending' and pg_current_xact_id()::text = $3 returning id",
                cancellationToken, requestId, new JsonPayload(payload), submittedIn).ConfigureAwait(false) is not null;
    }

    public async Task<bool> WithdrawAsync(IReadOnlyCollection<string> kinds, Guid requestId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        var now = clock.UtcNow;
        var by = actor.UserId;
        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var kind = await IdentityDb.ScalarAsync<string>(c, tx, """
            update iam.maker_checker_requests set status = 'withdrawn', updated_at = $3, updated_by = $2, row_version = row_version + 1
            where id = $1 and requested_by = $2 and status in ('pending', 'expired') and action_type = any($4) returning action_type
            """, cancellationToken, requestId, by, now, kinds.ToArray()).ConfigureAwait(false);
        if (kind is null)
        {
            return false;
        }

        await AccessDb.RaiseAsync(c, tx, AccessEvents.ChangeWithdrawn, "iam.maker_checker_request", requestId, by, now, new { action = kind }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<PendingHeldChange>> PendingAsync(string kind, Guid subjectId, CancellationToken cancellationToken)
    {
        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var me = actor.UserId;
        return await Notifications.NotificationConsumer.ReadAsync(c, null,
            "select id, created_at, requested_by from iam.maker_checker_requests where action_type = $1 and subject_id = $2 and status = 'pending' order by created_at, id",
            r => new PendingHeldChange(r.GetGuid(0), r.GetFieldValue<DateTimeOffset>(1), r.GetGuid(2) == me), cancellationToken, kind, subjectId).ConfigureAwait(false);
    }

    public async Task<Guid> SubmitAsync(HeldChangeRequest request, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var handler = handlers.FirstOrDefault(h => string.Equals(h.Kind, request.Kind, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"No held-change handler is registered for {request.Kind}.");

        var tx = (NpgsqlTransaction)transaction;
        var c = tx.Connection ?? throw new InvalidOperationException("The transaction has no connection.");
        var now = clock.UtcNow;
        var by = actor.UserId;
        var id = Guid.CreateVersion7(now);
        if (handler is ICustomerWideHeldChange wide
            && await wide.NeededForAllCompaniesAsync(new HeldChange(id, request.Kind, by, request.Payload, request.Reason), tx, cancellationToken).ConfigureAwait(false) is { } needed
            && (await SecondPerson.OthersAsync(c, tx, by, needed, [], now, cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            throw new NobodyElseDecidesException(SecondPerson.Missing); // nothing is stored: the caller's transaction ends without a commit (R-2980)
        }

        var submittedIn = await IdentityDb.ScalarAsync<string>(c, tx, """
            insert into iam.maker_checker_requests (id, action_type, subject_type, subject_id, payload, requested_by, status, reason, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, 'pending', $7, $8, $6, $8, $6) returning pg_current_xact_id()::text
            """, cancellationToken, id, request.Kind, request.SubjectType, request.SubjectId, new JsonPayload(request.Payload), by, request.Reason, now).ConfigureAwait(false);
        await AccessDb.RaiseAsync(c, tx, AccessEvents.ChangeRequested, "iam.maker_checker_request", id, by, now,
            new { action = request.Kind, subject_type = request.SubjectType, subject_id = request.SubjectId }, cancellationToken).ConfigureAwait(false);
        _submitted[id] = submittedIn!;
        return id;
    }

    public async Task EndAsync(Guid requestId, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        var tx = (NpgsqlTransaction)transaction;
        var c = tx.Connection ?? throw new InvalidOperationException("The transaction has no connection.");
        await IdentityDb.ExecuteAsync(c, tx, "update iam.maker_checker_requests set status = 'expired', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status = 'pending'",
            cancellationToken, requestId, clock.UtcNow, actor.UserId).ConfigureAwait(false);
    }

    public async Task<HeldChangeRecord?> LatestAsync(string kind, Guid subjectId, CancellationToken cancellationToken, System.Data.Common.DbTransaction? transaction = null, Guid? requestedBy = null)
    {
        if (transaction is NpgsqlTransaction { Connection: { } shared } tx)
        {
            return await ReadLatestAsync(shared, tx, kind, subjectId, requestedBy, cancellationToken).ConfigureAwait(false);
        }

        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadLatestAsync(c, null, kind, subjectId, requestedBy, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HeldChangeRecord?> ReadLatestAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string kind, Guid subjectId, Guid? requestedBy, CancellationToken cancellationToken)
    {
        var days = await AccessDb.SettingIntAsync(c, tx, IdentitySettings.MakerCheckerExpiryDays, 7, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        return (await Notifications.NotificationConsumer.ReadAsync(c, tx, """
            select id, requested_by, status, created_at, decided_at, reason, payload::text from iam.maker_checker_requests
            where action_type = $1 and subject_id = $2 and ($3::uuid is null or requested_by = $3) order by created_at desc, (status = 'pending') desc, id desc limit 1
            """, r =>
            {
                var expires = r.GetFieldValue<DateTimeOffset>(3).AddDays(days);
                var status = r.GetString(2);
                return new HeldChangeRecord(r.GetGuid(0), r.GetGuid(1), status == "pending" && expires <= now ? "expired" : status, r.GetFieldValue<DateTimeOffset>(3), expires,
                    r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6));
            }, cancellationToken, kind, subjectId, requestedBy).ConfigureAwait(false)).FirstOrDefault();
    }

    public async Task<bool> WithdrawAsync(string kind, Guid subjectId, Guid requestId, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        var tx = (NpgsqlTransaction)transaction;
        var c = tx.Connection ?? throw new InvalidOperationException("The transaction has no connection.");
        var now = clock.UtcNow;
        var by = actor.UserId;
        var days = await AccessDb.SettingIntAsync(c, tx, IdentitySettings.MakerCheckerExpiryDays, 7, cancellationToken).ConfigureAwait(false);
        // The update waits for a decision under way on the same row and then finds it decided.
        await using var command = IdentityDb.Command(c, tx, """
            update iam.maker_checker_requests set status = 'withdrawn', updated_at = $5, updated_by = $4, row_version = row_version + 1
            where id = $1 and action_type = $2 and subject_id = $3 and requested_by = $4 and status = 'pending' and created_at > $6
            returning id
            """, requestId, kind, subjectId, by, now, now.AddDays(-days));
        if ((await AccessDb.IdsAsync(command, cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            return false;
        }

        await AccessDb.RaiseAsync(c, tx, AccessEvents.ChangeWithdrawn, "iam.maker_checker_request", requestId, by, now, new { action = kind, subject_id = subjectId, requested_by = by }, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
