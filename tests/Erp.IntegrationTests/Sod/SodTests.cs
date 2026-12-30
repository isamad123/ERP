using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Access;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Sod;

/// <summary>
/// Segregation of duties and temporary access (slice S1.63c Build items 13 to 17; FR-KRN-IAM-15, FR-KRN-IAM-16, FR-ADM-ROL-08) through the real API, the real
/// access engine and PostgreSQL, on a customer of its own licensed for <c>iam.sod</c>: rule changes wait for a second person; an assignment is refused by a
/// block rule and recorded, warned by a warn rule; group membership, group roles and role permission changes are checked too; the report lists who holds both
/// sides today and an acknowledgement is recorded; a temporary role works from its start and stops at its end on the injected clock, a held one names its
/// approver, and the job announces its end once. Each test uses its own pair of permissions, so the rules of one never meet another's people.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SodTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;
    private Guid _admin1;
    private Guid _admin2;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "sod");
        _h.Clock.Reset();
        await fx.SetClaimAsync(_h.Code, "addons", new JsonArray(SodCodes.Entitlement), Ct);
        var all = await _h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where retired_at is null", Ct);
        var adminRole = await _h.RoleAsync(Ct, all);
        _admin1 = await _h.UserAsync(Ct);
        _admin2 = await _h.UserAsync(Ct);
        await _h.AssignAsync(_admin1, adminRole, null, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(_admin2, adminRole, null, _h.Today.AddDays(-1), null, Ct);
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    /// <summary>Two permissions no other test of this class uses, both non-sensitive (so giving them is never held).</summary>
    private async Task<(string Left, string Right)> PairAsync(string left, string right)
    {
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from iam.permissions where code = any($1) and not is_sensitive and retired_at is null", Ct, (object)new[] { left, right }));
        return (left, right);
    }

    /// <summary>Adds a rule as admin 1 and approves it as admin 2 (the change is held: sensitive-role approval is on by default).</summary>
    private async Task<Guid> RuleAsync(string code, string severity, string scope, string left, string right)
    {
        var asked = await _h.PostAsync(_admin1, "/api/iam/sod/rules", new { code, name = new { en = code, ur = code }, severity, scope, left, right, reason = "test" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        var approved = await _h.PostAsync(_admin2, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "ok" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        return approved.Json.GetProperty("id").GetGuid();
    }

    private async Task<Answer> AssignAsync(Guid by, Guid user, Guid role, DateOnly? from = null, DateOnly? to = null) =>
        await _h.PostAsync(by, "/api/iam/user-roles", new { userId = user, roleId = role, validFrom = from, validTo = to, reason = "test" }, Ct);

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-15")]
    public async Task FR_KRN_IAM_15_a_rule_change_waits_for_a_second_person_who_is_not_the_requester()
    {
        var asked = await _h.PostAsync(_admin1, "/api/iam/sod/rules", new { suggestionCode = "kernel.roles_manage_assign", reason = "audit finding 12" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.sod_rules where code = 'kernel.roles_manage_assign'", Ct)); // nothing in force yet

        var own = await _h.PostAsync(_admin1, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, own.Status); // FR-XM-32
        var approved = await _h.PostAsync(_admin2, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "ok" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);

        var suggestions = await _h.GetAsync(_admin1, "/api/iam/sod/suggestions", Ct);
        var suggestion = suggestions.Json.GetProperty("items").EnumerateArray().Single(s => s.GetProperty("code").GetString() == "kernel.roles_manage_assign");
        Assert.Equal(approved.Json.GetProperty("id").GetGuid(), suggestion.GetProperty("activeRuleId").GetGuid());
        Assert.All(suggestions.Json.GetProperty("items").EnumerateArray().Where(s => s.GetProperty("code").GetString()!.StartsWith("hrm.", StringComparison.Ordinal)),
            s => Assert.Equal(JsonValueKind.Null, s.GetProperty("activeRuleId").ValueKind)); // shipped suggestions stay inactive until added (R-830)
        var rule = (await _h.GetAsync(_admin1, "/api/iam/sod/rules", Ct)).Json.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("code").GetString() == "kernel.roles_manage_assign");
        Assert.Equal("suggested", rule.GetProperty("source").GetString());
        Assert.True(rule.GetProperty("active").GetBoolean());

        // A second rule of the same code while one is in force is refused; ending it is held too.
        var again = await _h.PostAsync(_admin1, "/api/iam/sod/rules", new { suggestionCode = "kernel.roles_manage_assign", reason = "twice" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        var end = await _h.PostAsync(_admin1, $"/api/iam/sod/rules/{rule.GetProperty("id").GetGuid()}/end", new { reason = "not needed" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, end.Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(_admin2, $"/api/iam/maker-checker-requests/{end.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "ok" }, Ct)).Status);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.sod_rules where code = 'kernel.roles_manage_assign' and (valid_to is null or valid_to > $1)", Ct, _h.Today));
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-15")]
    public async Task FR_KRN_IAM_15_a_block_rule_refuses_an_assignment_names_the_rule_and_records_the_refusal()
    {
        var (left, right) = await PairAsync("org.branches.read", "org.locations.read");
        var ruleId = await RuleAsync("test.block_branches", "block", "user", left, right);
        var leftRole = await _h.RoleAsync(Ct, [left]);
        var rightRole = await _h.RoleAsync(Ct, [right]);
        var user = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Created, (await AssignAsync(_admin1, user, leftRole)).Status);

        var refused = await AssignAsync(_admin1, user, rightRole);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal(SodCodes.ErrorConflict, refused.Text("title"));
        var hit = Assert.Single(refused.Json.GetProperty("sod").EnumerateArray());
        Assert.Equal("test.block_branches", hit.GetProperty("code").GetString());
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.user_roles where user_id = $1 and role_id = $2", Ct, user, rightRole));
        Assert.Equal(1L, await _h.ScalarAsync<long>(
            "select count(*) from iam.sod_findings where rule_id = $1 and user_id = $2 and kind = 'assignment' and outcome = 'refused' and action = 'iam.role.assign' and created_by = $3",
            Ct, ruleId, user, _admin1));

        // A temporary role that ends before the other starts never overlaps: allowed (FR-KRN-IAM-16 with the rule's periods).
        var other = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Created, (await AssignAsync(_admin1, other, leftRole, _h.Today, _h.Today.AddDays(5))).Status);
        Assert.Equal(HttpStatusCode.Created, (await AssignAsync(_admin1, other, rightRole, _h.Today.AddDays(5), null)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssignAsync(_admin1, other, rightRole, _h.Today.AddDays(4), _h.Today.AddDays(5))).Status);

        // The findings list shows the refusal with the person's name.
        var findings = await _h.GetAsync(_admin2, $"/api/iam/sod/findings?userId={user}", Ct);
        var finding = Assert.Single(findings.Json.GetProperty("items").EnumerateArray());
        Assert.Equal("refused", finding.GetProperty("outcome").GetString());
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-15")]
    public async Task FR_KRN_IAM_15_a_warn_rule_lets_the_assignment_through_warns_the_assigner_and_records_it()
    {
        var (left, right) = await PairAsync("cfg.labels.read", "cfg.option_lists.read");
        var ruleId = await RuleAsync("test.warn_labels", "warn", "user", left, right);
        var user = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Created, (await AssignAsync(_admin1, user, await _h.RoleAsync(Ct, [left]))).Status);
        var warned = await AssignAsync(_admin1, user, await _h.RoleAsync(Ct, [right]));
        Assert.Equal(HttpStatusCode.Created, warned.Status);
        Assert.Equal("test.warn_labels", Assert.Single(warned.Json.GetProperty("warnings").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from iam.sod_findings where rule_id = $1 and user_id = $2 and outcome = 'warned'", Ct, ruleId, user));
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-15")]
    public async Task FR_KRN_IAM_15_group_membership_group_roles_and_role_permissions_are_checked_like_assignments()
    {
        var (left, right) = await PairAsync("org.org_units.read", "org.org_unit_types.read");
        await RuleAsync("test.block_units", "block", "user", left, right);
        var leftRole = await _h.RoleAsync(Ct, [left]);
        var rightRole = await _h.RoleAsync(Ct, [right]);
        var user = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Created, (await AssignAsync(_admin1, user, leftRole)).Status);

        // Joining a group that gives the other side.
        var group = (await _h.PostAsync(_admin1, "/api/iam/user-groups", new { code = "g" + Guid.NewGuid().ToString("N")[..10], name = new { en = "G", ur = "G" } }, Ct)).Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(_admin1, $"/api/iam/user-groups/{group}/roles", new { roleId = rightRole, reason = "test" }, Ct)).Status);
        var join = await _h.PostAsync(_admin1, $"/api/iam/user-groups/{group}/members", new { userId = user }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, join.Status);
        Assert.Equal(SodCodes.ErrorConflict, join.Text("title"));

        // A group with a member holding one side cannot be given the other.
        var group2 = (await _h.PostAsync(_admin1, "/api/iam/user-groups", new { code = "g" + Guid.NewGuid().ToString("N")[..10], name = new { en = "G2", ur = "G2" } }, Ct)).Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(_admin1, $"/api/iam/user-groups/{group2}/members", new { userId = user }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(_admin1, $"/api/iam/user-groups/{group2}/roles", new { roleId = rightRole, reason = "test" }, Ct)).Status);

        // Adding the other side to a role the person holds.
        var changed = await _h.PutAsync(_admin1, $"/api/iam/roles/{leftRole}/permissions", new { permissions = new[] { left, right }, reason = "test" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, changed.Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from iam.role_permissions where role_id = $1", Ct, leftRole));
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from iam.sod_findings f join iam.sod_rules r on r.id = f.rule_id where r.code = 'test.block_units' and f.outcome = 'refused'", Ct));
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-ROL-08")]
    public async Task FR_ADM_ROL_08_the_report_lists_people_who_hold_both_sides_today_and_an_acknowledgement_is_recorded()
    {
        var (left, right) = await PairAsync("ref.banks.read", "ref.calendars.read");
        var both = await _h.UserAsync(Ct);
        var leftOnly = await _h.UserAsync(Ct);
        var ended = await _h.UserAsync(Ct);
        var leftRole = await _h.RoleAsync(Ct, [left]);
        var rightRole = await _h.RoleAsync(Ct, [right]);
        // Given before the rule existed (as the database owner would), so the report is the only place they show.
        await _h.AssignAsync(both, leftRole, null, _h.Today.AddDays(-5), null, Ct);
        await _h.AssignAsync(both, rightRole, null, _h.Today.AddDays(-5), null, Ct);
        await _h.AssignAsync(leftOnly, leftRole, null, _h.Today.AddDays(-5), null, Ct);
        await _h.AssignAsync(ended, leftRole, null, _h.Today.AddDays(-5), null, Ct);
        await _h.AssignAsync(ended, rightRole, null, _h.Today.AddDays(-5), _h.Today, Ct); // ended today: not held any more
        var ruleId = await RuleAsync("test.block_banks", "block", "user", left, right);

        var lines = (await _h.GetAsync(_admin1, "/api/iam/sod/conflicts", Ct)).Json.GetProperty("items").EnumerateArray()
            .Where(l => l.GetProperty("ruleId").GetGuid() == ruleId && new[] { both, leftOnly, ended }.Contains(l.GetProperty("userId").GetGuid())).ToList(); // the test's admins hold every permission
        Assert.Contains((await _h.GetAsync(_admin1, "/api/iam/sod/conflicts", Ct)).Json.GetProperty("items").EnumerateArray(), l => l.GetProperty("userId").GetGuid() == _admin1);
        var line = Assert.Single(lines);
        Assert.Equal(both, line.GetProperty("userId").GetGuid());
        Assert.Equal(JsonValueKind.Null, line.GetProperty("acknowledgedAt").ValueKind);

        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(_admin1, "/api/iam/sod/conflicts/acknowledge", new { ruleId, userId = leftOnly, note = "x" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(_admin1, "/api/iam/sod/conflicts/acknowledge", new { ruleId, userId = both, note = " " }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(_admin1, "/api/iam/sod/conflicts/acknowledge", new { ruleId, userId = both, note = "small branch, reviewed monthly" }, Ct)).Status);
        line = (await _h.GetAsync(_admin1, "/api/iam/sod/conflicts", Ct)).Json.GetProperty("items").EnumerateArray().Single(l => l.GetProperty("ruleId").GetGuid() == ruleId && l.GetProperty("userId").GetGuid() == both);
        Assert.Equal("small branch, reviewed monthly", line.GetProperty("acknowledgedNote").GetString());
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from iam.sod_findings where rule_id = $1 and user_id = $2 and kind = 'report' and outcome = 'acknowledged'", Ct, ruleId, both));

        // Review S1.63c L5: a new version of the rule (severity changed the next day, so the version of today ends and a new one starts) keeps the
        // acknowledgement; it belongs to the rule's code and sides, not to one version.
        _h.Clock.Advance(TimeSpan.FromDays(1));
        var version = (await _h.GetAsync(_admin1, "/api/iam/sod/rules", Ct)).Json.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == ruleId).GetProperty("rowVersion").GetInt64();
        var change = await _h.PutAsync(_admin1, $"/api/iam/sod/rules/{ruleId}", new { severity = "warn", reason = "monthly review instead", rowVersion = version }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, change.Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(_admin2, $"/api/iam/maker-checker-requests/{change.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "ok" }, Ct)).Status);
        line = (await _h.GetAsync(_admin1, "/api/iam/sod/conflicts", Ct)).Json.GetProperty("items").EnumerateArray().Single(l => l.GetProperty("ruleCode").GetString() == "test.block_banks" && l.GetProperty("userId").GetGuid() == both);
        Assert.Equal("warn", line.GetProperty("severity").GetString());
        Assert.NotEqual(ruleId, line.GetProperty("ruleId").GetGuid());
        Assert.Equal("small branch, reviewed monthly", line.GetProperty("acknowledgedNote").GetString());

        // A finding is never changed or removed (append-only, also for the database owner).
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update iam.sod_findings set note = 'changed' where rule_id = $1", Ct, ruleId));
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-15")]
    public async Task FR_KRN_IAM_15_without_the_licence_rules_in_force_still_apply_and_can_be_read_and_ended_but_none_added()
    {
        // R-833 as amended by review S1.63c M2 (R-849): a control never lapses with the licence, and the customer can still see and lift it.
        var (left, right) = await PairAsync("org.org_hierarchies.read", "org.org_unit_links.read");
        var ruleId = await RuleAsync("test.block_hierarchies", "block", "user", left, right);
        var user = await _h.UserAsync(Ct);
        var rightRole = await _h.RoleAsync(Ct, [right]);
        Assert.Equal(HttpStatusCode.Created, (await AssignAsync(_admin1, user, await _h.RoleAsync(Ct, [left]))).Status);
        var before = await fx.SetClaimAsync(_h.Code, "addons", new JsonArray(), Ct);
        try
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await AssignAsync(_admin1, user, rightRole)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(_admin1, "/api/iam/sod/rules", new { suggestionCode = "hrm.pay_run_same_run", reason = "x" }, Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(_admin1, "/api/iam/sod/suggestions", Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(_admin1, $"/api/iam/sod/impact?scope=user&left={left}&right={right}", Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(_admin1, $"/api/iam/sod/rules/{ruleId}", new { severity = "warn", reason = "x", rowVersion = 1 }, Ct)).Status);

            var rules = await _h.GetAsync(_admin1, "/api/iam/sod/rules", Ct);
            Assert.Equal(HttpStatusCode.OK, rules.Status);
            Assert.Contains(rules.Json.GetProperty("items").EnumerateArray(), r => r.GetProperty("id").GetGuid() == ruleId);
            Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(_admin1, "/api/iam/sod/conflicts", Ct)).Status);
            var findings = await _h.GetAsync(_admin1, $"/api/iam/sod/findings?userId={user}", Ct);
            Assert.Equal(HttpStatusCode.OK, findings.Status);
            Assert.Single(findings.Json.GetProperty("items").EnumerateArray());

            var end = await _h.PostAsync(_admin1, $"/api/iam/sod/rules/{ruleId}/end", new { reason = "add-on ended" }, Ct);
            Assert.Equal(HttpStatusCode.Accepted, end.Status);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(_admin2, $"/api/iam/maker-checker-requests/{end.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "ok" }, Ct)).Status);
            // A version that began today and has findings ends tomorrow (its period is never empty, R-834); from then on it no longer refuses.
            _h.Clock.Advance(TimeSpan.FromDays(1));
            Assert.Equal(HttpStatusCode.Created, (await AssignAsync(_admin1, user, rightRole)).Status); // lifted
        }
        finally
        {
            await fx.RestoreClaimsAsync(_h.Code, before, CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-15")]
    public async Task FR_KRN_IAM_15_two_changes_sent_together_never_give_one_person_both_sides_of_a_block_rule()
    {
        // Review S1.63c H1 (R-848): the gate takes one customer-wide lock before it reads what a person holds. The test holds that lock itself, sends both
        // changes, waits until both wait for it (a rendezvous, no timing), lets go: exactly one passes and the other is refused and recorded.
        var (left, right) = await PairAsync("cfg.numbering_schemes.read", "cfg.numbering_voids.read");
        var ruleId = await RuleAsync("test.block_numbering", "block", "user", left, right);
        var leftRole = await _h.RoleAsync(Ct, [left]);
        var rightRole = await _h.RoleAsync(Ct, [right]);

        // Two assignments.
        var first = await _h.UserAsync(Ct);
        var (a, b) = await TogetherAsync(() => AssignAsync(_admin1, first, leftRole), () => AssignAsync(_admin2, first, rightRole));
        OnePassesOneRefused(a, b);

        // An assignment and joining a group that gives the other side.
        var second = await _h.UserAsync(Ct);
        var group = (await _h.PostAsync(_admin1, "/api/iam/user-groups", new { code = "g" + Guid.NewGuid().ToString("N")[..10], name = new { en = "G", ur = "G" } }, Ct)).Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(_admin1, $"/api/iam/user-groups/{group}/roles", new { roleId = rightRole, reason = "test" }, Ct)).Status);
        (a, b) = await TogetherAsync(() => AssignAsync(_admin1, second, leftRole), () => _h.PostAsync(_admin2, $"/api/iam/user-groups/{group}/members", new { userId = second }, Ct));
        OnePassesOneRefused(a, b);

        // A permission added to a role the person holds, and an assignment of the other side.
        var third = await _h.UserAsync(Ct);
        var neutral = await _h.RoleAsync(Ct, ["cfg.setup_tasks.read"]);
        Assert.Equal(HttpStatusCode.Created, (await AssignAsync(_admin1, third, neutral)).Status);
        (a, b) = await TogetherAsync(
            () => _h.PutAsync(_admin1, $"/api/iam/roles/{neutral}/permissions", new { permissions = new[] { "cfg.setup_tasks.read", right }, reason = "test" }, Ct),
            () => AssignAsync(_admin2, third, leftRole));
        OnePassesOneRefused(a, b);

        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from iam.sod_findings where rule_id = $1 and outcome = 'refused'", Ct, ruleId));
        var lines = (await _h.GetAsync(_admin1, "/api/iam/sod/conflicts", Ct)).Json.GetProperty("items").EnumerateArray();
        Assert.DoesNotContain(lines, l => l.GetProperty("ruleId").GetGuid() == ruleId && new[] { first, second, third }.Contains(l.GetProperty("userId").GetGuid()));
    }

    private async Task<(Answer First, Answer Second)> TogetherAsync(Func<Task<Answer>> first, Func<Task<Answer>> second)
    {
        await using var holder = await _h.OwnerAsync(ct: Ct);
        await AccessHarness.ExecAsync(holder, "select pg_advisory_lock($1)", Ct, Erp.Kernel.Infrastructure.Access.SodStore.GateLock);
        var one = Task.Run(first, Ct);
        var two = Task.Run(second, Ct);
        while (await AccessHarness.ScalarAsync<long>(holder, """
            select count(*) from pg_locks where locktype = 'advisory' and not granted and database = (select oid from pg_database where datname = current_database())
            """, Ct) < 2)
        {
            Assert.False(one.IsCompleted, one.IsCompleted ? "first answered without waiting for the gate: " + (await one).Body : null);
            Assert.False(two.IsCompleted, two.IsCompleted ? "second answered without waiting for the gate: " + (await two).Body : null);
            await Task.Delay(20, Ct);
        }

        await AccessHarness.ExecAsync(holder, "select pg_advisory_unlock($1)", Ct, Erp.Kernel.Infrastructure.Access.SodStore.GateLock);
        return (await one, await two);
    }

    private static void OnePassesOneRefused(Answer a, Answer b)
    {
        var statuses = new[] { a, b };
        Assert.Single(statuses, x => x.Status == HttpStatusCode.Forbidden && x.Text("title") == SodCodes.ErrorConflict);
        Assert.Single(statuses, x => (int)x.Status is >= 200 and < 300);
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-15")]
    public async Task FR_KRN_IAM_15_the_impact_of_a_rule_names_the_roles_holding_both_sides_and_no_shipped_suggestion_refuses_a_shipped_role()
    {
        // Review S1.63c M1: before a rule is asked for, the screen shows the roles that alone hold both sides (nobody could be given them under a refusing
        // rule) and how many people hold both; the approver of the held rule sees the same. No shipped suggestion that refuses makes a shipped role unassignable.
        var (left, right) = await PairAsync("cfg.pack_items.read", "cfg.installed_packs.read");
        var both = await _h.RoleAsync(Ct, [left, right]);
        var leftOnly = await _h.RoleAsync(Ct, [left]);
        var person = await _h.UserAsync(Ct);
        await _h.AssignAsync(person, both, null, _h.Today.AddDays(-1), null, Ct);
        var impact = await _h.GetAsync(_admin1, $"/api/iam/sod/impact?scope=user&left={left}&right={right}", Ct);
        Assert.Equal(HttpStatusCode.OK, impact.Status);
        var roles = impact.Json.GetProperty("roles").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(both, roles);
        Assert.DoesNotContain(leftOnly, roles);
        Assert.True(impact.Json.GetProperty("people").GetInt32() >= 3); // the person and the test's two administrators
        Assert.Empty((await _h.GetAsync(_admin1, "/api/iam/sod/impact?scope=document&left=create:hrm.pay_runs&right=approve:hrm.pay_run", Ct)).Json.GetProperty("roles").EnumerateArray());

        var bothCode = await _h.ScalarAsync<string>("select code from iam.roles where id = $1", Ct, both);
        var asked = await _h.PostAsync(_admin1, "/api/iam/sod/rules", new { code = "test.impact_packs", name = new { en = "P", ur = "P" }, severity = "block", scope = "user", left, right, reason = "x" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        var pending = (await _h.GetAsync(_admin2, "/api/iam/maker-checker-requests/pending", Ct)).Json.GetProperty("toDecide").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == request);
        var details = pending.GetProperty("details").EnumerateArray().ToList();
        Assert.Contains(details.Single(d => d.GetProperty("label").GetString() == "changes.detail.sodRolesBoth").GetProperty("items").EnumerateArray(),
            i => i.GetString() == bothCode);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(_admin2, $"/api/iam/maker-checker-requests/{request}/reject", new { reason = "not now" }, Ct)).Status);

        foreach (var suggestion in (await _h.GetAsync(_admin1, "/api/iam/sod/suggestions", Ct)).Json.GetProperty("items").EnumerateArray().Where(s => s.GetProperty("scope").GetString() == "user"))
        {
            var shipped = (await _h.GetAsync(_admin1, $"/api/iam/sod/impact?scope=user&left={suggestion.GetProperty("left").GetString()}&right={suggestion.GetProperty("right").GetString()}", Ct))
                .Json.GetProperty("roles").EnumerateArray().Where(r => r.GetProperty("baseline").GetBoolean()).Select(r => r.GetProperty("code").GetString()).ToList();
            if (shipped.Count > 0)
            {
                Assert.True(suggestion.GetProperty("severity").GetString() == "warn", $"{suggestion.GetProperty("code").GetString()} refuses, but the shipped role(s) {string.Join(", ", shipped)} hold both sides");
            }
        }
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-15")]
    public async Task FR_KRN_IAM_15_every_shipped_suggestion_names_what_exists_so_it_can_fire()
    {
        using var scope = _h.App.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<Erp.Kernel.Infrastructure.Access.SodCatalog>();
        var routes = scope.ServiceProvider.GetRequiredService<Erp.Kernel.Infrastructure.Workflow.WorkflowCatalog>();
        var held = scope.ServiceProvider.GetServices<IHeldChangeHandler>().Select(h => h.Kind).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(12, catalog.All.Count); // kernel 2, HR 10 (R-830; the travel advance pair, R-2134; cases and their auditor, R-3258)
        foreach (var suggestion in catalog.All)
        {
            foreach (var side in new[] { suggestion.Left, suggestion.Right })
            {
                if (suggestion.Scope == "user")
                {
                    Assert.True(await _h.ScalarAsync<bool>("select exists (select 1 from iam.permissions where code = $1 and retired_at is null)", Ct, side), $"{suggestion.Code}: {side}");
                    continue;
                }

                var (verb, target) = Erp.Kernel.Application.Access.SodRuleSet.ParseAction(side) ?? throw new InvalidOperationException(side);
                var known = verb is "create" or "change"
                    ? await _h.ScalarAsync<bool>("select to_regclass($1) is not null", Ct, target)
                    : routes.Find(target) is not null || held.Contains(target);
                Assert.True(known, $"{suggestion.Code}: {side}");
            }
        }
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-16")]
    public async Task FR_KRN_IAM_16_a_temporary_role_works_from_its_start_and_stops_at_its_end()
    {
        var role = await _h.RoleAsync(Ct, ["org.companies.read"]);
        var user = await _h.UserAsync(Ct);
        var tomorrow = _h.Today.AddDays(1);
        Assert.Equal(HttpStatusCode.Created, (await AssignAsync(_admin1, user, role, tomorrow, tomorrow.AddDays(3))).Status);
        try
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(user, "/api/org/companies", Ct)).Status); // not yet started
            _h.Clock.Advance(TimeSpan.FromDays(1));
            Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, "/api/org/companies", Ct)).Status);
            _h.Clock.Advance(TimeSpan.FromDays(2));
            Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, "/api/org/companies", Ct)).Status); // its last day
            _h.Clock.Advance(TimeSpan.FromDays(1));
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(user, "/api/org/companies", Ct)).Status); // the end date: stopped, no job needed
            var line = (await _h.GetAsync(_admin1, $"/api/iam/users/{user}/access", Ct)).Json.GetProperty("roles").EnumerateArray().Single();
            Assert.False(line.GetProperty("inForce").GetBoolean());
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-16")]
    public async Task FR_KRN_IAM_16_a_held_temporary_role_names_who_asked_and_who_approved_and_its_end_is_announced_once()
    {
        var role = await _h.RoleAsync(Ct, [AccessControlPermissions.Preview]); // sensitive: held for a second person
        var user = await _h.UserAsync(Ct);
        var asked = await AssignAsync(_admin1, user, role, _h.Today, _h.Today.AddDays(2));
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        var approved = await _h.PostAsync(_admin2, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "covering leave" }, Ct);
        Assert.Equal(HttpStatusCode.OK, approved.Status);
        var assignment = approved.Json.GetProperty("id").GetGuid();
        Assert.Equal(_admin1, await _h.ScalarAsync<Guid>("select created_by from iam.user_roles where id = $1", Ct, assignment));
        Assert.Equal(_admin2, await _h.ScalarAsync<Guid>("select approved_by from iam.user_roles where id = $1", Ct, assignment));
        var line = (await _h.GetAsync(_admin1, $"/api/iam/users/{user}/access", Ct)).Json.GetProperty("roles").EnumerateArray().Single();
        Assert.Equal(_admin2, line.GetProperty("approvedBy").GetGuid());
        Assert.Equal(_admin1, line.GetProperty("assignedBy").GetGuid());

        var clock = new TestClock();
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, clock, Ct);
        var worker = jobs.Worker();
        await jobs.QueueAsync(TemporaryAccessCodes.ReminderJob, ct: Ct);
        await jobs.RunUntilIdleAsync(worker, Ct);
        await jobs.QueueAsync(TemporaryAccessCodes.ReminderJob, ct: Ct);
        await jobs.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(1L, await jobs.ScalarAsync<long>("select count(*) from iam.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, null, TemporaryAccessCodes.EventExpiring, assignment));
        var payload = JsonDocument.Parse(await jobs.ScalarAsync<string>("select payload::text from iam.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, null, TemporaryAccessCodes.EventExpiring, assignment)).RootElement;
        var recipients = payload.GetProperty("recipients").EnumerateArray().Select(r => r.GetGuid()).ToHashSet();
        Assert.True(recipients.SetEquals([user, _admin1, _admin2]));

        // A new end date is announced again when it comes near.
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(_admin1, $"/api/iam/user-roles/{assignment}/end", new { endDate = _h.Today.AddDays(1), reason = "back early" }, Ct)).Status);
    }
}
