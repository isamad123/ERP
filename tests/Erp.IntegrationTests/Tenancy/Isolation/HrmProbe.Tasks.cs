using System.Text.Json;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of the field-task routes (slice S1.67a Build item 10): A's task type and template and A's task in the status each action needs, assigned to the
/// token user's own employment (the token user is creator, assigner and assignee, so every actor of the status model is in reach of the positive control); statuses an
/// action needs that only the review or the phone reach are set by SQL. A's field-duty assignment for another of A's employees. The other customer's calls name A's ids.
/// </summary>
public sealed partial class HrmProbe
{
    private static bool TaskRoute(string pattern) =>
        pattern.StartsWith("/api/hrm/tasks", StringComparison.Ordinal) || pattern.StartsWith("/api/hrm/task-", StringComparison.Ordinal)
        || pattern == "/api/hrm/my/tasks" || pattern == "/api/hrm/my/task-activity" || pattern.EndsWith("/task-activity", StringComparison.Ordinal)
        || pattern.StartsWith("/api/hrm/field-duty-assignments", StringComparison.Ordinal);

    /// <summary>The status each task action needs (set by SQL after the task is assigned).</summary>
    private static readonly Dictionary<string, string> TaskStates = new(StringComparer.Ordinal)
    {
        ["acknowledge"] = "assigned",
        ["hold"] = "assigned",
        ["cancel"] = "assigned",
        ["cannot-perform"] = "assigned",
        ["reassign"] = "assigned",
        ["comments"] = "assigned",
        ["visibility"] = "assigned",
        ["my-locations"] = "assigned", // S1.70b: the assignee's own task points
        ["submissions"] = "assigned",
        ["start"] = "acknowledged",
        ["resume"] = "on_hold",
        ["progress"] = "in_progress",
        ["complete"] = "in_progress",
        ["submit"] = "in_progress",
        ["rework"] = "returned",
        ["close"] = "completed",
        ["reopen"] = "completed",
    };

    private async Task<(string Path, string? Body, List<string> Markers)> TaskSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var markers = new List<string>();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        var company = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select company_id from hrm.employments where id = $1", ct, a.Punching);
        var other = await Recruitment.CareersSupport.ScalarAsync<Guid>(c,
            "select id from hrm.employments where company_id = $1 and id <> $2 and status in ('active', 'on_notice') order by employee_no limit 1", ct, company, a.Punching);

        async Task<JsonElement> CallAsync(HttpMethod method, string path, object body)
        {
            var reply = await SendAsync(fx.HostA, tokenA, method, path, Json(body), hints: false, ct);
            Assert.True((int)reply.Status is >= 200 and < 300, path + ": " + reply.Body);
            return JsonDocument.Parse(reply.Body).RootElement.Clone();
        }

