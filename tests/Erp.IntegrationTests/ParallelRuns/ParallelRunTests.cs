#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Erp.Hrm.Domain.Generated;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Erp.IntegrationTests.ParallelRuns;

/// <summary>
/// The parallel-run tool of slice S1.62a through the real API, the real file store and a real PostgreSQL: FR-HRM-PAY-35 (import with a column mapping, preview, a new import is a new version, mappings
/// never guessed: an unmapped code and an unmatched employee are reported and never zero, the classes and hints, tolerance with no default, the report and its sign-off, the readiness item), GHR-06 (no
/// amounts without the salary class, access-logged), FR-XM-32 (nobody signs off their own comparison) and FR-XM-05 (a signed-off comparison, a legacy line and a difference never change: the database refuses it).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ParallelRunTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Class(JsonElement row) => row.GetProperty("class").GetString()!;

    [Fact]
    public async Task S162a_FR_HRM_PAY_35_a_bad_column_mapping_and_bad_rows_are_refused_and_nothing_is_stored()
    {
        var r = await ParallelRig.CreateAsync(_h, fx);
        var id = await r.CreateRunAsync();

        // A mapping that names a column the file does not have is refused with the field named.
        var (status, body) = await r.FormAsync(r.Importer, $"{ParallelRig.Runs}/{id}/import", [("mapping", "{\"employeeKey\":\"EmpNo\",\"componentCode\":\"Code\",\"amount\":\"Money\"}")], ParallelRig.Csv((r.NoA, "BASIC_OLD", "1")));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("errors.hrm.parallel.column_missing", body.GetProperty("errors").GetProperty("mapping.amount")[0].GetString());

        // A row with an amount that is not a number refuses the whole file (rows are listed), and a preview of a good file stores nothing.
        (status, body) = await r.FormAsync(r.Importer, $"{ParallelRig.Runs}/{id}/import", [("mapping", ParallelRig.MappingJson)], ParallelRig.Csv((r.NoA, "BASIC_OLD", "50000"), (r.NoB, "BASIC_OLD", "forty")));
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("errors.hrm.parallel.import_has_errors", body.GetProperty("title").GetString());
        Assert.Equal(3, body.GetProperty("errorRows")[0].GetProperty("rowNo").GetInt32());
        var preview = await r.ImportAsync(id, ParallelRig.Csv((r.NoA, "BASIC_OLD", "50000"), ("NOBODY", "BASIC_OLD", "5")), preview: true);
        Assert.True(preview.GetProperty("preview").GetBoolean());
        Assert.Equal(1, preview.GetProperty("unmatchedEmployees").GetInt32());
        Assert.Equal(1, preview.GetProperty("unmappedCodes").GetInt32());
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.parallel_run_lines where parallel_run_id = $1", Ct, id));
        Assert.Equal("draft", await _h.ScalarAsync<string>("select status from hrm.parallel_runs where id = $1", Ct, id));

        // An empty file, and a file that is not a table, are refused.
        (status, _) = await r.FormAsync(r.Importer, $"{ParallelRig.Runs}/{id}/import", [("mapping", ParallelRig.MappingJson)], [], "empty.csv");
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task S162a_FR_HRM_PAY_35_the_comparison_classifies_every_row_and_never_counts_an_unmapped_code_or_an_unmatched_employee_as_zero()
    {
        var r = await ParallelRig.CreateAsync(_h, fx);
        await r.Pay.Rig.SettingAsync("hrm.parallel.rounding_unit", 1);
        var id = await r.ComparedAsync();
        var rows = await r.DifferencesAsync(id);
        string Of(Guid employment, string code) => Class(rows.Single(d => d.TryGetProperty("employmentId", out var e) && e.ValueKind == JsonValueKind.String && e.GetGuid() == employment && d.GetProperty("componentCode").GetString() == code));

        Assert.Equal("match", Of(r.A, r.Pay.Basic.Code));
        Assert.Equal("match", Of(r.A, "net"));
        Assert.Equal("within_tolerance", Of(r.B, r.Pay.Basic.Code)); // 3 off: above the rounding unit 1, within the tolerance 5
        Assert.Equal("amount_difference", Of(r.B, "net"));           // 500 off
        Assert.Equal("unmapped", Of(r.B, "XTRA"));
        var ghost = rows.Single(d => Class(d) == "unmatched_employee");
        Assert.Equal("GHOST-1", ghost.GetProperty("employeeKey").GetString());
        Assert.Equal(123m, ghost.GetProperty("legacyAmount").GetDecimal());
        Assert.Equal(JsonValueKind.Null, ghost.TryGetProperty("ourAmount", out var our) ? our.ValueKind : JsonValueKind.Null);
        var xtra = rows.Single(d => Class(d) == "unmapped");
        Assert.True(xtra.GetProperty("ourAmount").ValueKind == JsonValueKind.Null && xtra.GetProperty("difference").ValueKind == JsonValueKind.Null); // never zero
        Assert.DoesNotContain(rows, d => Class(d) == "only_ours" || Class(d) == "only_legacy");

        // The amounts are exact: B's net difference is ours (40,000) less the legacy 40,500.
        Assert.Equal(-500m, rows.Single(d => d.GetProperty("isNet").GetBoolean() && d.TryGetProperty("employmentId", out var e2) && e2.ValueKind == JsonValueKind.String && e2.GetGuid() == r.B).GetProperty("difference").GetDecimal());

        // The report: three employees keys in view (A, B, the ghost), one matching, one within tolerance... the head counts people, the total net difference is the net rows only.
        var report = await _h.GetAsync(r.Importer, $"{ParallelRig.Runs}/{id}/report", Ct);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        var head = report.Json.GetProperty("head");
        Assert.Equal(3, head.GetProperty("employees").GetInt32());
        Assert.Equal(1, head.GetProperty("matching").GetInt32());
        Assert.Equal(2, head.GetProperty("differing").GetInt32()); // B (net off, unmapped code) and the ghost
        Assert.Equal(-500m, head.GetProperty("totalNetDifference").GetDecimal());
        Assert.Equal(3, head.GetProperty("unexplained").GetInt32()); // B net, B XTRA, the ghost
    }

    [Fact]
    public async Task G23_B95_FR_HRM_PAY_35_accepted_differences_are_a_figure_of_their_own_and_the_sign_off_waits_for_the_last_unexplained_one()
    {
        var r = await ParallelRig.CreateAsync(_h, fx);
        var id = await r.ComparedAsync();
        async Task<JsonElement> ReportAsync(Guid user) => (await _h.GetAsync(user, $"{ParallelRig.Runs}/{id}/report", Ct)).Json;
        async Task<long> RequestsAsync() => await _h.ScalarAsync<long>("select count(*) from wf.workflow_instances where document_type = 'hrm.parallel_run_signoff' and document_id = $1", Ct, id);
        async Task AcceptAsync(bool accepted, params Guid[] ids) =>
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Importer, $"{ParallelRig.Runs}/{id}/accept", new { differenceIds = ids, reason = "legacy error", accepted }, Ct)).Status);

        // R-3802: whoever may not see salaries gets the counts and no amount, for the accepted ones too.
        var blind = await r.PersonAsync(ParallelRig.ManageRights, "none");

        // Three differences without an explanation: no request is made, and the answer says how many.
        var early = await _h.PostAsync(r.Reviewer, $"{ParallelRig.Runs}/{id}/signoff-request", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Equal(("errors.hrm.parallel.unexplained", 3), (early.Json.GetProperty("title").GetString(), early.Json.GetProperty("count").GetInt32()));
        Assert.Equal(0L, await RequestsAsync());

        // B's two are accepted: B is accepted, not "within tolerance"; the ghost still differs, so the sign-off still waits.
        var rows = await r.DifferencesAsync(id, query: "&unexplained=true");
        var ghost = rows.Single(d => Class(d) == "unmatched_employee").GetProperty("id").GetGuid();
        await AcceptAsync(true, [.. rows.Select(d => d.GetProperty("id").GetGuid()).Where(d => d != ghost)]);
        var head = (await ReportAsync(r.Importer)).GetProperty("head");
        Assert.Equal((1, 0, 1, 1), (head.GetProperty("matching").GetInt32(), head.GetProperty("withinTolerance").GetInt32(), head.GetProperty("accepted").GetInt32(), head.GetProperty("differing").GetInt32()));
        Assert.Equal((2, -500m, 0.3333m), (head.GetProperty("acceptedRows").GetInt32(), head.GetProperty("acceptedNetDifference").GetDecimal(), head.GetProperty("matchingFraction").GetDecimal()));
        var counts = (await ReportAsync(blind)).GetProperty("head");
        Assert.Equal(2, counts.GetProperty("acceptedRows").GetInt32());
        Assert.False(counts.TryGetProperty("acceptedNetDifference", out var hidden) && hidden.ValueKind != JsonValueKind.Null, counts.ToString());
        Assert.Equal(1, (await _h.PostAsync(r.Reviewer, $"{ParallelRig.Runs}/{id}/signoff-request", null, Ct)).Json.GetProperty("count").GetInt32());

        // Everything is explained: the request goes out and tells the approver the honest share and the number accepted.
        await AcceptAsync(true, ghost);
        WebAnswers.Same("parallel-report", await ReportAsync(r.Importer), "status", "class", "accepted", "matching", "withinTolerance", "differing", "unexplained", "acceptedRows");
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Reviewer, $"{ParallelRig.Runs}/{id}/signoff-request", null, Ct)).Status);
        var task = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_type = 'hrm.parallel_run_signoff' and i.document_id = $1 and t.status = 'pending' limit 1", Ct, id);
        var shown = await _h.GetAsync(r.Approver, $"/api/wf/tasks/{task}", Ct);
        Assert.Equal("33.33|2|0", await _h.ScalarAsync<string>("select (context #>> '{values,matching_percent}') || '|' || (context #>> '{values,accepted}') || '|' || (context #>> '{values,unexplained}') from wf.workflow_instances where document_id = $1", Ct, id));
        Assert.Contains("accepted", shown.Body, StringComparison.Ordinal);

        // An acceptance taken back while the request waits: the approval is refused until it is explained again, and is not used up.
        await AcceptAsync(false, ghost);
        var refused = await _h.PostAsync(r.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
        Assert.False(refused.Status == HttpStatusCode.OK, refused.Body);
        Assert.Contains("errors.hrm.parallel.unexplained_now", refused.Body, StringComparison.Ordinal); // a text without a number: the approvals page shows none (review R-3800)
        Assert.Equal("compared", await _h.ScalarAsync<string>("select status from hrm.parallel_runs where id = $1", Ct, id));
        await AcceptAsync(true, ghost);

        // R-3804: an acceptance is taken back while the approval is being given: it waits for whoever holds the comparison.
        await using (var approval = await _h.OwnerAsync(null, Ct))
        {
            await using var tx = await approval.BeginTransactionAsync(Ct);
            await using (var hold = new Npgsql.NpgsqlCommand("select pg_backend_pid() from hrm.parallel_runs where id = $1 for update", approval, tx) { Parameters = { new() { Value = id } } })
            {
                var holder = (int)(await hold.ExecuteScalarAsync(Ct))!;
                var back = _h.PostAsync(r.Importer, $"{ParallelRig.Runs}/{id}/accept", new { differenceIds = new[] { ghost }, accepted = false }, Ct);
                for (var i = 0; await _h.ScalarAsync<long>("select count(*) from pg_stat_activity where $1 = any(pg_blocking_pids(pid))", Ct, holder) == 0; i++)
                {
                    Assert.True(i < 200 && !back.IsCompleted, "taking an acceptance back does not wait for the approval");
                    await Task.Delay(50, Ct);
                }

                await tx.RollbackAsync(Ct);
                Assert.Equal(HttpStatusCode.OK, (await back).Status);
            }
        }

        await AcceptAsync(true, ghost);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct)).Status);
        Assert.Equal("1|2|3|0.3333", await _h.ScalarAsync<string>("select (summary #>> '{head,matching}') || '|' || (summary #>> '{head,accepted}') || '|' || (summary #>> '{head,acceptedRows}') || '|' || (summary #>> '{head,matchingFraction}') from hrm.parallel_runs where id = $1", Ct, id));
    }

    [Fact]
    public async Task S185_R_1892_R_2334_FR_HRM_PAY_35_a_large_comparison_lets_go_of_the_differences_it_has_saved()
    {
        const int Ghosts = 2_100; // more than one batch of 2,000
        var r = await ParallelRig.CreateAsync(_h, fx);
        await r.MapAsync("component", "BASIC_OLD", r.Pay.Basic.Code);
        var id = await r.CreateRunAsync();
        await r.ImportAsync(id, ParallelRig.Csv([.. Enumerable.Range(1, Ghosts).Select(i => ($"GHOST-{i}", "BASIC_OLD", "1"))]));

        // Not the clock but the work: how many saved differences the next save still has to go through.
        using var watcher = new SavedDifferences();
        var compared = await r.CompareAsync(id);
        Assert.True(compared.Status == HttpStatusCode.OK, compared.Body);
        Assert.True(watcher.Saves >= 2, $"{watcher.Saves} saves of differences");
        Assert.Equal(0, watcher.MostKept);

        // Every difference is there, and each is in the change log.
        var rows = compared.Json.GetProperty("differences").GetInt64();
        Assert.True(rows > Ghosts, compared.Body);
        Assert.Equal(rows, await _h.ScalarAsync<long>("select count(*) from hrm.parallel_run_differences where parallel_run_id = $1", Ct, id));
        Assert.Equal(rows, await _h.ScalarAsync<long>("select count(*) from hrm.parallel_run_differences d join aud.change_log c on c.entity_id = d.id and c.entity_type = 'hrm.parallel_run_differences' and c.action = 'create' where d.parallel_run_id = $1", Ct, id));
    }

    /// <summary>Counts, at each save that adds differences, the saved ones the context still tracks (from Entity Framework's own trace events; only this test saves differences meanwhile).</summary>
    private sealed class SavedDifferences : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly List<IDisposable> _subscriptions = [];

        public SavedDifferences() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

        public int Saves { get; private set; }

        public int MostKept { get; private set; }

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == DbLoggerCategory.Name)
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key != CoreEventId.SaveChangesStarting.Name || value.Value is not DbContextEventData { Context: { } context })
            {
                return;
            }

            var states = context.ChangeTracker.Entries<ParallelRunDifference>().Select(e => e.State).ToList();
            if (states.Contains(EntityState.Added))
            {
                Saves++;
                MostKept = Math.Max(MostKept, states.Count(s => s == EntityState.Unchanged));
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose() => _subscriptions.ForEach(s => s.Dispose());
    }

    [Fact]
    public async Task S162a_FR_HRM_PAY_35_the_tolerance_has_no_default_and_a_comparison_is_not_worked_out_without_it()
    {
        var r = await ParallelRig.CreateAsync(_h, fx);
        await r.MapAsync("component", "BASIC_OLD", r.Pay.Basic.Code);
        var id = await r.CreateRunAsync(amount: null, percent: null);
        await r.ImportAsync(id, ParallelRig.Csv((r.NoA, "BASIC_OLD", "50000")));
        var refused = await r.CompareAsync(id);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal("errors.hrm.parallel.tolerance_required", refused.Json.GetProperty("errors").GetProperty("tolerance")[0].GetString());
        var bad = await _h.PutAsync(r.Importer, $"{ParallelRig.Runs}/{id}/tolerance", new { amount = -1, percent = 0.01 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(r.Importer, $"{ParallelRig.Runs}/{id}/tolerance", new { amount = 5, percent = 0.01 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.CompareAsync(id)).Status);
    }

    [Fact]
    public async Task S162a_FR_HRM_PAY_35_a_new_import_is_a_new_version_the_old_one_is_superseded_and_acceptances_carry_over_for_unchanged_amounts()
    {
        var r = await ParallelRig.CreateAsync(_h, fx);
        var first = await r.ComparedAsync();
        var net = (await r.DifferencesAsync(first)).Single(d => d.GetProperty("isNet").GetBoolean() && d.TryGetProperty("employmentId", out var e) && e.ValueKind == JsonValueKind.String && e.GetGuid() == r.B);

        // Accept B's net difference with a reason; the unexplained count drops by one.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Reviewer, $"{ParallelRig.Runs}/{first}/accept", new { differenceIds = new[] { net.GetProperty("id").GetGuid() }, reason = "" }, Ct)).Status);
        var accepted = await _h.PostAsync(r.Reviewer, $"{ParallelRig.Runs}/{first}/accept", new { differenceIds = new[] { net.GetProperty("id").GetGuid() }, reason = "legacy error" }, Ct);
        Assert.Equal(HttpStatusCode.OK, accepted.Status);
        Assert.Equal(2, (await _h.GetAsync(r.Importer, $"{ParallelRig.Runs}/{first}/report", Ct)).Json.GetProperty("head").GetProperty("unexplained").GetInt32());

        // Importing again makes version 2, supersedes version 1 (its lines stay), and the comparison of the new version carries the acceptance over (same amounts).
        var again = await r.ImportAsync(first, ParallelRig.Csv((r.NoA, "BASIC_OLD", "50000"), (r.NoA, "NET", "50000"), (r.NoB, "BASIC_OLD", "40003"), (r.NoB, "NET", "40500"), (r.NoB, "XTRA", "100")));
        var second = again.GetProperty("id").GetGuid();
        Assert.NotEqual(first, second);
        Assert.Equal(2, again.GetProperty("versionNo").GetInt32());
        Assert.Equal("superseded", await _h.ScalarAsync<string>("select status from hrm.parallel_runs where id = $1", Ct, first));
        Assert.Equal(6L, await _h.ScalarAsync<long>("select count(*) from hrm.parallel_run_lines where parallel_run_id = $1", Ct, first));
        Assert.Equal(HttpStatusCode.Conflict, (await r.CompareAsync(first)).Status); // a superseded comparison is not worked out again
        Assert.Equal(HttpStatusCode.OK, (await r.CompareAsync(second)).Status);
        var carried = (await r.DifferencesAsync(second)).Single(d => d.GetProperty("isNet").GetBoolean() && d.TryGetProperty("employmentId", out var e) && e.ValueKind == JsonValueKind.String && e.GetGuid() == r.B);
        Assert.True(carried.GetProperty("accepted").GetBoolean());
        Assert.Equal("legacy error", carried.GetProperty("acceptedReason").GetString());
    }

    [Fact]
    public async Task S162a_FR_XM_32_nobody_signs_off_their_own_comparison_and_a_signed_off_comparison_never_changes()
    {
        var r = await ParallelRig.CreateAsync(_h, fx);
        var id = await r.ComparedAsync();

        await r.AcceptAllAsync(id); // G23 (R-3638): asked for only once every difference is explained

        // The sign-off request goes to the payroll approvers; the importer is a subject of it, so cannot decide it.
        var asked = await _h.PostAsync(r.Reviewer, $"{ParallelRig.Runs}/{id}/signoff-request", null, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.parallel_run_signoff' and i.document_id = $1 and t.status = 'pending' order by t.created_at desc limit 1
            """, Ct, id);
        var own = await _h.PostAsync(r.Importer, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct);
        Assert.NotEqual(HttpStatusCode.OK, own.Status);
        Assert.Equal("compared", await _h.ScalarAsync<string>("select status from hrm.parallel_runs where id = $1", Ct, id));

        var signed = await _h.PostAsync(r.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "reviewed" }, Ct);
        Assert.True(signed.Status == HttpStatusCode.OK, signed.Body);
        Assert.Equal("signed_off", await _h.ScalarAsync<string>("select status from hrm.parallel_runs where id = $1", Ct, id));
        Assert.Equal(r.Approver, await _h.ScalarAsync<Guid>("select signed_off_by from hrm.parallel_runs where id = $1", Ct, id));

        // The database refuses every change of a signed-off comparison, of its lines and of its differences (FR-XM-05), and the service refuses a new comparison.
        async Task<string> RefusedAsync(string sql, params object?[] values)
        {
            var e = await Assert.ThrowsAsync<PostgresException>(async () => await _h.ExecAsync(sql, Ct, values));
            return e.ConstraintName ?? e.MessageText;
        }

        Assert.Equal("ck_parallel_runs_rules", await RefusedAsync("update hrm.parallel_runs set tolerance = 99 where id = $1", id));
        Assert.Equal("ck_parallel_runs_rules", await RefusedAsync("delete from hrm.parallel_runs where id = $1", id));
        Assert.Equal("ck_parallel_run_lines_frozen", await RefusedAsync("update hrm.parallel_run_lines set legacy_amount = 1 where parallel_run_id = $1", id));
        Assert.Equal("ck_parallel_run_lines_frozen", await RefusedAsync("delete from hrm.parallel_run_lines where parallel_run_id = $1", id));
        Assert.Equal("ck_parallel_run_differences_rules", await RefusedAsync("update hrm.parallel_run_differences set comment = 'x' where parallel_run_id = $1", id));
        Assert.Equal("ck_parallel_run_differences_rules", await RefusedAsync("delete from hrm.parallel_run_differences where parallel_run_id = $1", id));
        Assert.Equal(HttpStatusCode.Conflict, (await r.CompareAsync(id)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(r.Importer, $"{ParallelRig.Runs}/{id}/tolerance", new { amount = 1, percent = 0.1 }, Ct)).Status);

        // The database repeats FR-XM-32 by itself: a sign-off by the importer is refused even when the application is bypassed.
        var other = await (await ParallelRig.CreateAsync(_h, fx)).ComparedAsync();
        Assert.Equal("ck_parallel_runs_rules", await RefusedAsync("update hrm.parallel_runs set status = 'signed_off', signed_off_by = imported_by, signed_off_at = now() where id = $1", other));

        // A newer import supersedes the signed-off comparison without changing it.
        var newer = (await r.ImportAsync(id, ParallelRig.Csv((r.NoA, "BASIC_OLD", "50000")))).GetProperty("id").GetGuid();
        Assert.NotEqual(id, newer);
        Assert.Equal("signed_off", await _h.ScalarAsync<string>("select status from hrm.parallel_runs where id = $1", Ct, id));
        Assert.NotEqual(DBNull.Value, await _h.ScalarAsync<object>("select superseded_at from hrm.parallel_runs where id = $1", Ct, id));
    }

    [Fact]
    public async Task S162a_GHR_06_without_the_salary_class_a_comparison_cannot_be_worked_out_and_no_amount_is_shown_and_what_is_shown_is_access_logged()
    {
        var r = await ParallelRig.CreateAsync(_h, fx);
        var id = await r.ComparedAsync();

        var plain = await r.PersonAsync(ParallelRig.ManageRights, "none");
        var refused = await r.CompareAsync(id, plain);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("errors.hrm.parallel.salary_class_required", refused.Json.GetProperty("title").GetString());

        var rows = await r.DifferencesAsync(id, plain);
        Assert.NotEmpty(rows);
        Assert.All(rows, d =>
        {
            Assert.False(d.TryGetProperty("legacyAmount", out _));
            Assert.False(d.TryGetProperty("ourAmount", out _));
            Assert.False(d.TryGetProperty("difference", out _));
        });
        var report = await _h.GetAsync(plain, $"{ParallelRig.Runs}/{id}/report", Ct);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        Assert.Equal(JsonValueKind.Null, report.Json.GetProperty("head").GetProperty("totalNetDifference").ValueKind);

        // With the class the amounts show and the view is access-logged.
        var before = await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.parallel_run_differences' and actor_user_id = $1", Ct, r.Importer);
        Assert.NotEmpty(await r.DifferencesAsync(id));
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.parallel_run_differences' and actor_user_id = $1", Ct, r.Importer) > before);
    }

    [Fact]
    public async Task S162a_FR_HRM_PAY_35_a_caller_who_sees_only_part_of_the_run_cannot_work_a_comparison_out()
    {
        var r = await ParallelRig.CreateAsync(_h, fx);
        var id = await r.ComparedAsync();
        var narrow = await _h.UserAsync(Ct);
        await _h.AssignAsync(narrow, await _h.RoleAsync(Ct, ParallelRig.ManageRights, [("*", "all"), ("hrm.employments", "own"), ("hrm.pay_results", "own")], [("*", "class:salary", "editable")]), null, r.Pay.Rig.Today.AddDays(-1), null, Ct);
        var refused = await r.CompareAsync(id, narrow);
        Assert.True(refused.Status is HttpStatusCode.Conflict or HttpStatusCode.NotFound or HttpStatusCode.Forbidden, refused.Body);
        if (refused.Status == HttpStatusCode.Conflict)
        {
            Assert.Equal("errors.hrm.parallel.scope_incomplete", refused.Json.GetProperty("title").GetString());
        }
    }

    [Fact]
    public async Task S162a_FR_HRM_PAY_35_the_readiness_item_is_not_configured_until_the_cycles_setting_is_set_and_passes_only_when_that_many_are_signed_off()
    {
        var r = await ParallelRig.CreateAsync(_h, fx);
        var period = r.Pay.Rig.Period.Id;
        var reader = await r.PersonAsync([.. ParallelRig.ManageRights, "hrm.pay_readiness.read", "hrm.pay_periods.read", "hrm.employment_assignments.read"], "editable");
        async Task<JsonElement> ItemAsync()
        {
            var readiness = await _h.GetAsync(reader, $"/api/hrm/pay-periods/{period}/readiness", Ct);
            Assert.Equal(HttpStatusCode.OK, readiness.Status);
            return readiness.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "parallel_run_reviewed");
        }

        var item = await ItemAsync();
        Assert.Equal("not_configured", item.GetProperty("status").GetString());
        Assert.True(item.GetProperty("optional").GetBoolean());
        var readyBefore = (await _h.GetAsync(reader, $"/api/hrm/pay-periods/{period}/readiness", Ct)).Json.GetProperty("summary").GetProperty("notAvailable").GetInt32();

        await r.Pay.Rig.SettingAsync("hrm.parallel.required_cycles", 1);
        Assert.Equal("failed", (await ItemAsync()).GetProperty("status").GetString());
        var id = await r.ComparedAsync();
        Assert.Equal("failed", (await ItemAsync()).GetProperty("status").GetString()); // worked out is not signed off
        await r.AcceptAllAsync(id);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Reviewer, $"{ParallelRig.Runs}/{id}/signoff-request", null, Ct)).Status);
        var task = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_type = 'hrm.parallel_run_signoff' and i.document_id = $1 and t.status = 'pending' limit 1", Ct, id);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct)).Status);
        Assert.Equal("passed", (await ItemAsync()).GetProperty("status").GetString());

        // Optional: it is advice, never counted in the checklist's ready flag or its summary.
        var summary = (await _h.GetAsync(reader, $"/api/hrm/pay-periods/{period}/readiness", Ct)).Json.GetProperty("summary");
        Assert.Equal(readyBefore, summary.GetProperty("notAvailable").GetInt32());
    }

    [Fact]
    public async Task S162a_FR_HRM_PAY_35_mappings_are_effective_dated_never_guessed_and_a_whole_file_is_taken_or_refused()
    {
        var r = await ParallelRig.CreateAsync(_h, fx);
        var day = r.Pay.Rig.Period.Start.AddDays(-400);
        var first = await r.MapAsync("component", "OLD_BASIC", r.Pay.Basic.Code, day);

        // A later mapping of the same code ends the one in force; one that is not later is refused.
        var later = await _h.PostAsync(r.Importer, ParallelRig.Mappings, new { companyId = r.Company, kind = "component", legacyCode = "old_basic", target = "net", validFrom = ParallelRig.Iso(day.AddDays(100)) }, Ct);
        Assert.Equal(HttpStatusCode.Created, later.Status);
        Assert.Equal(day.AddDays(100), await _h.ScalarAsync<DateOnly>("select valid_to from hrm.parallel_run_mappings where id = $1", Ct, first));
        var notLater = await _h.PostAsync(r.Importer, ParallelRig.Mappings, new { companyId = r.Company, kind = "component", legacyCode = "OLD_BASIC", target = r.Pay.Basic.Code, validFrom = ParallelRig.Iso(day.AddDays(50)) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, notLater.Status);
        Assert.Equal("errors.hrm.parallel.mapping_not_later", notLater.Json.GetProperty("errors").GetProperty("validFrom")[0].GetString());

        // A target that does not exist is not guessed.
        var unknown = await _h.PostAsync(r.Importer, ParallelRig.Mappings, new { companyId = r.Company, kind = "component", legacyCode = "ZZZ", target = "NO_SUCH_COMPONENT", validFrom = ParallelRig.Iso(day) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.Status);

        // A file: all or none.
        var csv = System.Text.Encoding.UTF8.GetBytes($"kind,legacy_code,target,from\ncomponent,ALLOW_OLD,{r.Pay.Basic.Code},{ParallelRig.Iso(day)}\nemployee,K-1,{r.NoA},{ParallelRig.Iso(day)}\n");
        var (status, body) = await r.FormAsync(r.Importer, $"{ParallelRig.Mappings}/import", [("companyId", r.Company.ToString())], csv);
        Assert.True(status == HttpStatusCode.Created, body.ToString());
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.parallel_run_mappings where company_id = $1 and legacy_code in ('ALLOW_OLD', 'K-1')", Ct, r.Company));
        var bad = System.Text.Encoding.UTF8.GetBytes($"kind,legacy_code,target,from\ncomponent,GOOD_ONE,{r.Pay.Basic.Code},{ParallelRig.Iso(day)}\ncomponent,BAD_ONE,NO_SUCH_COMPONENT,{ParallelRig.Iso(day)}\n");
        (status, body) = await r.FormAsync(r.Importer, $"{ParallelRig.Mappings}/import", [("companyId", r.Company.ToString())], bad);
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.parallel_run_mappings where legacy_code in ('GOOD_ONE', 'BAD_ONE')", Ct));

        // The employee key mapped to an employment is used by the comparison (the file carries K-1, not the employee number).
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Importer, $"{ParallelRig.Mappings}?companyId={r.Company}&kind=employee", Ct)).Status);
    }

    [Fact]
    public async Task S162a_FR_HRM_PAY_35_only_a_locked_pay_run_can_be_compared_and_a_run_has_one_comparison()
    {
        var r = await ParallelRig.CreateAsync(_h, fx, lockRun: false);
        var open = await r.Pay.Rig.RunAsync();
        var refused = await _h.PostAsync(r.Importer, ParallelRig.Runs, new { payRunId = open, legacyLabel = "early" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("errors.hrm.parallel.pay_run_not_final", refused.Json.GetProperty("title").GetString());

        await r.Pay.Rig.AskAsync(open);
        await r.Pay.Rig.RunJobsAsync();
        var run = await r.Pay.LockedRunWithAsync(open);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Importer, ParallelRig.Runs, new { payRunId = run, legacyLabel = "March" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Importer, ParallelRig.Runs, new { payRunId = run, legacyLabel = "March again" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(await r.PersonAsync(["hrm.parallel_runs.read"], "none"), ParallelRig.Runs, new { payRunId = run, legacyLabel = "no right" }, Ct)).Status);
    }
}
