using System.Text;
using System.Text.Json;
using Erp.Kernel.Application.Workflow;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Workflow;
using Erp.Kernel.Domain.Workflow;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Infrastructure.Workflow;

/// <summary>
/// The reading side of the engine (slice S1.10 build item 8, rulings Q8, Q12; FR-KRN-WFL-08, FR-HRM-SSP-02): the inbox
/// with its filters and counts, "my requests" and task details. Only document types the customer is licensed for are
/// shown (ruling Q11).
/// </summary>
public sealed partial class WorkflowEngine
{
    public const int InboxMaxItems = 1000;
    public const int MyRequestsMaxItems = 200;

    /// <summary>The caller's open tasks: assigned to them, delegated to them now, and unclaimed queue tasks of roles they hold.</summary>
    private const string InboxRows = """
        select t.id, t.step_key, t.assignee_user_id, t.assignee_role_id, t.created_at, t.due_at, t.info_requested_at is not null, t.instance_id, t.escalation_level,
               i.document_type
        from wf.workflow_tasks t
        join wf.workflow_instances i on i.id = t.instance_id and i.status = 'running'
        where t.status = 'pending' and i.document_type = any($3)
          and i.requester_user_id <> all($7) and not (i.subject_user_ids && $7)
          and (t.assignee_user_id = $1
               or (t.assignee_user_id is null and t.assignee_role_id is not null
                   and exists (select 1 from valid v where v.role_id = t.assignee_role_id and (v.company_id is null or v.company_id = i.company_id))
                   and @not_escalated_from)
               or (t.assignee_user_id is not null and @delegated and not (i.document_type = any($5))))
        """;

    /// <summary>The codes of confidential document types ($5 of the inbox rows): delegations never reach them (S1.72a review H1, M3).</summary>
    private string[] ConfidentialTypes() => [.. catalog.All.Where(t => t.Confidential).Select(t => t.Code)];

    /// <summary>The inbox rows ($1 the person, $2 the date, $3 the types, $4 now, $5 the confidential types, $6 the customer's date, $7 every account of the person, R-3890) with the delegation test (ruling Q8) and the escalation exclusion of queue tasks (review finding 3).</summary>
    private static string InboxSql => InboxRows
        .Replace("@delegated", DelegationCovers("t.assignee_user_id", "$1", "$4", "$6", "i.document_type", "i.company_id"), StringComparison.Ordinal)
        .Replace("@not_escalated_from", NotEscalatedFrom("$1", "t.instance_id", "t.step_key"), StringComparison.Ordinal);

    /// <summary>
    /// The values $1 to $7 of <see cref="InboxSql"/>; whoever adds one of its own starts at $8. The last is the caller's account and every other one of the same person: a request of, or about, any of them
    /// is not theirs to decide (R-3890).
    /// </summary>
    private async Task<object?[]> InboxValuesAsync(WorkflowWork work, string[] types, CancellationToken ct) =>
        [work.Actor, ApproverResolution.Today(work), types, work.Now, ConfidentialTypes(), await work.CustomerTodayAsync(ct).ConfigureAwait(false),
            (await AccountsAsync(work, null, null, [work.Actor], ct).ConfigureAwait(false)).Append(work.Actor).Distinct().ToArray()];

