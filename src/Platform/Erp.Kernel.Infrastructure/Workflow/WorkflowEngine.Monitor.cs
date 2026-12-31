using System.Data.Common;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Application.Generated.Wf;
using Erp.Kernel.Application.Workflow;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Workflow;
using Erp.Kernel.Domain.Generated.Wf;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Workflow;

/// <summary>
/// Administration of requests (slice S1.10 build item 9, ruling Q13; FR-ADM-USR-03, FR-XM-29). What an administrator sees
/// and changes follows <see cref="WorkflowCoverage"/>: <c>wf.workflow_instances.read</c> for the monitor (own requests for
/// a requester, the covered companies for an administrator), <c>wf.workflow_instances.cancel</c> to cancel and
/// <c>wf.workflow_tasks.reassign</c> to reassign, both for covered companies only.
/// </summary>
public sealed partial class WorkflowEngine
{
    public const int MonitorMaxItems = 500;

    public async Task<IReadOnlyList<MonitorItem>> RequestsAsync(MonitorQuery query, CancellationToken cancellationToken)
    {
        query ??= new MonitorQuery();
        string[] statuses = query.Status is { } one ? [one] : ["running", "returned"];
        if (statuses.Any(s => s is not ("running" or "returned" or "approved" or "rejected" or "cancelled" or "failed")))
        {
            throw new WorkflowException("errors.workflow.status_invalid");
        }

        var limit = Math.Clamp(query.Limit ?? 200, 1, MonitorMaxItems);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new WorkflowWork(c, tx, clock.UtcNow, actor.UserId);
        var coverage = await WorkflowCoverage.ForAsync(work, work.Actor, WorkflowPermissions.RequestsRead, cancellationToken).ConfigureAwait(false);
        var types = (await LicensedTypesAsync(cancellationToken).ConfigureAwait(false)).Select(t => t.Code).ToArray();

        var sql = new StringBuilder("""
            select i.id, i.company_id, i.version_id, i.document_type, i.document_id, i.requester_user_id, i.subject_user_ids, i.started_at, i.completed_at, i.context::text, i.status, i.row_version,
                   (select count(*)::int from wf.workflow_tasks t where t.instance_id = i.id and t.status = 'pending'),
                   exists (select 1 from wf.workflow_tasks t where t.instance_id = i.id and t.status = 'pending' and t.due_at <= $5),
                   exists (select 1 from wf.workflow_tasks t where t.instance_id = i.id and t.status = 'pending' and t.assignee_user_id is null and t.assignee_role_id is null)
            from wf.workflow_instances i
            where i.status = any($1) and i.document_type = any($2)
              and ($3 or i.company_id = any($4) or ($6 and i.requester_user_id = $7))
              and not (i.document_type = any($8) and $7 = any(i.subject_user_ids) and i.requester_user_id <> $7)
            """);
        var values = new List<object?> { statuses, types, coverage.AllCompanies, coverage.Companies.ToArray(), work.Now, coverage.Own, work.Actor,
            catalog.All.Where(t => !t.TellSubjects).Select(t => t.Code).ToArray() }; // $8: a request its subject is not told about is not shown to that subject either (R-1751)
        void Filter(string clause, object? value)
        {
            values.Add(value);
            sql.Append(" and ").Append(clause.Replace("@", "$" + values.Count, StringComparison.Ordinal));
        }

        if (query.DocumentType is { } type)
        {
            Filter("i.document_type = @", type);
        }

        if (query.CompanyId is { } company)
        {
            Filter("i.company_id = @", company);
        }

        if (query.After is { } after)
        {
            Filter("i.id < @", after);
        }

        if (query.Overdue is { } overdue)
        {
            sql.Append(overdue ? " and " : " and not ").Append("exists (select 1 from wf.workflow_tasks t where t.instance_id = i.id and t.status = 'pending' and t.due_at <= $5)");
        }

        if (query.CannotAssign is { } cannot)
        {
            sql.Append(cannot ? " and " : " and not ").Append("exists (select 1 from wf.workflow_tasks t where t.instance_id = i.id and t.status = 'pending' and t.assignee_user_id is null and t.assignee_role_id is null)");
        }

        values.Add(limit);
        sql.Append(" order by i.id desc limit $").Append(values.Count);

        var rows = new List<(InstanceRow Instance, int Open, bool Overdue, bool Cannot)>();
        await using (var command = work.Command(sql.ToString(), [.. values]))
        await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((new InstanceRow(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetGuid(4), r.GetGuid(5), r.GetFieldValue<Guid[]>(6),
                    r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8), r.GetString(9), r.GetString(10), r.GetInt64(11)),
                    r.GetInt32(12), r.GetBoolean(13), r.GetBoolean(14)));
            }
        }

        // S1.99: what an administrator needs at a glance. A confidential request names nobody (R-1209); who a request waits for is told to administrators of its company only, not to its requester here.
        var open = rows.Where(r => coverage.CoversCompany(r.Instance.CompanyId) && !(catalog.Find(r.Instance.DocumentType)?.Confidential ?? true)).Select(r => r.Instance.Id).ToArray();
        var waiting = await WaitingAsync(work, open, cancellationToken).ConfigureAwait(false);
        var requesters = await UserNamesAsync(work, [.. rows.Select(r => r.Instance.RequesterUserId).Distinct()], cancellationToken).ConfigureAwait(false);
        var cancels = await WorkflowCoverage.ForAsync(work, work.Actor, WorkflowPermissions.RequestsCancel, cancellationToken).ConfigureAwait(false);
        var passes = await WorkflowCoverage.ForAsync(work, work.Actor, WorkflowPermissions.TasksReassign, cancellationToken).ConfigureAwait(false);
        var items = new List<MonitorItem>();
        foreach (var row in rows)
        {
            if (await LoadAsync(work, row.Instance, cancellationToken).ConfigureAwait(false) is { } request)
            {
                var i = row.Instance;
                items.Add(new MonitorItem(i.Id, i.DocumentType, i.DocumentId, i.CompanyId, i.Status, request.Type.Confidential && i.RequesterUserId != work.Actor ? null : i.RequesterUserId, i.StartedAt, i.CompletedAt, Titles(request), Link(request),
                    row.Open, row.Overdue, row.Cannot, request.Type.Name, request.Type.Confidential ? null : requesters.GetValueOrDefault(i.RequesterUserId), request.Type.Confidential,
                    i.Status is "running" or "returned" && !request.Type.Confidential && cancels.CoversCompany(i.CompanyId) && !i.Excludes(work.Actor), waiting.GetValueOrDefault(i.Id),
                    i.Status == "running" && !request.Type.Confidential && passes.CoversCompany(i.CompanyId) && !i.Excludes(work.Actor)));
            }
        }

        return items;
    }

    /// <summary>The people and queues with an open task of these requests, and the tasks nobody could be found for.</summary>
    private static async Task<Dictionary<Guid, IReadOnlyList<WaitingFor>>> WaitingAsync(WorkflowWork work, Guid[] instances, CancellationToken ct)
    {
        var found = new List<(Guid Instance, WaitingFor Who)>();
        if (instances.Length == 0)
        {
            return [];
        }

        await using var command = work.Command("""
            select t.instance_id, u.display_name, case when u.id is null then r.name_i18n::text end, t.id
            from wf.workflow_tasks t left join iam.users u on u.id = t.assignee_user_id left join iam.roles r on r.id = t.assignee_role_id
            where t.instance_id = any($1) and t.status = 'pending'
            order by 1, 2, 3, 4
            """, instances);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            found.Add((reader.GetGuid(0), new WaitingFor(reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(2)), reader.GetGuid(3))));
        }

        return found.GroupBy(f => f.Instance).ToDictionary(g => g.Key, g => (IReadOnlyList<WaitingFor>)[.. g.Select(f => f.Who)]);
    }

    public async Task<RequestDetail?> RequestAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new WorkflowWork(c, tx, clock.UtcNow, actor.UserId);
        if (await work.InstanceAsync(instanceId, lockRow: false, cancellationToken).ConfigureAwait(false) is not { } instance
            || !(await WorkflowCoverage.ForAsync(work, work.Actor, WorkflowPermissions.RequestsRead, cancellationToken).ConfigureAwait(false)).Sees(instance.CompanyId, instance.RequesterUserId, work.Actor)
            || await LoadAsync(work, instance, cancellationToken).ConfigureAwait(false) is not { } request
            || (!request.Type.TellSubjects && instance.RequesterUserId != work.Actor && instance.SubjectUserIds.Contains(work.Actor)))
        {
            return null;
        }

        var tasks = (await work.TasksOfAsync(instance.Id, cancellationToken).ConfigureAwait(false)).Select(t => TaskView(request, t)).ToList();
        var history = await HistoryAsync(work, instance.Id, cancellationToken).ConfigureAwait(false);
        if (request.Type.Confidential && instance.RequesterUserId != work.Actor)
        {
            // S1.72a review H1 (BR-14): an administrator sees that a confidential request exists, its title, link and status,
            // never who it is about, its values, the people of its tasks, comments or history details.
            var empty = JsonSerializer.SerializeToElement(new Dictionary<string, string>());
            return new RequestDetail(InstanceView(request) with { RequesterUserId = null, Values = empty },
                [.. tasks.Select(t => t with { AssigneeUserId = null, AssigneeRoleId = null, ActingForUserId = null, ActedBy = null, Comment = null, InfoRequestedBy = null })],
                [.. history.Select(h => h with { ActorId = null, ActingForUserId = null, Details = empty, ActorName = null, ActingForName = null })]);
        }

        var withheld = await WithheldAsync(work, request, tasks, history, cancellationToken).ConfigureAwait(false);
        var view = await InstanceViewAsync(work, request, cancellationToken).ConfigureAwait(false);
        return withheld.Count == 0
            ? new RequestDetail(view, tasks, history)
            : new RequestDetail(view with { Values = Without(view.Values, withheld) }, tasks, [.. history.Select(h => h with { Details = WithoutValues(h.Details, withheld) })]);
    }

    /// <summary>
    /// The classed fields of the request the reader does not see (S1.84a, R-2283; R-614): none for its requester, the people it is about, whoever had a task of it, and a reader with a role that covers the
    /// request and shows its values (field <c>context</c>, class personal). Judged request by request: the employee role, which covers one's own requests, opens nothing else.
    /// </summary>
    private async Task<HashSet<string>> WithheldAsync(WorkflowWork work, Request request, IReadOnlyList<WorkflowTaskView> tasks, IReadOnlyList<WorkflowHistoryView> history, CancellationToken ct)
    {
        var mine = request.Type.Fields.Any(f => WorkflowCatalog.ClassOf(f) is not null) && await InMyInboxAsync(work, request.Instance.Id, ct).ConfigureAwait(false);
        var withheld = (await WithheldAmountsAsync(work, request, history, mine, ct).ConfigureAwait(false)).Withheld;
        withheld.UnionWith(await WithheldPersonalAsync(work, request, tasks, mine, ct).ConfigureAwait(false));
        return withheld;
    }

    /// <summary>
    /// The amounts of pay the reader does not see (class salary; S1.93, R-2841). Whoever the request waits for sees them while it is theirs to decide (<paramref name="mine"/>), because nobody can approve what
    /// they cannot see; the requester sees what they typed; everybody else only with the right the module asks for the very record, an earlier or later approver included. What is shown is logged first.
    /// <para>That says who may see an amount. Where they may see it is the phone check of pay (S1.74d, R-2684): a phone that has not passed it gets none of the amounts its owner would see, and the
    /// answer names them with the check to pass. A browser session is never asked.</para>
    /// <para>An answer repeats the values of every round in its history, so all of this holds for the earlier rounds too (R-2697): what the request leaves out now is left out of them for everybody, whichever its
    /// class, and a phone that is refused gets no amount of any round.</para>
    /// </summary>
    private async Task<(HashSet<string> Withheld, WorkflowPhoneCheck? Check)> WithheldAmountsAsync(
        WorkflowWork work, Request request, IReadOnlyList<WorkflowHistoryView> history, bool mine, CancellationToken ct)
    {
        var withheld = request.Instance.RouteOnlyValues().Keys.ToHashSet(StringComparer.Ordinal);
        var amounts = request.Type.Fields.Where(f => WorkflowCatalog.ClassOf(f) == WorkflowCatalog.SalaryClass).ToList();
        if (!mine && !await MayReadAmountsAsync(request, ct).ConfigureAwait(false))
        {
            var maker = request.Instance.RequesterUserId == work.Actor;
            withheld.UnionWith(amounts.Where(f => !(maker && f.Entered)).Select(f => f.Name));
        }

        // What this reader may see. The check does not wait for an amount to be there now: an earlier round may hold one.
        var open = amounts.Where(f => !withheld.Contains(f.Name)).ToList();
        var now = open.Where(f => request.Values.TryGetValue(f.Name, out var v) && Given(v)).ToList();
        if (open.Count > 0 && services?.GetService<IDeviceSessionGate>() is { } phone && await phone.CheckAsync(MobileCodes.PayFunction, ct).ConfigureAwait(false) is { Allowed: false } refused)
        {
            withheld.UnionWith(amounts.Select(f => f.Name));
            return (withheld, now.Count == 0 ? null : new WorkflowPhoneCheck(MobileCodes.PayFunction, refused.ErrorKey!, [.. now.Select(f => f.Label)]));
        }

        var shown = open.Where(f => now.Contains(f) || history.Any(h => h.Details.ValueKind == JsonValueKind.Object && h.Details.TryGetProperty("values", out var round) && round.ValueKind == JsonValueKind.Object
            && round.TryGetProperty(f.Name, out var v) && Given(v))).ToList();
        if (shown.Count > 0 && accessLog is not null)
        {
            await accessLog.RecordAsync("wf.workflow_instances", request.Instance.Id, [.. shown.Select(f => "context." + f.Name)], "view", 1, ct).ConfigureAwait(false);
        }

        return (withheld, null);
    }

    private static bool Given(JsonElement value) => value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private async Task<bool> MayReadAmountsAsync(Request request, CancellationToken ct)
    {
        var rule = services?.GetServices<IWorkflowAmountAccess>().SingleOrDefault(a => a.DocumentType == request.Type.Code);
        return rule is not null && await rule.MayReadAsync(request.Instance.DocumentId, ct).ConfigureAwait(false);
    }

    private async Task<HashSet<string>> WithheldPersonalAsync(WorkflowWork work, Request request, IReadOnlyList<WorkflowTaskView> tasks, bool mine, CancellationToken ct)
    {
        var classed = request.Type.Fields.Where(f => WorkflowCatalog.ClassOf(f) is not (null or WorkflowCatalog.SalaryClass)).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        var me = work.Actor;
        if (classed.Count == 0 || request.Instance.RequesterUserId == me || request.Instance.SubjectUserIds.Contains(me)
            || tasks.Any(t => t.AssigneeUserId == me || t.ActedBy == me || t.ActingForUserId == me)
            || mine)
        {
            return [];
        }

        if (fieldAccess is not null)
        {
            var plan = await fieldAccess.PlanAsync(WorkflowInstanceAccess.Fields, WorkflowInstanceAccess.Scope, "read", null, ct).ConfigureAwait(false);
            var row = new WorkflowInstance { Id = request.Instance.Id, CompanyId = request.Instance.CompanyId, RequesterUserId = request.Instance.RequesterUserId };
            if (plan.OfCovered(row).Of("context") >= FieldAccessLevel.ReadOnly)
            {
                if (accessLog is not null)
                {
                    await accessLog.RecordAsync("wf.workflow_instances", request.Instance.Id, ["context"], "view", 1, ct).ConfigureAwait(false); // somebody outside the request reads its personal values (review S1.84 L4)
                }

                return [];
            }
        }

        return classed;
    }

    /// <summary>Whether the request waits for me: a task of mine, of a role I hold, or of somebody I stand in for (review S1.84 N1).</summary>
    private async Task<bool> InMyInboxAsync(WorkflowWork work, Guid instanceId, CancellationToken ct)
    {
        var types = (await LicensedTypesAsync(ct).ConfigureAwait(false)).Select(t => t.Code).ToArray();
        return await work.ScalarAsync<bool>(Access.AccessSnapshot.AssignmentsCte + "select exists (select 1 from (" + InboxSql
            + ") q(id, step_key, assignee_user_id, assignee_role_id, created_at, due_at, waiting, instance_id, escalation_level, document_type) where q.instance_id = $8)",
            ct, [.. await InboxValuesAsync(work, types, ct).ConfigureAwait(false), instanceId]).ConfigureAwait(false);
    }

    private static JsonElement Without(JsonElement values, HashSet<string> withheld) => values.ValueKind != JsonValueKind.Object ? values
        : JsonSerializer.SerializeToElement(values.EnumerateObject().Where(v => !withheld.Contains(v.Name)).ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal));

    /// <summary>The entries "started" and "resubmitted" repeat the request's values.</summary>
    private static JsonElement WithoutValues(JsonElement details, HashSet<string> withheld) => details.ValueKind != JsonValueKind.Object || !details.TryGetProperty("values", out _) ? details
        : JsonSerializer.SerializeToElement(details.EnumerateObject().ToDictionary(d => d.Name, d => d.Name == "values" ? Without(d.Value, withheld) : d.Value, StringComparer.Ordinal));

    /// <summary>
    /// An administrator ends a running or returned request with a reason (ruling Q13): its open tasks close and the module
    /// hears <c>cancelled</c> in the same transaction. Not for one's own request (the requester withdraws it instead).
    /// </summary>
    public async Task<DecisionResult> CancelAsync(Guid instanceId, CancelRequest request, CancellationToken cancellationToken)
    {
        var reason = Trim(request?.Reason) ?? throw new WorkflowException("errors.workflow.reason_required");
        return await OnceMoreOnDeadlockAsync(() => CancelOnceAsync(instanceId, reason, cancellationToken)).ConfigureAwait(false);
    }

    private async Task<DecisionResult> CancelOnceAsync(Guid instanceId, string reason, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new WorkflowWork(c, tx, clock.UtcNow, actor.UserId);
        if (await work.InstanceAsync(instanceId, lockRow: true, cancellationToken).ConfigureAwait(false) is not { } instance
            || !(await WorkflowCoverage.ForAsync(work, work.Actor, WorkflowPermissions.RequestsCancel, cancellationToken).ConfigureAwait(false)).CoversCompany(instance.CompanyId)
            || await LoadAsync(work, instance, cancellationToken).ConfigureAwait(false) is not { } req)
        {
            throw new KeyNotFoundException(RequestNotFound);
        }

        if (instance.Status is not ("running" or "returned"))
        {
            throw new WorkflowException("errors.workflow.request_not_open");
        }

        if ((await WidenAsync(work, instance, cancellationToken).ConfigureAwait(false)).Excludes(work.Actor))
        {
            throw new WorkflowException("errors.workflow.own_request");
        }

        if (req.Type.Confidential)
        {
            throw new WorkflowException(ConfidentialRefused); // S1.72a review H1: only the requester's withdrawal ends it
        }

        var asked = await AskedAsync(work, req, await CloseOthersAsync(work, req, null, "cancelled", cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        await work.HistoryAsync(instance.Id, null, "cancelled", work.Actor, null, new { reason }, cancellationToken).ConfigureAwait(false);
        await CompleteAsync(work, req, WorkflowOutcomes.Cancelled, reason, null, cancellationToken, asked).ConfigureAwait(false);
        await work.FlushAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new DecisionResult(instance.Id, "cancelled", []);
    }

    /// <summary>
    /// A user's open tasks in the administrator's companies (ADM-USR-03): tasks assigned to them (including queue tasks they
    /// claimed). Tasks of document types the customer is not licensed for are counted by the FR-XM-29 query, not listed here.
    /// </summary>
    public async Task<IReadOnlyList<UserOpenTask>> OpenTasksOfAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new WorkflowWork(c, tx, clock.UtcNow, actor.UserId);
        var coverage = await WorkflowCoverage.ForAsync(work, work.Actor, WorkflowPermissions.TasksReassign, cancellationToken).ConfigureAwait(false);
        if (!coverage.AdministersAny || !await work.ScalarAsync<bool>("select exists (select 1 from iam.users where id = $1 and not is_system)", cancellationToken, userId).ConfigureAwait(false))
        {
            throw new KeyNotFoundException("errors.workflow.user_not_found");
        }

        var tasks = await work.TasksAsync("""
            select t.id, t.instance_id, t.step_key, t.assignee_user_id, t.assignee_role_id, t.acting_for_user_id, t.due_at, t.acted_by, t.acted_at, t.comment, t.status,
                   t.info_requested_at, t.info_requested_by, t.claimed_at, t.created_at, t.row_version, t.escalation_level, t.escalated_at
            from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id and i.status = 'running'
            where t.status = 'pending' and t.assignee_user_id = $1 and ($2 or i.company_id = any($3))
            order by t.created_at, t.id
            """, cancellationToken, userId, coverage.AllCompanies, coverage.Companies.ToArray()).ConfigureAwait(false);

        var result = new List<UserOpenTask>();
        foreach (var task in tasks)
        {
            if (await work.InstanceAsync(task.InstanceId, lockRow: false, cancellationToken).ConfigureAwait(false) is { } instance
                && await LoadAsync(work, instance, cancellationToken).ConfigureAwait(false) is { } request)
            {
                result.Add(new UserOpenTask(task.Id, instance.Id, instance.DocumentType, instance.DocumentId, instance.CompanyId, Titles(request), task.StepKey, task.CreatedAt, task.DueAt,
                    task.DueAt is { } due && due <= work.Now));
            }
        }

        return result;
    }

    /// <summary>Reassigns all of a user's open tasks in the administrator's companies to one person (ADM-USR-03): a result per task.</summary>
    public async Task<BulkResult> ReassignOpenTasksAsync(Guid userId, ReassignAllRequest request, CancellationToken cancellationToken)
    {
        var reason = Trim(request?.Reason) ?? throw new WorkflowException("errors.workflow.reason_required");
        var to = request!.ToUserId ?? throw new WorkflowException("errors.workflow.reassign_target_required");
        var results = new List<TaskActionResult>();
        foreach (var task in await OpenTasksOfAsync(userId, cancellationToken).ConfigureAwait(false))
        {
            results.Add(await OneAsync(task.TaskId, () => DecideAsync(task.TaskId, (work, req, row, actingFor, ct) => ReassignCoreAsync(work, req, row, actingFor, to, reason, ct),
                cancellationToken, allowAdministrator: true), done: "reassigned").ConfigureAwait(false));
        }

        return new BulkResult(results.Count(r => r.Outcome == "reassigned"), results.Count(r => r.Outcome == "refused"), results);
    }

    /// <summary>
    /// FR-XM-29 (for final settlement, S1.25): tasks waiting for the user's decision (assigned to them) and requests raised
    /// by them or about them that have not ended. Every document type is counted, licensed or not.
    /// </summary>
    public async Task<OpenApprovals> OpenApprovalsOfAsync(Guid userId, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        NpgsqlConnection? own = null;
        try
        {
            NpgsqlConnection connection;
            NpgsqlTransaction? tx = null;
            if (transaction is NpgsqlTransaction { Connection: { } open } given)
            {
                (connection, tx) = (open, given);
            }
            else
            {
                connection = own = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
            }

            var tasks = new List<OpenApprovalTask>();
            await using (var command = IdentityDb.Command(connection, tx, """
                select t.id, i.id, i.document_type, i.document_id, i.company_id, t.step_key, t.due_at
                from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id and i.status = 'running'
                where t.status = 'pending' and t.assignee_user_id = $1 order by t.created_at, t.id
                """, userId))
            await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    tasks.Add(new OpenApprovalTask(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetGuid(3), r.GetGuid(4), r.GetString(5), WorkflowWork.NullableTime(r, 6)));
                }
            }

            var requests = new List<OpenApprovalRequest>();
            await using (var command = IdentityDb.Command(connection, tx, """
                select i.id, i.document_type, i.document_id, i.company_id, i.status, i.requester_user_id
                from wf.workflow_instances i
                where i.status in ('running', 'returned') and (i.requester_user_id = $1 or $1 = any(i.subject_user_ids))
                order by i.started_at, i.id
                """, userId))
            await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    requests.Add(new OpenApprovalRequest(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetGuid(3), r.GetString(4), r.GetGuid(5), r.GetGuid(5) == userId, r.GetGuid(5) == userId || catalog.Find(r.GetString(1)) is not { TellSubjects: false }));
                }
            }

            return new OpenApprovals(tasks, requests);
        }
        finally
        {
            if (own is not null)
            {
                await own.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
