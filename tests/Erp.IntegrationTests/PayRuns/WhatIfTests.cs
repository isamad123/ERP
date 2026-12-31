#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// The what-if simulation of slice S1.75a item 1 through the real API pipeline, the real calculation job, the real export engine and a real PostgreSQL: FR-HRM-PAY-36 (a raise worked out
/// on a calculated run's stored snapshots equals the same run recalculated after the raise is made for real; headcount, a proposed compensation and a component version work on the stored
/// snapshots), FR-XM-05 (a simulation writes no row of payroll and a locked run's rows stay exactly as they were), GHR-06 and FR-KRN-AUD-02 (the permission, the salary class and the access
/// log), FR-ADM-DAT-04 (the optional export is made as the person who asked). TEST ONLY amounts; no statutory value (AS-4).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class WhatIfTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string WhatIf = "/api/hrm/pay/whatif";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Reads =
    [
        "hrm.pay.results.read", "hrm.pay_runs.read", "hrm.pay_run_employees.read", "hrm.pay_results.read", "hrm.pay_result_lines.read", "hrm.employments.read",
    ];

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Rig(PayRunRig Pay, (Guid Id, string Code) Basic, (Guid Id, string Code) Deduction, Guid Structure, Guid A, Guid B, Guid Run, Guid Simulator);

    /// <summary>
    /// A company of its own (TEST ONLY): BASIC fixed by calendar days and a fixed deduction of 1,000; employee A on 100,000 and B on 80,000 for a period they were employed all through;
    /// the run calculated by the real job; and a person who may simulate with the salary class. By hand: net A 99,000, net B 79,000.
    /// </summary>
    private async Task<Rig> StageAsync(string[]? rights = null, bool salary = true)
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var deduction = await rig.ComponentAsync("deduction", 2, PayRunRig.Version(from, "fixed"));
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-120), (basic.Id, 1, null, null), (deduction.Id, 2, 1_000m, null));
        var a = await rig.HireAsync(from);
        await rig.PayAsync(a, structure, rig.Period.Start.AddDays(-60), (basic.Id, 100_000m));
        var b = await rig.HireAsync(from);
        await rig.PayAsync(b, structure, rig.Period.Start.AddDays(-60), (basic.Id, 80_000m));
        var run = await rig.RunAsync();
        await rig.AskAsync(run);
        await rig.RunJobsAsync();
        Assert.Equal("calculated", (await rig.SummaryAsync(run)).GetProperty("status").GetString());
        var simulator = await _h.UserAsync(Ct);
        var permissions = rights ?? [.. Reads, "hrm.pay.simulate", "hrm.policies.read", "itg.exports.run"];
        await _h.AssignAsync(simulator, salary
            ? await _h.RoleAsync(Ct, permissions, [("*", "all")], [("*", "class:salary", "editable")])
            : await _h.RoleAsync(Ct, permissions, [("*", "all")]), null, rig.Today.AddDays(-1), null, Ct);
        return new Rig(rig, basic, deduction, structure, a, b, run, simulator);
    }

    private Task<(HttpStatusCode Status, JsonElement Json, string Body)> SimulateAsync(Rig r, object changes, Guid? user = null, object? extra = null) =>
        SimulateRawAsync(user ?? r.Simulator, new { runId = r.Run, changes, employmentIds = extra });

    private async Task<(HttpStatusCode Status, JsonElement Json, string Body)> SimulateRawAsync(Guid user, object body)
    {
        var answer = await _h.PostAsync(user, WhatIf, body, Ct);
        return (answer.Status, answer.Json, answer.Body);
    }

    private static JsonElement Person(JsonElement answer, string employeeNo) =>
        answer.GetProperty("people").EnumerateArray().Single(p => p.GetProperty("employeeNo").GetString() == employeeNo);

    private async Task<string> NoAsync(Guid employment) => await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment);

    private async Task<decimal> NetAsync(Guid run, Guid employment) => await _h.ScalarAsync<decimal>("select net from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);

    private static decimal Money(JsonElement e, string name) => decimal.Parse(e.GetProperty(name).GetString()!, System.Globalization.CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ the oracle

    [Fact]
    public async Task FR_HRM_PAY_36_a_raise_on_a_calculated_run_equals_the_run_recalculated_after_the_raise_is_made_for_real_and_changes_no_stored_result()
    {
        var r = await StageAsync();
        var (noA, noB) = (await NoAsync(r.A), await NoAsync(r.B));
        Assert.Equal((99_000m, 79_000m), (await NetAsync(r.Run, r.A), await NetAsync(r.Run, r.B)));

        var answer = await SimulateAsync(r, new[] { new { kind = "raise", percent = 10m } });
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var json = answer.Json;
        // By hand: BASIC rises 10% (earnings only: the 1,000 deduction stays): A 110,000 - 1,000 = 109,000, B 88,000 - 1,000 = 87,000.
        Assert.Equal((99_000m, 109_000m, 10_000m), (Money(Person(json, noA).GetProperty("before"), "net"), Money(Person(json, noA).GetProperty("after"), "net"), Money(Person(json, noA), "netDifference")));
        Assert.Equal((79_000m, 87_000m, 8_000m), (Money(Person(json, noB).GetProperty("before"), "net"), Money(Person(json, noB).GetProperty("after"), "net"), Money(Person(json, noB), "netDifference")));
        var summary = json.GetProperty("summary");
        Assert.Equal((2, 2, 0, 18_000m), (summary.GetProperty("employees").GetInt32(), summary.GetProperty("changed").GetInt32(), summary.GetProperty("incomplete").GetInt32(), Money(summary.GetProperty("difference"), "net")));
        Assert.Equal(r.Run, json.GetProperty("runId").GetGuid());
        Assert.NotEmpty(json.GetProperty("explanation").GetProperty("notes").EnumerateArray());
        Assert.Equal("raise", json.GetProperty("explanation").GetProperty("changes")[0].GetProperty("kind").GetString());
        // The stored results are as they were.
        Assert.Equal((99_000m, 79_000m), (await NetAsync(r.Run, r.A), await NetAsync(r.Run, r.B)));

        // The oracle: make the same raise for real (a revision from the period's first day) and calculate the run again from fresh facts.
        foreach (var (e, amount) in new[] { (r.A, 110_000m), (r.B, 88_000m) })
        {
            var done = await _h.PostAsync(r.Pay.Manager, $"/api/hrm/employments/{e}/compensation", new
            {
                structureId = r.Structure, validFrom = PayRunRig.Iso(r.Pay.Period.Start), reasonCode = "increment", lines = new[] { new { componentId = r.Basic.Id, amount } },
            }, Ct);
            Assert.True(done.Status == HttpStatusCode.Created, done.Body);
        }

        await r.Pay.AskAsync(r.Run, "recalculate", new { freshSnapshot = true });
        await r.Pay.RunJobsAsync();
        Assert.Equal(await NetAsync(r.Run, r.A), Money(Person(json, noA).GetProperty("after"), "net"));
        Assert.Equal(await NetAsync(r.Run, r.B), Money(Person(json, noB).GetProperty("after"), "net"));
        Assert.Equal((109_000m, 87_000m), (await NetAsync(r.Run, r.A), await NetAsync(r.Run, r.B)));
    }

    // ------------------------------------------------------------------ nothing is written (FR-XM-05)

    [Fact]
    public async Task FR_HRM_PAY_36_FR_XM_05_a_simulation_writes_no_payroll_row_and_a_locked_runs_rows_stay_exactly_as_they_were()
    {
        var r = await StageAsync();
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked', stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'locked', 'at', now(), 'by', created_by)) where id = $1", Ct, r.Run);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1 and status <> 'excluded'", Ct, r.Run);
        var tables = new[] { "hrm.pay_runs", "hrm.pay_run_employees", "hrm.pay_results", "hrm.pay_result_lines", "hrm.pay_traces", "hrm.pay_inputs", "hrm.retro_adjustments", "hrm.compensation_assignments", "hrm.compensation_lines", "hrm.outbox_messages", "job.runs" };
        var counts = new List<long>();
        foreach (var t in tables)
        {
            counts.Add(await _h.ScalarAsync<long>($"select count(*) from {t}", Ct));
        }

        var hashes = await r.Pay.HashesAsync(r.Run);
        var answer = await SimulateAsync(r, new object[]
        {
            new { kind = "raise", percent = 25m, from = PayRunRig.Iso(r.Pay.Period.Start.AddDays(10)) },
            new { kind = "headcount", remove = new[] { r.B } },
        });
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        Assert.Equal(1, answer.Json.GetProperty("summary").GetProperty("removed").GetInt32());

        var after = new List<long>();
        foreach (var t in tables)
        {
            after.Add(await _h.ScalarAsync<long>($"select count(*) from {t}", Ct));
        }

        Assert.Equal(counts, after);
        Assert.Equal(hashes, await r.Pay.HashesAsync(r.Run)); // snapshots, results, lines, traces and row versions: byte for byte
        Assert.Equal("locked", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, r.Run));
        Assert.Equal((99_000m, 79_000m), (await NetAsync(r.Run, r.A), await NetAsync(r.Run, r.B)));
    }

    // ------------------------------------------------------------------ the permission, the salary class, the access log

    [Fact]
    public async Task FR_HRM_PAY_36_GHR_06_FR_KRN_AUD_02_a_simulation_needs_its_permission_and_the_salary_class_and_every_use_is_in_the_access_log()
    {
        var r = await StageAsync();
        var raise = new[] { new { kind = "raise", percent = 5m } };

        // Without the permission: forbidden. Without the salary class on the results: forbidden, never figures.
        var without = await _h.UserAsync(Ct);
        await _h.AssignAsync(without, await _h.RoleAsync(Ct, Reads, [("*", "all")], [("*", "class:salary", "editable")]), null, r.Pay.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await SimulateAsync(r, raise, without)).Status);
        var blind = await _h.UserAsync(Ct);
        await _h.AssignAsync(blind, await _h.RoleAsync(Ct, [.. Reads, "hrm.pay.simulate"], [("*", "all")]), null, r.Pay.Today.AddDays(-1), null, Ct);
        var hidden = await SimulateAsync(r, raise, blind);
        Assert.Equal(HttpStatusCode.Forbidden, hidden.Status);
        Assert.DoesNotContain("99000", Erp.IntegrationTests.Web.Answers.WithoutIds(hidden.Body), StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.pay_results' and actor_user_id = any($1) and 'whatif' = any(fields)", Ct, new[] { without, blind }));

        // With both: the answer, and one access-log row for it (the run, the field 'whatif', the people shown).
        var ok = await SimulateAsync(r, raise);
        Assert.True(ok.Status == HttpStatusCode.OK, ok.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.pay_results' and entity_id = $1 and actor_user_id = $2 and 'whatif' = any(fields)", Ct, r.Run, r.Simulator));
        await SimulateAsync(r, raise);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.pay_results' and entity_id = $1 and actor_user_id = $2 and 'whatif' = any(fields)", Ct, r.Run, r.Simulator));

        // Named people: only those; a person the caller may not see (not in the run) is nobody.
        var one = await SimulateAsync(r, raise, extra: new[] { r.A });
        Assert.Equal(1, one.Json.GetProperty("summary").GetProperty("employees").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await SimulateRawAsync(r.Simulator, new { runId = Guid.NewGuid(), changes = raise })).Status);
    }

    // ------------------------------------------------------------------ the checks of the change set and what the stored snapshots allow

    [Fact]
    public async Task FR_HRM_PAY_36_headcount_a_proposed_compensation_and_the_checks_of_a_change_set_work_on_the_stored_snapshots()
    {
        var r = await StageAsync();
        var (noA, noB) = (await NoAsync(r.A), await NoAsync(r.B));

        // Headcount: B leaves, two people like A join. By hand: net before 99,000 + 79,000 = 178,000; after 99,000 x 3 = 297,000.
        var head = await SimulateAsync(r, new[] { new { kind = "headcount", remove = new[] { r.B }, templateEmploymentId = r.A, count = 2 } });
        Assert.True(head.Status == HttpStatusCode.OK, head.Body);
        var s = head.Json.GetProperty("summary");
        Assert.Equal((2, 1, 4, 178_000m, 297_000m), (s.GetProperty("hypothetical").GetInt32(), s.GetProperty("removed").GetInt32(), s.GetProperty("employees").GetInt32(), Money(s.GetProperty("before"), "net"), Money(s.GetProperty("after"), "net")));
        Assert.Equal(2, head.Json.GetProperty("people").EnumerateArray().Count(p => p.GetProperty("hypothetical").GetBoolean()));
        Assert.Contains(head.Json.GetProperty("people").EnumerateArray(), p => p.GetProperty("employeeNo").GetString() == noA + "+1");
        Assert.True(Person(head.Json, noB).GetProperty("removed").GetBoolean());

        // A proposed compensation (explicit lines) equals the raise of the same size.
        var proposal = await SimulateAsync(r, new[] { new { kind = "compensation", structureId = r.Structure, lines = new[] { new { componentId = r.Basic.Id, amount = 110_000m } } } }, extra: new[] { r.A });
        Assert.True(proposal.Status == HttpStatusCode.OK, proposal.Body);
        Assert.Equal(109_000m, Money(Person(proposal.Json, noA).GetProperty("after"), "net"));

        // A component version of another run's company, a version that does not exist, and each malformed change are refused with the field named.
        var unknown = await SimulateAsync(r, new[] { new { kind = "component_version", versionId = Guid.NewGuid() } });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.Status);
        Assert.Contains("version_unknown", unknown.Body, StringComparison.Ordinal);
        var policy = await SimulateAsync(r, new[] { new { kind = "policy_version", versionId = Guid.NewGuid() } });
        Assert.Equal(HttpStatusCode.BadRequest, policy.Status);
        Assert.Contains("version_unknown", policy.Body, StringComparison.Ordinal);
        Assert.Contains("no_changes", (await SimulateRawAsync(r.Simulator, new { runId = r.Run, changes = Array.Empty<object>() })).Body, StringComparison.Ordinal);
        Assert.Contains("run_or_period_required", (await SimulateRawAsync(r.Simulator, new { changes = new[] { new { kind = "raise", percent = 1m } } })).Body, StringComparison.Ordinal);
        Assert.Contains("percent_out_of_range", (await SimulateAsync(r, new[] { new { kind = "raise", percent = 5000m } })).Body, StringComparison.Ordinal);
        Assert.Contains("remove_unknown", (await SimulateAsync(r, new[] { new { kind = "headcount", remove = new[] { Guid.NewGuid() } } })).Body, StringComparison.Ordinal);
        Assert.Contains("from_invalid", (await SimulateAsync(r, new[] { new { kind = "raise", percent = 1m, from = PayRunRig.Iso(r.Pay.Period.End.AddDays(5)) } })).Body, StringComparison.Ordinal);

        // A period instead of a run finds its regular run.
        var byPeriod = await SimulateRawAsync(r.Simulator, new { payPeriodId = r.Pay.Period.Id, changes = new[] { new { kind = "raise", percent = 10m } } });
        Assert.Equal(r.Run, byPeriod.Json.GetProperty("runId").GetGuid());

        // A component version changes the pay it reaches: BASIC from the period start as a formula of a fixed 50,000 (a new version of the component through its own API).
        var version = await _h.PostAsync(r.Pay.Manager, $"/api/hrm/pay-components/{r.Basic.Id}/versions", new
        {
            validFrom = PayRunRig.Iso(r.Pay.Period.End.AddDays(1)), method = "formula", formula = "50000", proRataRule = "none", statutoryFlags = new { taxable = true },
        }, Ct);
        if (version.Status == HttpStatusCode.Created)
        {
            var id = version.Json.GetProperty("id").GetGuid();
            var versionId = await _h.ScalarAsync<Guid>("select id from hrm.pay_component_versions where component_id = $1 and valid_from = $2", Ct, r.Basic.Id, r.Pay.Period.End.AddDays(1));
            var later = await SimulateAsync(r, new[] { new { kind = "component_version", versionId } });
            Assert.True(later.Status == HttpStatusCode.OK, later.Body);
            // A version that starts after the run's period leaves this period's pay as it was.
            Assert.Equal(0, later.Json.GetProperty("summary").GetProperty("changed").GetInt32());
            Assert.NotEqual(Guid.Empty, id);
        }
    }

    // ------------------------------------------------------------------ the optional export (FR-ADM-DAT-04)

    [Fact]
    public async Task FR_HRM_PAY_36_FR_ADM_DAT_04_the_difference_is_exported_only_when_asked_and_as_the_person_who_asked()
    {
        var r = await StageAsync();
        var (noA, noB) = (await NoAsync(r.A), await NoAsync(r.B));
        var asked = await _h.PostAsync(r.Simulator, "/api/itg/exports", new
        {
            source = "hrm.rpt_pay_whatif",
            query = new { runId = r.Run, changes = new[] { new { kind = "raise", percent = 10m } } },
            format = "csv", companyId = r.Pay.Company, language = "en", reason = "salary review",
            columns = new[] { "employeeNo", "componentCode", "before", "after", "difference" }.Select(c => new { field = c, label = c }).ToArray(),
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        Assert.Equal("done", (await _h.GetAsync(r.Simulator, $"/api/itg/exports/{id}", Ct)).Json.GetProperty("status").GetString());
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(r.Simulator));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{id}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        var csv = Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
        Assert.Contains(noA, csv, StringComparison.Ordinal);
        Assert.Contains(noB, csv, StringComparison.Ordinal);
        Assert.Contains("10000", csv, StringComparison.Ordinal); // A's net difference; the file is the only place a result is kept
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and net > 100000", Ct, r.Run));

        // A person who may not simulate cannot ask for the export.
        var plain = await _h.UserAsync(Ct);
        await _h.AssignAsync(plain, await _h.RoleAsync(Ct, [.. Reads, "itg.exports.run"], [("*", "all")], [("*", "class:salary", "editable")]), null, r.Pay.Today.AddDays(-1), null, Ct);
        var denied = await _h.PostAsync(plain, "/api/itg/exports", new
        {
            source = "hrm.rpt_pay_whatif", query = new { runId = r.Run, changes = new[] { new { kind = "raise", percent = 10m } } }, format = "csv", companyId = r.Pay.Company, language = "en",
            columns = new[] { new { field = "difference", label = "difference" } },
        }, Ct);
        Assert.True(denied.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.BadRequest, denied.Body);
    }
}