    public async Task<IReadOnlyList<InboxItem>> InboxAsync(InboxQuery query, CancellationToken cancellationToken)
    {
        query ??= new InboxQuery();
        if (query.Sort is not (null or "received" or "due"))
        {
            throw new WorkflowException("errors.workflow.sort_invalid");
        }

        var limit = Math.Clamp(query.Limit ?? InboxMaxItems, 1, InboxMaxItems);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new WorkflowWork(c, tx, clock.UtcNow, actor.UserId);
        var types = (await LicensedTypesAsync(cancellationToken).ConfigureAwait(false))
            .Where(t => (query.Module is null || t.Module == query.Module) && (query.DocumentType is null || t.Code == query.DocumentType))
            .Select(t => t.Code).ToArray();

        var sql = new StringBuilder(Access.AccessSnapshot.AssignmentsCte).Append(InboxSql);
        var values = new List<object?>(await InboxValuesAsync(work, types, cancellationToken).ConfigureAwait(false));
        void Filter(string clause, object? value)
        {
            values.Add(value);
            sql.Append(" and ").Append(clause.Replace("@", "$" + values.Count, StringComparison.Ordinal));
        }

        if (query.CompanyId is { } company)
        {
            Filter("i.company_id = @", company);
        }

        if (query.RequesterUserId is { } requester)
        {
            Filter("i.requester_user_id = @", requester);
        }

        if (query.Step is { } stepKey)
        {
            Filter("t.step_key = @", stepKey);
        }

        if (query.Waiting is { } waiting)
        {
            sql.Append(waiting ? " and t.info_requested_at is not null" : " and t.info_requested_at is null");
        }

        if (query.Overdue is { } overdue)
        {
            sql.Append(overdue ? " and t.due_at <= $4" : " and (t.due_at is null or t.due_at > $4)");
        }

        if (query.ReceivedFrom is { } receivedFrom)
        {
            Filter("t.created_at >= @", receivedFrom);
        }

        if (query.ReceivedTo is { } receivedTo)
        {
            Filter("t.created_at < @", receivedTo);
        }

        sql.Append(query.Sort == "due" ? " order by t.due_at nulls last, t.created_at, t.id" : " order by t.created_at, t.id");
        values.Add(limit);
        sql.Append(" limit $").Append(values.Count);

        var rows = new List<(Guid TaskId, string Step, Guid? Assignee, Guid? Role, DateTimeOffset Created, DateTimeOffset? Due, bool Waiting, Guid InstanceId, int Level)>();
        await using (var command = work.Command(sql.ToString(), [.. values]))
        await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((r.GetGuid(0), r.GetString(1), WorkflowWork.NullableGuid(r, 2), WorkflowWork.NullableGuid(r, 3), r.GetFieldValue<DateTimeOffset>(4),
                    WorkflowWork.NullableTime(r, 5), r.GetBoolean(6), r.GetGuid(7), r.GetInt32(8)));
            }
        }

        var items = new List<InboxItem>();
        var requests = new Dictionary<Guid, Request?>();
        foreach (var row in rows)
        {
            if (!requests.TryGetValue(row.InstanceId, out var request))
            {
                var instance = await work.InstanceAsync(row.InstanceId, lockRow: false, cancellationToken).ConfigureAwait(false);
                requests[row.InstanceId] = request = instance is null ? null : await LoadAsync(work, instance, cancellationToken).ConfigureAwait(false);
            }

            if (request is null)
            {
                continue; // document type not registered or not licensed (ruling Q11)
            }

            var step = request.Route.Steps.FirstOrDefault(s => s.Key == row.Step);
            var actingFor = row.Assignee is { } assignee && assignee != work.Actor ? assignee : (Guid?)null;
            items.Add(new InboxItem(row.TaskId, request.Instance.Id, request.Type.Code, request.Instance.DocumentId, request.Instance.CompanyId, Titles(request),
                Link(request), row.Step, StepName(request, row.Step), request.Instance.RequesterUserId, row.Created, row.Due, row.Assignee is null, row.Role, row.Waiting,
                request.Type.Module, actingFor, row.Due is { } due && due <= work.Now, row.Level, request.Type.BulkApproval && step?.BulkApproval == true));
        }

        // S1.12d: the requester and the person acted for by name ("for Sara").
        var names = await UserNamesAsync(work, [.. items.Select(i => i.RequesterUserId), .. items.Where(i => i.ActingForUserId is not null).Select(i => i.ActingForUserId!.Value)], cancellationToken).ConfigureAwait(false);
        return [.. items.Select(i => i with
        {
            RequesterName = names.GetValueOrDefault(i.RequesterUserId),
            ActingForName = i.ActingForUserId is { } f ? names.GetValueOrDefault(f) : null,
        })];
    }

    /// <summary>
    /// Counts per document type for menus and badges (ruling Q12), and the pending maker-checker requests of other people
    /// when the caller may decide changes (<c>iam.maker_checker.approve</c>; decided on the S1.06 endpoints).
    /// </summary>
    public async Task<InboxCounts> CountsAsync(CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new WorkflowWork(c, tx, clock.UtcNow, actor.UserId);
        var licensed = await LicensedTypesAsync(cancellationToken).ConfigureAwait(false);
        var counts = new Dictionary<string, (int Count, int Overdue)>(StringComparer.Ordinal);
        await using (var command = work.Command(Access.AccessSnapshot.AssignmentsCte + "select q.document_type, count(*)::int, count(*) filter (where q.due_at <= $4)::int from ("
            + InboxSql
            + ") q(id, step_key, assignee_user_id, assignee_role_id, created_at, due_at, waiting, instance_id, escalation_level, document_type) group by q.document_type",
            await InboxValuesAsync(work, [.. licensed.Select(t => t.Code)], cancellationToken).ConfigureAwait(false)))
        await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                counts[r.GetString(0)] = (r.GetInt32(1), r.GetInt32(2));
            }
        }

        var types = licensed.Where(t => counts.ContainsKey(t.Code))
            .Select(t => new InboxTypeCount(t.Code, t.Module, t.Name, counts[t.Code].Count, counts[t.Code].Overdue))
            .OrderBy(t => t.DocumentType, StringComparer.Ordinal).ToList();

        var changes = 0;
        if (await ApproverResolution.HoldsAnyAsync(work, work.Actor, AccessControlPermissions.ApproveChanges, cancellationToken).ConfigureAwait(false))
        {
            // Pending requests older than iam.maker_checker.expiry_days can no longer be decided (they expire at the next decision), except those that wait while their record is open (R-3612).
            var lasting = Access.AccessAdministrationService.KindsHeldUntilClosed(services?.GetServices<IHeldChangeHandler>() ?? []);
            var days = await Access.AccessDb.SettingIntAsync(work.Connection, work.Transaction, Identity.IdentitySettings.MakerCheckerExpiryDays, 7, cancellationToken).ConfigureAwait(false);
            changes = await work.ScalarAsync<int>("""
                select count(*)::int from iam.maker_checker_requests where status = 'pending' and requested_by <> $1 and (created_at > $2 or action_type = any($3))
                """, cancellationToken, work.Actor, work.Now.AddDays(-days), lasting).ConfigureAwait(false);
        }

        return new InboxCounts(types.Sum(t => t.Count), types.Sum(t => t.Overdue), types, changes);
    }

    private static readonly string[] AgeBuckets = ["0_1", "2_3", "4_7", "8_plus"];

    private static string AgeBucket(int days) => days <= 1 ? "0_1" : days <= 3 ? "2_3" : days <= 7 ? "4_7" : "8_plus";

    public async Task<bool> AwaitsCallerAsync(string documentType, Guid documentId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new WorkflowWork(c, tx, clock.UtcNow, actor.UserId);
        object?[] values = [.. await InboxValuesAsync(work, [documentType], cancellationToken).ConfigureAwait(false), documentId]; // $8
        await using var command = IdentityDb.Command(c, tx, Access.AccessSnapshot.AssignmentsCte + InboxSql + " and i.document_id = $8 limit 1", values);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    public async Task<IReadOnlySet<Guid>> ApproversOfAsync(string documentType, Guid documentId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, null, """
            select t.acted_by, t.acting_for_user_id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = $1 and i.document_id = $2 and t.status = 'approved' and t.acted_by is not null
            """, documentType, documentId);
        var people = new HashSet<Guid>();
        await using var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            people.Add(r.GetGuid(0));
            if (!r.IsDBNull(1))
            {
                people.Add(r.GetGuid(1));
            }
        }

        return people;
    }

    /// <summary>
    /// The cross-module summary of the caller's inbox for the workspace (slice S1.69a, FR-HRM-WSP-06): the same tasks as the inbox (one query, so a count equals its list),
    /// grouped by document type and age. Escalated tasks and tasks of a person who delegated to the caller are counted so the workspace can say why they are there.
    /// </summary>
    public async Task<InboxSummary> SummaryAsync(InboxSummaryQuery query, CancellationToken cancellationToken)
    {
        query ??= new InboxSummaryQuery();
        var items = await InboxAsync(new InboxQuery(Module: query.Module, DocumentType: query.DocumentType, CompanyId: query.CompanyId), cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        int Age(InboxItem i) => Math.Max(0, (int)Math.Floor((now - i.ReceivedAt).TotalDays));
        var kept = items.Where(i => (query.MinAgeDays is not { } min || Age(i) >= min) && (query.MaxAgeDays is not { } max || Age(i) <= max)).ToList();
        var licensed = (await LicensedTypesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(t => t.Code, StringComparer.Ordinal);
        List<InboxAgeBucket> Ages(IEnumerable<InboxItem> from) =>
            [.. AgeBuckets.Select(b => new InboxAgeBucket(b, from.Count(i => AgeBucket(Age(i)) == b)))];
        var types = kept.GroupBy(i => i.DocumentType, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new InboxSummaryType(g.Key, g.First().Module, licensed.TryGetValue(g.Key, out var t) ? t.Name : new Dictionary<string, string>(), g.Count(), g.Count(i => i.Overdue),
                g.Count(i => i.EscalationLevel > 0), g.Count(i => i.ActingForUserId is not null), g.Any(i => i.BulkApproval), Ages(g))).ToList();
        var bulk = await BoolSettingAsync(KernelSettingKeys.WfBulkApprovalEnabled, cancellationToken).ConfigureAwait(false);
        return new InboxSummary(kept.Count, kept.Count(i => i.Overdue), kept.Count(i => i.EscalationLevel > 0), kept.Count(i => i.ActingForUserId is not null), bulk, types, Ages(kept));
    }

    /// <summary>The caller's own requests, newest first (ruling Q12): status, the tasks now open and questions waiting for them.</summary>
    public async Task<IReadOnlyList<MyRequestView>> MyRequestsAsync(MyRequestsQuery query, CancellationToken cancellationToken)
    {
        query ??= new MyRequestsQuery();
        string[] statuses = query.Status is { } one ? [one] : ["running", "returned"];
        if (statuses.Any(s => s is not ("running" or "returned" or "approved" or "rejected" or "cancelled")))
        {
            throw new WorkflowException("errors.workflow.status_invalid");
        }

        var limit = Math.Clamp(query.Limit ?? MyRequestsMaxItems, 1, MyRequestsMaxItems);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new WorkflowWork(c, tx, clock.UtcNow, actor.UserId);
        var instances = await work.InstancesAsync(
            "select id, company_id, version_id, document_type, document_id, requester_user_id, subject_user_ids, started_at, completed_at, context::text, status, row_version, route_values::text "
            + "from wf.workflow_instances i where requester_user_id = $1 and status = any($2) and (not $4 or exists (select 1 from wf.workflow_tasks t "
            + "where t.instance_id = i.id and t.status = 'pending' and t.info_requested_at is not null)) order by started_at desc, id desc limit $3",
            cancellationToken, work.Actor, statuses, limit, query.OpenQuestion).ConfigureAwait(false);

        var result = new List<MyRequestView>();
        foreach (var instance in instances)
        {
            if (await LoadAsync(work, instance, cancellationToken).ConfigureAwait(false) is not { } request)
            {
                continue; // not licensed (ruling Q11)
            }

            var open = (await work.TasksOfAsync(instance.Id, cancellationToken).ConfigureAwait(false)).Where(t => t.Status == "pending").ToList();
            var questions = new List<WaitingQuestion>();
            foreach (var task in open.Where(t => t.InfoRequestedAt is not null))
            {
                questions.Add(new WaitingQuestion(task.Id, task.InfoRequestedBy, task.InfoRequestedAt!.Value, await QuestionOfAsync(work, task, cancellationToken).ConfigureAwait(false)));
            }

            result.Add(new MyRequestView(instance.Id, instance.DocumentType, instance.DocumentId, instance.CompanyId, Titles(request), Link(request), instance.Status,
                instance.StartedAt, instance.CompletedAt,
                [.. open.Select(t => new MyRequestTask(t.Id, t.StepKey, StepName(request, t.StepKey), t.AssigneeUserId, t.AssigneeRoleId, t.DueAt, t.DueAt is { } d && d <= work.Now))],
                questions));
        }

        return result;
    }

    /// <summary>
    /// The text of the question a task is waiting on (S1.10b review finding 8): the question asked at the task's
    /// <c>info_requested_at</c> (also when the task inherited it on escalation or reassignment, ruling P6), else the task's
    /// own last question, else the request's last question (history written before the review fix has no <c>asked_at</c>).
    /// </summary>
    private static async Task<string?> QuestionOfAsync(WorkflowWork work, TaskRow task, CancellationToken ct) =>
        await work.ScalarAsync<string>("""
            select details ->> 'question' from wf.workflow_history
            where instance_id = $1 and event = 'info_requested'
            order by ((details ->> 'asked_at')::timestamptz = $3) desc nulls last, (task_id = $2) desc nulls last, created_at desc, id desc
            limit 1
            """, ct, task.InstanceId, task.Id, task.InfoRequestedAt!.Value).ConfigureAwait(false);

    public async Task<WorkflowTaskDetail?> TaskAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new WorkflowWork(c, tx, clock.UtcNow, actor.UserId);
        if (await work.TaskAsync(taskId, lockRow: false, cancellationToken).ConfigureAwait(false) is not { } task
            || await work.InstanceAsync(task.InstanceId, lockRow: false, cancellationToken).ConfigureAwait(false) is not { } instance
            || await LoadAsync(work, await WidenAsync(work, instance, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false) is not { } request
            || await CapacityAsync(work, request, task, work.Actor, cancellationToken).ConfigureAwait(false) is not { } capacity)
        {
            return null;
        }

        // The page of a task: the amounts of pay are shown while the task is to be decided, and afterwards only to whoever may read them (S1.93, R-2841).
        var entries = await HistoryAsync(work, instance.Id, cancellationToken).ConfigureAwait(false);
        var amounts = await WithheldAmountsAsync(work, request, entries, mine: task.Status == "pending" && instance.Status == "running", cancellationToken).ConfigureAwait(false);
        var history = entries.Select(h => amounts.Withheld.Count == 0 ? h : h with { Details = WithoutValues(h.Details, amounts.Withheld) }).ToList();
        Guid[] people = capacity.ActingFor is { } delegator ? [instance.RequesterUserId, delegator] : [instance.RequesterUserId];
        var names = await UserNamesAsync(work, people, cancellationToken).ConfigureAwait(false);
        var step = request.Route.Steps.FirstOrDefault(s => s.Key == task.StepKey);
        var routeOnly = instance.RouteOnlyValues();
        var context = new WorkflowTaskContext(request.Type.Module, request.Type.Name, names.GetValueOrDefault(instance.RequesterUserId),
            capacity.ActingFor is { } actingFor ? names.GetValueOrDefault(actingFor) : null, task.AssigneeUserId is null && task.AssigneeRoleId is not null,
            request.Type.BulkApproval && step?.BulkApproval == true, await FieldValuesAsync(work, request, amounts.Withheld, cancellationToken).ConfigureAwait(false),
            await ActionsAsync(work, request, task, capacity, cancellationToken).ConfigureAwait(false), ReasonActions,
            [.. request.Type.Fields.Where(f => routeOnly.ContainsKey(f.Name)).Select(f => f.Label)], amounts.Check);
        var view = await InstanceViewAsync(work, request, cancellationToken).ConfigureAwait(false);
        return new WorkflowTaskDetail(TaskView(request, task), amounts.Withheld.Count == 0 ? view : view with { Values = Without(view.Values, amounts.Withheld) }, history, context);
    }

    private const int PeopleShown = 30;

    /// <summary>
    /// Whom a waiting task can be passed on to (G26, B110, R-3925), asked by whoever may pass it on: its approver with the right to decide it, or an administrator of the request's company; never a person the
    /// request is about, and never for a confidential request. The people are those <see cref="ReassignCoreAsync"/> accepts: active, allowed to decide this kind in this company, neither its sender nor
    /// anybody it is about, and without a word or a task on this step yet. The change itself, and the decision after it, ask everything again.
    /// </summary>
    public async Task<IReadOnlyList<TaskPerson>> PeopleForAsync(Guid taskId, string? search, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new WorkflowWork(c, tx, clock.UtcNow, actor.UserId);
        if (await work.TaskAsync(taskId, lockRow: false, cancellationToken).ConfigureAwait(false) is not { } task
            || await work.InstanceAsync(task.InstanceId, lockRow: false, cancellationToken).ConfigureAwait(false) is not { } instance
            || await LoadAsync(work, instance, cancellationToken).ConfigureAwait(false) is not { } request
            || instance.Excludes(work.Actor))
        {
            throw new KeyNotFoundException(TaskNotFound);
        }

        var capacity = await CapacityAsync(work, request, task, work.Actor, cancellationToken).ConfigureAwait(false);
        var may = capacity is not null && await CanDecideAsync(work, request, capacity.ActingFor ?? work.Actor, cancellationToken).ConfigureAwait(false);
        if (!may && !(await WorkflowCoverage.ForAsync(work, work.Actor, WorkflowPermissions.TasksReassign, cancellationToken).ConfigureAwait(false)).CoversCompany(instance.CompanyId))
        {
            throw new KeyNotFoundException(TaskNotFound);
        }

        if (request.Type.Confidential)
        {
            throw new WorkflowException(ConfidentialRefused);
        }

        if (task.Status != "pending")
        {
            throw new WorkflowException("errors.workflow.task_not_pending");
        }

        RunningOnly(request);
        var today = ApproverResolution.Today(work);
        string Holds(string permission) => $"""
            exists (select 1 from (
                select ur.role_id, ur.company_id, ur.valid_from, ur.valid_to from iam.user_roles ur where ur.user_id = u.id
                union all
                select gr.role_id, gr.company_id, gr.valid_from, gr.valid_to from iam.user_group_roles gr
                join iam.user_groups g on g.id = gr.group_id and not g.is_deleted and g.is_active join iam.user_group_members m on m.group_id = gr.group_id and m.user_id = u.id
            ) a join iam.roles r on r.id = a.role_id and r.is_active and not r.is_deleted join iam.role_permissions rp on rp.role_id = r.id
            join iam.permissions p on p.id = rp.permission_id and p.retired_at is null and p.code = {permission}
            where a.valid_from <= $2 and (a.valid_to is null or a.valid_to > $2) and (a.company_id is null or a.company_id = $1))
            """;
        var text = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var people = new List<TaskPerson>();
        await using var command = work.Command($"""
            select u.id, u.display_name, u.username from iam.users u
            where u.status = 'active' and not u.is_deleted and not u.is_system and {AccountEnd.OpenSql("u", "$3")}
              and {Holds("$4")} and ($5::text is null or {Holds("$5")}) and u.id <> all($6)
              and ($7::text is null or position(meta.search_fold($7) in meta.search_fold(u.display_name)) > 0 or position(meta.search_fold($7) in meta.search_fold(u.username)) > 0)
              and not exists (select 1 from wf.workflow_tasks t where t.instance_id = $8 and t.step_key = $9 and t.status = 'pending' and t.id <> $10 and t.assignee_user_id = u.id)
            order by lower(u.display_name), u.id
            """, instance.CompanyId, today, await work.CustomerTodayAsync(cancellationToken).ConfigureAwait(false), WorkflowPermissions.TasksDecide, request.Type.DecidePermission,
            new[] { work.Actor, instance.RequesterUserId, task.AssigneeUserId ?? work.Actor }.Concat(instance.SubjectUserIds).Distinct().ToArray(), text, instance.Id, task.StepKey, task.Id);
        await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                people.Add(new TaskPerson(r.GetGuid(0), r.GetString(1), r.GetString(2)));
            }
        }

        if (request.Route.Steps.FirstOrDefault(s => s.Key == task.StepKey) is { Mode: not StepModes.Any })
        {
            var free = new List<TaskPerson>();
            foreach (var person in people)
            {
                if (!await HasApprovedStepAsync(work, instance.Id, task.StepKey, [person.Id], cancellationToken).ConfigureAwait(false))
                {
                    free.Add(person);
                }

                if (free.Count == PeopleShown)
                {
                    break;
                }
            }

            people = free;
        }

        return [.. people.Take(PeopleShown)];
    }

    /// <summary>The actions that need a reason (reject, return and reassign refuse an empty one: <c>errors.workflow.reason_required</c>).</summary>
    private static readonly IReadOnlyList<string> ReasonActions = ["reject", "return", "reassign"];

    /// <summary>
    /// The actions the engine would accept from the caller on the task now (slice S1.12d Build item 21), by the same tests
    /// as the decisions themselves: a pending task of a running request; the right to decide (for a delegate: the
    /// delegator's); "ask" only while no question waits; "claim" on a queue task nobody holds; "release" for the claimer
    /// while no question waits. The caller's capacity (assignee, delegate, queue holder; never the requester) is known.
    /// </summary>
    private async Task<IReadOnlyList<string>> ActionsAsync(WorkflowWork work, Request request, TaskRow task, Capacity capacity, CancellationToken ct)
    {
        var actions = new List<string>();
        if (task.Status != "pending" || request.Instance.Status != "running")
        {
            return actions;
        }

        var queueOpen = task.AssigneeUserId is null && task.AssigneeRoleId is not null;
        if (await CanDecideAsync(work, request, capacity.ActingFor ?? work.Actor, ct).ConfigureAwait(false))
        {
            actions.AddRange(await AlreadyApprovedAsync(work, request, task, capacity.ActingFor, ct).ConfigureAwait(false)
                ? ["reject", "return", "reassign"]
                : ["approve", "reject", "return", "reassign"]);
            if (task.InfoRequestedAt is null)
            {
                actions.Add("ask");
            }

            if (request.Type.Confidential)
            {
                actions.Remove("reassign"); // only its module changes who decides (R-1209)
            }

            if (queueOpen)
            {
                actions.Add("claim");
            }
        }

        if (task.AssigneeRoleId is not null && task.ClaimedAt is not null && task.AssigneeUserId == work.Actor && task.InfoRequestedAt is null)
        {
            actions.Add("release");
        }

        return actions;
    }

    /// <summary>The document type's declared fields with the request's frozen values; people, companies and units by name.</summary>
    private static async Task<IReadOnlyList<WorkflowFieldValue>> FieldValuesAsync(WorkflowWork work, Request request, HashSet<string> withheld, CancellationToken ct)
    {
        var result = new List<WorkflowFieldValue>();
        foreach (var field in request.Type.Fields.Where(f => !withheld.Contains(f.Name))) // left out, not shown as empty: the task names it in LeftOut or PhoneCheck
        {
            JsonElement? value = request.Values.TryGetValue(field.Name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? v.Clone() : null;
            string? person = null;
            IReadOnlyDictionary<string, string>? names = null;
            if (value is { ValueKind: JsonValueKind.String } text && Guid.TryParse(text.GetString(), out var id))
            {
                switch (field.Type)
                {
                    case Contracts.Workflow.WorkflowFieldTypes.Text:
                        continue; // the id of a record, which a route or the link uses: it tells the reader nothing (R-2696)
                    case "user":
                        person = (await UserNamesAsync(work, [id], ct).ConfigureAwait(false)).GetValueOrDefault(id);
                        break;
                    case "company":
                        names = await NameI18nAsync(work, "select name_i18n::text from org.companies where id = $1", id, ct).ConfigureAwait(false);
                        break;
                    case "org_unit":
                        names = await NameI18nAsync(work, "select name_i18n::text from org.org_units where id = $1", id, ct).ConfigureAwait(false);
                        break;
                    default:
                        break;
                }
            }

            result.Add(new WorkflowFieldValue(field.Name, field.Type, field.Label, value, person, names));
        }

        return result;
    }

    private static async Task<IReadOnlyDictionary<string, string>?> NameI18nAsync(WorkflowWork work, string sql, Guid id, CancellationToken ct) =>
        await work.ScalarAsync<string>(sql, ct, id).ConfigureAwait(false) is { } json
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(json)
            : null;

    /// <summary>Display names of users (S1.12d: requester, person acted for).</summary>
    private static async Task<Dictionary<Guid, string>> UserNamesAsync(WorkflowWork work, Guid[] ids, CancellationToken ct)
    {
        var names = new Dictionary<Guid, string>();
        if (ids.Length == 0)
        {
            return names;
        }

        await using var command = work.Command("select id, display_name from iam.users where id = any($1)", ids.Distinct().ToArray());
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            names[r.GetGuid(0)] = r.GetString(1);
        }

        return names;
    }

    private static async Task<List<WorkflowHistoryView>> HistoryAsync(WorkflowWork work, Guid instanceId, CancellationToken ct)
    {
        var history = new List<WorkflowHistoryView>();
        // S1.12d: the actor and the person acted for by name.
        await using var command = work.Command("""
            select h.id, h.task_id, h.event, h.actor_id, h.acting_for_user_id, h.created_at, h.details::text, a.display_name, f.display_name
            from wf.workflow_history h
            left join iam.users a on a.id = h.actor_id
            left join iam.users f on f.id = h.acting_for_user_id
            where h.instance_id = $1 order by h.created_at, h.id
            """, instanceId);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            using var details = JsonDocument.Parse(r.GetString(6));
            history.Add(new WorkflowHistoryView(r.GetGuid(0), WorkflowWork.NullableGuid(r, 1), r.GetString(2), WorkflowWork.NullableGuid(r, 3), WorkflowWork.NullableGuid(r, 4),
                r.GetFieldValue<DateTimeOffset>(5), details.RootElement.Clone(), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8)));
        }

        return history;
    }

    /// <summary>The registered document types the customer is licensed for.</summary>
    private async Task<List<WorkflowDocumentType>> LicensedTypesAsync(CancellationToken ct)
    {
        var result = new List<WorkflowDocumentType>();
        foreach (var type in catalog.All)
        {
            if (await LicensedAsync(type, ct).ConfigureAwait(false))
            {
                result.Add(type);
            }
        }

        return result;
    }

    internal static WorkflowTaskView TaskViewOf(IReadOnlyDictionary<string, string> stepName, TaskRow t) =>
        new(t.Id, t.StepKey, stepName, t.Status, t.AssigneeUserId, t.AssigneeRoleId, t.ActingForUserId, t.ActedBy, t.ActedAt, t.Comment, t.DueAt, t.InfoRequestedAt, t.InfoRequestedBy, t.ClaimedAt, t.RowVersion,
            t.EscalationLevel, t.EscalatedAt);

    private static WorkflowTaskView TaskView(Request request, TaskRow t) => TaskViewOf(StepName(request, t.StepKey), t);

    /// <summary>
    /// The request as its pages read it. Whom it is about is answered once for each person, by the account the module named first (R-3957): the phone app reads the field, and the other accounts of a person
    /// are for the engine alone.
    /// </summary>
    private async Task<WorkflowInstanceView> InstanceViewAsync(WorkflowWork work, Request request, CancellationToken ct) =>
        InstanceView(request) with { SubjectUserIds = await OnePerPersonAsync(work, request.Instance.SubjectUserIds, ct).ConfigureAwait(false) };

    private static WorkflowInstanceView InstanceView(Request request)
    {
        var i = request.Instance;
        using var context = JsonDocument.Parse(i.ContextJson);
        var values = context.RootElement.TryGetProperty("values", out var v) ? v.Clone() : JsonSerializer.SerializeToElement(new Dictionary<string, string>());
        return new WorkflowInstanceView(i.Id, i.VersionId, i.DocumentType, i.DocumentId, i.CompanyId, i.Status, i.RequesterUserId, [], i.StartedAt, i.CompletedAt,
            values, Titles(request), Link(request));
    }
}
