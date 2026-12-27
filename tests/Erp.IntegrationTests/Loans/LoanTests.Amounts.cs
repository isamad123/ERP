using System.Net;
using System.Text.Json;

namespace Erp.IntegrationTests.Loans;

/// <summary>S1.93 (CR-219, R-2841, R-2842): who sees the amount of a loan request that follows its route.</summary>
public sealed partial class LoanTests
{
    [Fact]
    public async Task S193_GHR_06_FR_KRN_WFL_05_the_amount_of_a_loan_request_is_seen_by_whoever_decides_it_and_by_the_applicant_and_by_others_only_with_the_right_to_salaries()
    {
        const string Amount = "31234";
        var rig = await RigAsync();
        var type = await TypeAsync(rig, LoanParameters(new { requiresGuarantor = true }));
        var staff = await StaffAsync(rig, Today.AddYears(-2));
        var friend = await StaffAsync(rig, Today.AddYears(-2));
        var asked = await _h.PostAsync(staff.User, Loans, Ask(type, 31_234m, 3, null, rig.Period.Id, friend.Employment), Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var loan = asked.Json.GetProperty("id").GetGuid();
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.loans where id = $1", Ct, loan);
        Task<Guid> PendingAsync() => _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance);
        async Task<string> PageAsync(Guid user, string route)
        {
            var answer = await _h.GetAsync(user, route, Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, $"{route}: {answer.Body}");
            return answer.Body;
        }

        Task<long> LoggedAsync(Guid user) => _h.ScalarAsync<long>(
            "select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'wf.workflow_instances' and entity_id = $2 and 'context.principal' = any(fields)", Ct, user, instance);

        async Task<Guid> WatcherAsync(string[] permissions, string level)
        {
            var user = await _h.UserAsync(Ct);
            await _h.AssignAsync(user, await _h.RoleAsync(Ct, permissions, [("*", "all")], [("*", "class:salary", level)]), null, Today.AddDays(-1), null, Ct);
            return user;
        }

        // The person asked sees the amount while it is theirs to decide, and the look is logged; the inbox names no amount.
        var first = await PendingAsync();
        Assert.Contains(Amount, await PageAsync(staff.ManagerUser, $"/api/wf/tasks/{first}"), StringComparison.Ordinal);
        Assert.Equal(1L, await LoggedAsync(staff.ManagerUser));
        Assert.DoesNotContain(Amount, await PageAsync(staff.ManagerUser, "/api/wf/inbox"), StringComparison.Ordinal);
        Assert.DoesNotContain(Amount, await _h.ScalarAsync<string>("select coalesce(string_agg(payload::text, ' '), '') from wf.outbox_messages where payload::text like '%' || $1 || '%'", Ct, instance.ToString()), StringComparison.Ordinal);
        await ApproveTaskAsync(staff.ManagerUser, loan);

        // Afterwards it is somebody else's: the manager keeps the request and its history without the amount; the guarantor, whose turn it is, sees it.
        var decided = await PageAsync(staff.ManagerUser, $"/api/wf/tasks/{first}");
        Assert.DoesNotContain(Amount, decided, StringComparison.Ordinal);
        Assert.DoesNotContain("principal", decided, StringComparison.Ordinal);
        Assert.Contains("installments", decided, StringComparison.Ordinal);
        var consent = await PendingAsync();
        Assert.Contains(Amount, await PageAsync(friend.User, $"/api/wf/tasks/{consent}"), StringComparison.Ordinal);

        // The applicant typed it. Whoever watches requests needs the right to salaries for the loan itself; a masked amount is not shown.
        Assert.Contains(Amount, await PageAsync(staff.User, $"/api/wf/instances/{instance}"), StringComparison.Ordinal);
        string[] watch = ["wf.workflow_instances.read", "wf.workflow_history.read"];
        foreach (var watcher in new[] { await WatcherAsync(watch, "read_only"), await WatcherAsync([.. watch, "hrm.loans.read"], "hidden"), await WatcherAsync([.. watch, "hrm.loans.read"], "masked") })
        {
            var body = await PageAsync(watcher, $"/api/wf/instances/{instance}");
            Assert.DoesNotContain(Amount, body, StringComparison.Ordinal);
            Assert.Contains("installments", body, StringComparison.Ordinal);
            Assert.Equal(0L, await LoggedAsync(watcher));
        }

        var entitled = await WatcherAsync([.. watch, "hrm.loans.read"], "read_only");
        Assert.Contains(Amount, await PageAsync(entitled, $"/api/wf/instances/{instance}"), StringComparison.Ordinal);
        Assert.Equal(1L, await LoggedAsync(entitled));

        // The generated lists carry every value in one column, so they carry none.
        foreach (var route in new[] { $"/api/wf/workflow-instances/{instance}", "/api/wf/workflow-instances?limit=500", "/api/wf/workflow-history?limit=500" })
        {
            var body = JsonDocument.Parse(await PageAsync(entitled, route)).RootElement;
            var row = body.TryGetProperty("items", out var items) ? items[0] : body;
            Assert.False(row.TryGetProperty("context", out _) || row.TryGetProperty("details", out _), route);
        }

        // Decided in full: an approver of an earlier step does not see it either, and the applicant still does.
        await ApproveTaskAsync(friend.User, loan);
        await ApproveTaskAsync(rig.Finance, loan);
        Assert.DoesNotContain(Amount, await PageAsync(friend.User, $"/api/wf/tasks/{consent}"), StringComparison.Ordinal);
        Assert.Contains(Amount, await PageAsync(staff.User, $"/api/wf/instances/{instance}"), StringComparison.Ordinal);
    }
}
