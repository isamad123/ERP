using System.Net;
using Erp.Hrm.Infrastructure.Employments;
using Erp.IntegrationTests.Tenancy;
using Npgsql;
using static Erp.IntegrationTests.Workflow.WorkflowRig;

namespace Erp.IntegrationTests.Employments;

/// <summary>
/// X4 (CR-264, R-3890 to R-3892; FR-XM-32, FR-HRM-EMP-13): "one's own" is judged by the person. One person has two employments, the second without a sign-in of its own or with another one; the approval
/// engine and the maker-checker requests keep the person from deciding by whatever account. The flows of HR that ask for themselves have their cases beside their own tests ("own_by_another_employment").
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class OwnEmploymentTests(TenancyFixture fx) : IAsyncLifetime
{
    private Workflow.WorkflowRig _w = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _w = await ForAsync(fx);
        _w.H.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>An employment of a person; a further one of the same person when <paramref name="person"/> is given.</summary>
    private async Task<(Guid Id, Guid Person)> EmploymentAsync(Guid? user, Guid? person = null)
    {
        var values = new Dictionary<string, object?> { ["user_ref"] = user, ["status"] = "active", ["is_primary"] = person is null };
        if (person is { } p)
        {
            values["person_id"] = p;
        }

        var row = await _w.H.RowAsync("hrm.employments", await _w.H.CompanyAsync(Ct), values, Ct);
        return ((Guid)row["id"]!, (Guid)row["person_id"]!);
    }

    /// <summary>A person with two sign-ins, each on an employment of its own; both may decide.</summary>
    private async Task<(Guid One, Guid Other, Guid Colleague, string Role)> PersonAsync()
    {
        var (one, other, colleague) = (await _w.UserAsync(Ct), await _w.UserAsync(Ct), await _w.UserAsync(Ct));
        var (_, person) = await EmploymentAsync(one);
        await EmploymentAsync(other, person);
        await EmploymentAsync(colleague);
        return (one, other, colleague, (await _w.DecidingRoleAsync(Ct, one, other, colleague)).Code);
    }

    [Fact]
    public async Task FR_XM_32_FR_KRN_WFL_03_X4_a_request_is_never_decided_by_another_account_of_its_requester_or_of_the_person_it_is_about()
    {
        var (one, other, colleague, role) = await PersonAsync();
        await _w.ActivateRouteAsync(await _w.AdminAsync(Ct), Expense, Route(Step("only", RoleApprover(role))), Ct);
        var company = await _w.H.DefaultCompanyAsync(Ct);
        var clerk = await _w.UserAsync(Ct, "business_user");
        foreach (var (asker, about) in new (Guid, Guid[]?)[] { (one, null), (clerk, [one]) })
        {
            var instance = InstanceOf(await _w.StartAsync(asker, Expense, company, new { amount = "10.00", category = "travel" }, about, ct: Ct));
            var task = Assert.Single(await _w.OpenTasksAsync(instance, Ct));
            Assert.DoesNotContain(task, await _w.InboxAsync(other, Ct));
            Assert.Contains(task, await _w.InboxAsync(colleague, Ct));
            foreach (var step in new[] { "claim", "approve", "reject", "return" })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await _w.PostAsync(other, $"/api/wf/tasks/{task}/{step}", new { comment = "mine", reason = "mine" }, Ct)).Status);
            }

            Assert.Equal(HttpStatusCode.NotFound, (await _w.GetAsync(other, $"/api/wf/tasks/{task}", Ct)).Status);
            Assert.Equal("running", await _w.StatusAsync(instance, Ct));
            var decided = await _w.PostAsync(colleague, $"/api/wf/tasks/{task}/approve", new { }, Ct);
            Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
            Assert.Equal("approved", await _w.StatusAsync(instance, Ct));
        }
    }

    [Fact]
    public async Task FR_XM_32_X4_a_sign_in_given_to_the_person_while_the_request_runs_counts_at_the_decision()
    {
        var (one, later, colleague) = (await _w.UserAsync(Ct), await _w.UserAsync(Ct), await _w.UserAsync(Ct));
        var (_, person) = await EmploymentAsync(one);
        var role = (await _w.DecidingRoleAsync(Ct, later, colleague)).Code;
        await _w.ActivateRouteAsync(await _w.AdminAsync(Ct), Expense, Route(Step("only", RoleApprover(role))), Ct);
        var instance = InstanceOf(await _w.StartAsync(one, Expense, await _w.H.DefaultCompanyAsync(Ct), new { amount = "10.00", category = "travel" }, ct: Ct));
        var task = Assert.Single(await _w.OpenTasksAsync(instance, Ct));
        Assert.Contains(task, await _w.InboxAsync(later, Ct)); // still somebody else

        await EmploymentAsync(later, person);
        Assert.DoesNotContain(task, await _w.InboxAsync(later, Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await _w.PostAsync(later, $"/api/wf/tasks/{task}/approve", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _w.PostAsync(colleague, $"/api/wf/tasks/{task}/approve", new { }, Ct)).Status);
    }

    [Fact]
    public async Task FR_XM_32_X4_a_step_left_with_the_person_alone_goes_to_its_fallback_and_never_approves_itself()
    {
        var (one, other, colleague, _) = await PersonAsync();
        var alone = (await _w.DecidingRoleAsync(Ct, other)).Code;
        var fallback = (await _w.DecidingRoleAsync(Ct, colleague)).Code;
        await _w.ActivateRouteAsync(await _w.AdminAsync(Ct), Expense, Route(Step("only", RoleApprover(alone), fallback: RoleApprover(fallback))), Ct);
        var instance = InstanceOf(await _w.StartAsync(one, Expense, await _w.H.DefaultCompanyAsync(Ct), new { amount = "10.00", category = "travel" }, ct: Ct));
        var task = Assert.Single(await _w.OpenTasksAsync(instance, Ct));
        Assert.Equal("running", await _w.StatusAsync(instance, Ct));
        Assert.DoesNotContain(task, await _w.InboxAsync(other, Ct));
        Assert.Contains(task, await _w.InboxAsync(colleague, Ct));
    }

    [Fact]
    public async Task FR_XM_32_FR_KRN_IAM_14_X4_a_held_change_is_never_decided_by_another_account_of_whoever_asked()
    {
        var (one, other, colleague) = (await _w.AdminAsync(Ct), await _w.AdminAsync(Ct), await _w.AdminAsync(Ct));
        var (_, person) = await EmploymentAsync(one);
        await EmploymentAsync(other, person);
        var target = await _w.UserAsync(Ct);
        var role = await _w.H.ScalarAsync<Guid>("select id from iam.roles where code = 'tenant_admin'", Ct);
        var asked = await _w.PostAsync(one, "/api/iam/user-roles", new { userId = target, roleId = role, reason = "TEST second administrator" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        var shown = (await _w.GetAsync(other, "/api/iam/maker-checker-requests/pending", Ct)).Json.GetProperty("toDecide").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == request);
        Assert.Equal("errors.maker_checker.own_request", shown.GetProperty("approveProblem").GetString());
        foreach (var step in new[] { "approve", "reject" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await _w.PostAsync(other, $"/api/iam/maker-checker-requests/{request}/{step}", new { reason = "mine" }, Ct)).Status);
        }

        var decided = await _w.PostAsync(colleague, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
    }

    [Fact]
    public void FR_XM_32_X4_every_approval_type_of_HR_says_whose_document_it_is_or_why_it_is_nobodys()
    {
        using var manifest = typeof(HrmPersonAccounts).Assembly.GetManifestResourceStream(typeof(HrmPersonAccounts).Assembly.GetManifestResourceNames().Single(n => n.EndsWith("Access.workflow.json", StringComparison.Ordinal)))!;
        using var json = System.Text.Json.JsonDocument.Parse(manifest);
        var types = json.RootElement.GetProperty("document_types").EnumerateArray().Select(t => t.GetProperty("code").GetString()!).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(types, HrmPersonAccounts.Documents.Keys.Concat(HrmPersonAccounts.AboutNobody.Keys).Order(StringComparer.Ordinal));
        Assert.All(HrmPersonAccounts.AboutNobody.Values, reason => Assert.True(reason.Length > 10));
    }

    public static TheoryData<string> Types => [.. HrmPersonAccounts.Documents.Keys.Order(StringComparer.Ordinal)];

    /// <summary>The table a document stands in and the column that names the person: a query that names another one finds nobody and fails here.</summary>
    private static readonly Dictionary<string, (string Table, string Column, string? Child)> Special = new(StringComparer.Ordinal)
    {
        ["hrm.settlement_writeoff"] = ("hrm.final_settlements", "employment_id", "hrm.final_settlement_items.settlement_id"),
        ["hrm.task_review"] = ("hrm.task_assignees", "employment_id", "task_id"),
        ["hrm.bulk_update"] = ("hrm.bulk_update_items", "employment_id", "bulk_update_id"),
        ["hrm.bulk_update_rollback"] = ("hrm.bulk_update_items", "employment_id", "bulk_update_id"),
        ["hrm.pay_run"] = ("hrm.pay_run_employees", "employment_id", "pay_run_id"),
    };

    [Theory]
    [MemberData(nameof(Types))]
    public async Task FR_XM_32_X4_a_document_finds_every_account_of_its_person_also_when_its_employment_has_none(string type)
    {
        var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var (_, person) = await EmploymentAsync(first);
        await EmploymentAsync(second, person);
        var (bare, _) = await EmploymentAsync(null, person); // the employment the document is about: it has no sign-in of its own
        var company = await _w.H.ScalarAsync<Guid>("select company_id from hrm.employments where id = $1", Ct, bare);

        string database;
        await using (var named = await _w.H.OwnerAsync(null, Ct))
        {
            database = named.Database;
        }

        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = database }.ConnectionString); // the server's administrator, in one transaction that is rolled back
        await c.OpenAsync(Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await using (var free = new NpgsqlCommand("set local session_replication_role = replica", c, tx))
        {
            await free.ExecuteNonQueryAsync(Ct); // only the columns the query reads matter here, not the rules of thirty tables
        }

        async Task<Guid> RowAsync(string table, Dictionary<string, object?> values)
        {
            var columns = new List<string>();
            var parameters = new List<NpgsqlParameter>();
            await using (var required = new NpgsqlCommand("select column_name, udt_name from information_schema.columns where table_schema = 'hrm' and table_name = $1 and is_nullable = 'NO' and column_default is null and is_generated = 'NEVER'", c, tx) { Parameters = { new() { Value = table[4..] } } })
            await using (var r = await required.ExecuteReaderAsync(Ct))
            {
                while (await r.ReadAsync(Ct))
                {
                    if (!values.ContainsKey(r.GetString(0)))
                    {
                        values[r.GetString(0)] = r.GetString(1) switch
                        {
                            "uuid" => r.GetString(0) == "company_id" ? company : Guid.CreateVersion7(),
                            "date" => new DateOnly(2030, 1, 1), "timestamptz" => DateTime.UtcNow, "int4" => 1, "int8" => 1L, "numeric" => 1m, "bool" => false, "bytea" => new byte[] { 1 },
                            "_uuid" => Array.Empty<Guid>(), "_text" => Array.Empty<string>(), "jsonb" => new Json("{}"), _ => null,
                        };
                    }
                }
            }

            foreach (var (name, value) in values.ToList())
            {
                columns.Add(name);
                parameters.Add(value is Json j ? new NpgsqlParameter { Value = j.Text, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb } : new NpgsqlParameter { Value = value ?? "x" });
            }

            await using var checks = new NpgsqlCommand($"select string_agg(format('alter table {table} drop constraint %I cascade', conname), ';') from pg_constraint where conrelid = '{table}'::regclass and contype = 'c' and conparentid = 0", c, tx);
            if (await checks.ExecuteScalarAsync(Ct) is string drop)
            {
                await using var drops = new NpgsqlCommand(drop, c, tx);
                await drops.ExecuteNonQueryAsync(Ct); // rolled back with everything else
            }

            await using var insert = new NpgsqlCommand($"insert into {table} ({string.Join(", ", columns)}) values ({string.Join(", ", columns.Select((_, i) => "$" + (i + 1)))}) returning id", c, tx);
            parameters.ForEach(p => insert.Parameters.Add(p));
            return (Guid)(await insert.ExecuteScalarAsync(Ct))!;
        }

        Guid document;
        var sql = HrmPersonAccounts.Documents[type];
        if (type is "hrm.privacy_request" or "hrm.erasure_approval")
        {
            document = await RowAsync("hrm.privacy_requests", new() { ["person_id"] = person });
        }
        else if (type == "hrm.restructure")
        {
            document = await RowAsync("hrm.restructures", new() { ["approved_people"] = new Json($"[\"{bare}\"]") });
        }
        else if (type == "hrm.offer")
        {
            var candidate = await RowAsync("hrm.candidates", new() { ["employment_id"] = bare });
            document = await RowAsync("hrm.offers", new() { ["candidate_id"] = candidate });
        }
        else if (type == "hrm.settlement_writeoff")
        {
            var settlement = await RowAsync("hrm.final_settlements", new() { ["employment_id"] = bare });
            document = await RowAsync("hrm.final_settlement_items", new() { ["settlement_id"] = settlement });
        }
        else if (type == "hrm.pay_run")
        {
            document = await RowAsync("hrm.pay_runs", new() { ["kind"] = "held_release" });
            await RowAsync("hrm.pay_run_employees", new() { ["employment_id"] = bare, ["pay_run_id"] = document, ["status"] = "included" });
        }
        else if (type is "hrm.task_review" or "hrm.bulk_update" or "hrm.bulk_update_rollback")
        {
            var (table, column, parent) = Special[type];
            document = Guid.CreateVersion7();
            var row = new Dictionary<string, object?> { [column] = bare, [parent!] = document };
            if (type != "hrm.task_review")
            {
                row["status"] = type == "hrm.bulk_update" ? "planned" : "applied";
            }

            await RowAsync(table, row);
        }
        else
        {
            var match = System.Text.RegularExpressions.Regex.Match(sql, @"from (hrm\.\w+) d join hrm\.employments e on e\.id = d\.(\w+) where");
            Assert.True(match.Success, sql);
            document = await RowAsync(match.Groups[1].Value, new() { [match.Groups[2].Value] = bare });
        }

        var accounts = new HrmPersonAccounts();
        Assert.Equal(new[] { first, second }.Order(), (await accounts.OfDocumentAsync(type, document, tx, Ct)).Order());
        Assert.Empty(await accounts.OfDocumentAsync(type, Guid.CreateVersion7(), tx, Ct));
        Assert.Equal(new[] { first, second }.Order(), (await accounts.OfUsersAsync([second], tx, Ct)).Order());
        Assert.Empty(await accounts.OfUsersAsync([Guid.CreateVersion7()], tx, Ct));
        await tx.RollbackAsync(Ct);
    }

    private sealed record Json(string Text);
}