        async Task<(Guid Id, string Code)> TypeAsync()
        {
            var code = "pt" + Guid.NewGuid().ToString("N")[..10];
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/task-types", new
            {
                companyId = company, code, name = new { en = "Probe type" }, checkpoints = new[] { new { title = "Probe checkpoint", required = false } },
            });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return (id, code);
        }

        async Task<Guid> TemplateAsync(string typeCode)
        {
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/task-templates", new { companyId = company, code = "pm" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Probe template" }, typeCode, title = "Probe task" });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> DraftAsync(string typeCode)
        {
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/tasks", new { companyId = company, typeCode, title = "Probe task", dueAt = DateTimeOffset.UtcNow.AddDays(3) });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> TaskAsync(string? state)
        {
            var (_, typeCode) = await TypeAsync();
            var id = await DraftAsync(typeCode);
            if (state is null)
            {
                return id;
            }

            await CallAsync(HttpMethod.Post, $"/api/hrm/tasks/{id}/assign", new { assignees = new[] { new { kind = "employee", id = a.Punching } } });
            if (state != "assigned")
            {
                await Recruitment.CareersSupport.ExecAsync(c, "update hrm.tasks set status = $2, completed_at = case when $2 = 'completed' then now() end where id = $1", ct, id, state);
            }

            return id;
        }

        // A rule of a repeating task (G11): the token user's, for the token user's own employment.
        async Task<object> RepeatBodyAsync()
        {
            var code = "pr" + Guid.NewGuid().ToString("N")[..10];
            await CallAsync(HttpMethod.Post, "/api/hrm/task-templates", new { companyId = company, code, name = new { en = "Probe repeat" }, typeCode = (await TypeAsync()).Code, title = "Probe task" });
            markers.Add(code);
            return new
            {
                companyId = company, templateCode = code, assignees = new[] { new { kind = "employee", id = a.Punching } }, frequency = "daily",
                startsOn = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), dueAfterDays = 1, dueTime = "17:00", reviewerRule = "line_manager",
            };
        }

        var key = endpoint.Method + " " + endpoint.Pattern;
        var action = endpoint.Pattern.Split('/')[^1];
        switch (key)
        {
            case "GET /api/hrm/task-types":
                await TypeAsync();
                return ($"/api/hrm/task-types?companyId={company}", null, markers);
            case "POST /api/hrm/task-types":
                return ("/api/hrm/task-types", Json(new { companyId = company, code = "pn" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Probe" } }), markers);
            case "GET /api/hrm/task-types/{id:guid}":
                return ($"/api/hrm/task-types/{(await TypeAsync()).Id}", null, markers);
            case "POST /api/hrm/task-types/{id:guid}/versions":
                return ($"/api/hrm/task-types/{(await TypeAsync()).Id}/versions", Json(new { name = new { en = "Probe v2" } }), markers);
            case "POST /api/hrm/task-types/{id:guid}/retire":
                return ($"/api/hrm/task-types/{(await TypeAsync()).Id}/retire", Json(new { }), markers);
            case "GET /api/hrm/task-templates":
                await TemplateAsync((await TypeAsync()).Code);
                return ($"/api/hrm/task-templates?companyId={company}", null, markers);
            case "POST /api/hrm/task-templates":
                return ("/api/hrm/task-templates", Json(new { companyId = company, code = "pn" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Probe" }, typeCode = (await TypeAsync()).Code, title = "Probe" }), markers);
            case "GET /api/hrm/task-templates/{id:guid}":
                return ($"/api/hrm/task-templates/{await TemplateAsync((await TypeAsync()).Code)}", null, markers);
            case "POST /api/hrm/task-templates/{id:guid}/versions":
                return ($"/api/hrm/task-templates/{await TemplateAsync((await TypeAsync()).Code)}/versions", Json(new { name = new { en = "Probe v2" }, typeCode = (await TypeAsync()).Code, title = "Probe v2" }), markers);
            case "POST /api/hrm/task-templates/{id:guid}/retire":
                return ($"/api/hrm/task-templates/{await TemplateAsync((await TypeAsync()).Code)}/retire", Json(new { }), markers);
            case "GET /api/hrm/task-setup/export":
                await TypeAsync();
                return ($"/api/hrm/task-setup/export?companyId={company}", null, markers);
            case "POST /api/hrm/task-setup/import":
                return ("/api/hrm/task-setup/import", Json(new
                {
                    companyId = company, preview = true,
                    package = new { format = "erp.task-setup/1", types = new[] { new { code = "pi" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Imported" } } }, templates = Array.Empty<object>() },
                }), markers);
            case "GET /api/hrm/tasks":
                await TaskAsync("assigned");
                return ($"/api/hrm/tasks?companyId={company}", null, markers);
            case "GET /api/hrm/my/tasks":
                await TaskAsync("assigned");
                return ("/api/hrm/my/tasks", null, markers);
            case "GET /api/hrm/task-blockers":
                return ("/api/hrm/task-blockers", null, markers);
            case "GET /api/hrm/task-activities":
                return ("/api/hrm/task-activities", null, markers);
            case "GET /api/hrm/task-recurrences":
                markers.Add((await CallAsync(HttpMethod.Post, "/api/hrm/task-recurrences", await RepeatBodyAsync())).GetProperty("id").GetGuid().ToString());
                return ($"/api/hrm/task-recurrences?companyId={company}", null, markers);
            case "POST /api/hrm/task-recurrences":
                return ("/api/hrm/task-recurrences", Json(await RepeatBodyAsync()), markers);
            case "PUT /api/hrm/task-recurrences/{id:guid}":
            case "POST /api/hrm/task-recurrences/{id:guid}/stop":
            {
                var body = await RepeatBodyAsync();
                var rule = (await CallAsync(HttpMethod.Post, "/api/hrm/task-recurrences", body)).GetProperty("id").GetGuid();
                markers.Add(rule.ToString());
                return (endpoint.Pattern.Replace("{id:guid}", rule.ToString(), StringComparison.Ordinal), endpoint.Method == "PUT" ? Json(body) : Json(new { }), markers);
            }

            case "POST /api/hrm/tasks":
                return ("/api/hrm/tasks", Json(new { companyId = company, typeCode = (await TypeAsync()).Code, title = "Probe", dueAt = DateTimeOffset.UtcNow.AddDays(3) }), markers);
            case "GET /api/hrm/tasks/{id:guid}":
            case "GET /api/hrm/tasks/{id:guid}/history":
                return (endpoint.Pattern.Replace("{id:guid}", (await TaskAsync("assigned")).ToString(), StringComparison.Ordinal), null, markers);
            case "PUT /api/hrm/tasks/{id:guid}":
            {
                var (_, typeCode) = await TypeAsync();
                var draft = await DraftAsync(typeCode);
                return ($"/api/hrm/tasks/{draft}", Json(new { typeCode, title = "Probe changed", dueAt = DateTimeOffset.UtcNow.AddDays(4) }), markers);
            }

            case "POST /api/hrm/tasks/{id:guid}/assignment-check":
            case "POST /api/hrm/tasks/{id:guid}/assign":
                return (endpoint.Pattern.Replace("{id:guid}", (await TaskAsync(null)).ToString(), StringComparison.Ordinal),
                    Json(new { assignees = new[] { new { kind = "employee", id = a.Punching } } }), markers);
            case "POST /api/hrm/tasks/{id:guid}/reassign":
                markers.Add(other.ToString());
                return ($"/api/hrm/tasks/{await TaskAsync("assigned")}/reassign", Json(new { fromEmploymentId = a.Punching, toEmploymentId = other, reason = "Probe" }), markers);
            case "POST /api/hrm/tasks/{id:guid}/checkpoints/{checkpointId:guid}/complete":
            {
                var task = await TaskAsync("in_progress");
                var checkpoint = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select id from hrm.task_checkpoints where task_id = $1 limit 1", ct, task);
                markers.Add(checkpoint.ToString());
                return ($"/api/hrm/tasks/{task}/checkpoints/{checkpoint}/complete", Json(new { note = "Probe" }), markers);
            }

            case "POST /api/hrm/tasks/{id:guid}/refresh-assignees":
            {
                // A team task (the token user's direct team: one employee) and a second employee who joins the team afterwards, so the refresh has somebody to add.
                var (_, typeCode) = await TypeAsync();
                var draft = await DraftAsync(typeCode);
                await Recruitment.CareersSupport.ExecAsync(c, "update hrm.employment_assignments set manager_employment_id = $1 where employment_id = $2 and valid_to is null", ct, a.Punching, other);
                await CallAsync(HttpMethod.Post, $"/api/hrm/tasks/{draft}/assign", new { assignees = new[] { new { kind = "team", id = a.Punching } } });
                var joiner = await Recruitment.CareersSupport.ScalarAsync<Guid>(c,
                    "select id from hrm.employments where company_id = $1 and id not in ($2, $3) and status in ('active', 'on_notice') order by employee_no limit 1", ct, company, a.Punching, other);
                await Recruitment.CareersSupport.ExecAsync(c, "update hrm.employment_assignments set manager_employment_id = $1 where employment_id = $2 and valid_to is null", ct, a.Punching, joiner);
                markers.Add(joiner.ToString());
                return ($"/api/hrm/tasks/{draft}/refresh-assignees", Json(new { }), markers);
            }

            case "GET /api/hrm/my/task-activity":
                await TaskAsync("assigned");
                return ("/api/hrm/my/task-activity", null, markers);
            case "GET /api/hrm/employments/{id:guid}/task-activity":
                await TaskAsync("assigned");
                return ($"/api/hrm/employments/{a.Punching}/task-activity", null, markers);
            case "GET /api/hrm/task-map":
                return ($"/api/hrm/task-map?companyId={company}", null, markers);
            case "GET /api/hrm/task-reports/{code}":
                await TaskAsync("assigned");
                return ($"/api/hrm/task-reports/department-performance?companyId={company}", null, markers);
            case "GET /api/hrm/field-duty-assignments/sites": // G25: names of the company's sites
                return ($"/api/hrm/field-duty-assignments/sites?companyId={company}", null, markers);
            case "GET /api/hrm/field-duty-assignments":
            case "POST /api/hrm/field-duty-assignments":
            case "POST /api/hrm/field-duty-assignments/{id:guid}/cancel":
            {
                var body = new { employmentId = other, validFrom = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), area = new { latitude = 24.86m, longitude = 67.01m, radiusM = 300m } };
                markers.Add(other.ToString());
                if (endpoint.Method == "POST" && !endpoint.Pattern.EndsWith("/cancel", StringComparison.Ordinal))
                {
                    return ("/api/hrm/field-duty-assignments", Json(body), markers);
                }

                var duty = (await CallAsync(HttpMethod.Post, "/api/hrm/field-duty-assignments", body)).GetProperty("id").GetGuid();
                markers.Add(duty.ToString());
                return endpoint.Method == "GET"
                    ? ($"/api/hrm/field-duty-assignments?companyId={company}", null, markers)
                    : ($"/api/hrm/field-duty-assignments/{duty}/cancel", Json(new { reason = "Probe" }), markers);
            }

            default:
            {
                // The status actions and the reads of one task: A's task in the status the action needs.
                Assert.True(TaskStates.TryGetValue(action, out var state), "no task material for " + key);
                var task = await TaskAsync(state);
                object body = action switch
                {
                    "hold" or "cancel" or "reopen" or "close" => new { reason = "Probe" },
                    "cannot-perform" => new { blocker = "site_closed", comment = "Probe" },
                    "comments" => new { text = "Probe comment" },
                    "progress" => new { comment = "Probe progress" },
                    "submit" => new { summary = "Probe" },
                    _ => new { },
                };
                return (endpoint.Pattern.Replace("{id:guid}", task.ToString(), StringComparison.Ordinal), endpoint.Method == "GET" ? null : Json(body), markers);
            }
        }
    }
}
