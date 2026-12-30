using System.Net;
using System.Text.Json;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Contracts.Leave;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Separations;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Settlements;

/// <summary>
/// The final settlement of slice S1.43 through the real API, the real payroll engine and a real PostgreSQL: FR-HRM-PAY-26 (a worked example with every kind of line gives the
/// expected net), FR-HRM-PAY-27 (statement and full-and-final letter issued, acknowledged by the employee, the paid settlement final), FR-XM-29 (each of the six kinds of open item
/// blocks completion, each of the three resolutions releases it, a write-off needs a reason and an approval, a missing rule blocks with its message), FR-XM-05 and FR-XM-06 (never
/// changed once final, the run never reopened), FR-XM-32 (nobody approves their own settlement or write-off), GHR-06 and FR-HRM-ONB-17 (amounts only with the salary class and to
/// the employee themselves), ruling Q6 (cancel and redo before the run locks).
/// <para><b>Every policy, formula and number here is FICTIONAL and for tests only</b> (flags <c>test_*</c>); none stands for any law, notice rule, leave payout or end-of-service
/// benefit (AS-4, R-002, R-185). The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class SettlementTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string S = SettlementRig.Settlements;
    private static readonly string[] Permanent = ["permanent"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => SettlementRig.Iso(d);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<Guid> RunOfAsync(Guid settlement) => _h.ScalarAsync<Guid>("select pay_run_id from hrm.final_settlements where id = $1", Ct, settlement);

    private Task<string> StatusAsync(Guid settlement) => _h.ScalarAsync<string>("select status from hrm.final_settlements where id = $1", Ct, settlement);

    private async Task RefusedAsync(string constraint, string sql, params object?[] values)
    {
        await using var c = await _h.OwnerAsync(null, Ct);
        var e = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, sql, Ct, values));
        Assert.Equal(constraint, e.ConstraintName);
    }

    [Fact]
    public async Task FR_HRM_PAY_26_FR_HRM_PAY_27_FR_XM_05_a_worked_example_with_every_line_kind_gives_the_expected_net_and_is_final_once_paid()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync();

        // TEST ONLY leave: a type paid out up to 10 days at separation; 13 days taken over.
        var leaveCode = SettlementRig.Code("TL");
        var type = await _h.PostAsync(r.Hr, "/api/hrm/leave-types", new
        {
            companyId = r.Company, code = leaveCode, nameI18n = new { en = "TEST annual", ur = "ٹیسٹ سالانہ" }, isPaid = true, counting = "working_days", unit = "day",
            requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        }, Ct);
        Assert.True(type.Status == HttpStatusCode.Created, type.Body);
        var leaveFrom = r.Today.AddYears(-10);
        var (leavePolicy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "leave", new { types = new[] { new { leaveType = leaveCode, entitlement = new { model = "manual" }, encashment = new { cap = 10 } } } }, leaveFrom, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Hr, r.Company, "leave", leaveFrom, Ct, (leavePolicy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]))).Status);

        // The leaver: joined 3 years and a month before the last month, basic 60,000; a staff loan of 30,000 outstanding.
        var lastDay = r.LastMonth.AddDays(19);
        var (e, user) = await r.HireAsync(r.LastMonth.AddYears(-3).AddMonths(-1), 60_000m);
        var opening = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{e}/leave-ledger", new { leaveTypeId = type.Json.GetProperty("id").GetGuid(), kind = "opening", quantity = 13m, entryDate = Iso(r.LastMonth), reason = "TEST taken over" }, Ct);
        Assert.True(opening.Status == HttpStatusCode.Created, opening.Body);
        var loan = await r.LoanAsync(e, 30_000m);

        // Resigned on the first of the last month with 30 days' notice and left on the 20th: 11 days not given (TEST ONLY).
        var separation = await r.SeparationAsync(e, "resignation", r.LastMonth, 30, lastDay, completed: true);
        var id = await r.OpenAsync(separation);
        var run = await RunOfAsync(id);
        Assert.Equal("final_settlement|created", await _h.ScalarAsync<string>("select kind || '|' || status from hrm.pay_runs where id = $1", Ct, run));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Maker, S, new { separationId = separation }, Ct)).Status); // one settlement per employment

        var draft = await r.DetailAsync(id);
        Assert.Equal("draft", draft.GetProperty("status").GetString());
        Assert.Equal(Iso(lastDay), draft.GetProperty("lastWorkingDay").GetString());
        Assert.Equal(HttpStatusCode.OK, (await r.ResolveAsync(id, SettlementRig.Item(draft, "loans"), "recovered")).Status);
        var asset = await _h.PostAsync(r.Maker, $"{S}/{id}/assets", new { title = "TEST laptop", amount = 5_000m }, Ct);
        Assert.True(asset.Status == HttpStatusCode.Created, asset.Body);
        Assert.Equal(HttpStatusCode.OK, (await r.ResolveAsync(id, asset.Json.GetProperty("id").GetGuid(), "recovered")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Maker, $"{S}/{id}/lines", new { kind = "bonus", amount = 10_000m }, Ct)).Status); // a manual line needs a note
        var bonus = await _h.PostAsync(r.Maker, $"{S}/{id}/lines", new { kind = "bonus", amount = 10_000m, note = "TEST retention bonus" }, Ct);
        Assert.True(bonus.Status == HttpStatusCode.Created, bonus.Body);

        // FR-HRM-PAY-26 by hand (TEST ONLY): gratuity one wage of 60,000 per whole year x 3 = 180,000; leave 10 of 13 days (the cap) x 60,000 / 30 = 20,000;
        // notice 11 days x 60,000 / 30 = 22,000 recovered (a resignation), none paid; the loan's 30,000 and the asset's 5,000 recovered; the bonus 10,000.
        var calculated = await r.CalculateAsync(id);
        Assert.Equal("calculated", calculated.GetProperty("status").GetString());
        Assert.Equal(180_000m, SettlementRig.Line(calculated, "gratuity").GetProperty("amount").GetDecimal());
        Assert.Equal(20_000m, SettlementRig.Line(calculated, "leave_encashment").GetProperty("amount").GetDecimal());
        Assert.Equal(22_000m, SettlementRig.Line(calculated, "notice_recovery").GetProperty("amount").GetDecimal());
        Assert.Equal(("not_applicable", 0m), (SettlementRig.Line(calculated, "notice_pay").GetProperty("status").GetString(), SettlementRig.Line(calculated, "notice_pay").GetProperty("amount").GetDecimal()));
        Assert.Equal(30_000m, SettlementRig.Line(calculated, "loan_recovery").GetProperty("amount").GetDecimal());
        Assert.Equal(5_000m, SettlementRig.Line(calculated, "asset_recovery").GetProperty("amount").GetDecimal());
        Assert.Equal(10_000m, SettlementRig.Line(calculated, "bonus").GetProperty("amount").GetDecimal());
        Assert.Contains(SettlementRig.Line(calculated, "gratuity").GetProperty("steps").EnumerateArray(), s => s.GetString()!.Contains("counted years", StringComparison.Ordinal));

        // The run has not worked the lines out yet: the settlement cannot be sent.
        var early = await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct);
        Assert.True(early.Status == HttpStatusCode.Conflict && early.Body.Contains("errors.hrm.settlement.run_not_calculated", StringComparison.Ordinal), early.Body);
        await r.CalculateRunAsync(run);

        // The net (TEST ONLY): basic for 1 to 20 of the month by calendar days, plus the settlement lines (the test currency keeps four decimals).
        var days = DateTime.DaysInMonth(r.LastMonth.Year, r.LastMonth.Month);
        var basic = decimal.Round(60_000m * 20m / days, 4, MidpointRounding.AwayFromZero);
        var expected = basic + 180_000m + 20_000m + 10_000m - 22_000m - 30_000m - 5_000m;
        var ready = await r.DetailAsync(id);
        Assert.Equal(expected, ready.GetProperty("result").GetProperty("net").GetDecimal());
        Assert.All(ready.GetProperty("lines").EnumerateArray().Where(l => l.GetProperty("amount").GetDecimal() != 0m), l => Assert.True(l.GetProperty("inRun").GetBoolean()));

        // Maker-checker (FR-XM-32): the maker sends it; a payroll manager who prepared nothing approves it.
        var sent = await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Maker, $"{S}/{id}/lines", new { kind = "bonus", amount = 1m, note = "TEST late" }, Ct)).Status);
        var approved = await r.DecideAsync(SettlementEvents.DocumentType, id, r.Approver);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("approved|cleared", await _h.ScalarAsync<string>("select status || '|' || clearance_status from hrm.final_settlements where id = $1", Ct, id));
        Assert.Equal(expected, await _h.ScalarAsync<decimal>("select net_amount from hrm.final_settlements where id = $1", Ct, id));

        // FR-HRM-PAY-27: the statement and the full-and-final letter, issued with the settlement's figures and kept with the employee's letters.
        var documents = await _h.PostAsync(r.Hr, $"{S}/{id}/documents", new { }, Ct);
        Assert.True(documents.Status == HttpStatusCode.OK, documents.Body);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.employee_letters where source_type = 'hrm.final_settlements' and source_id = $1 and status = 'issued' and generated_document_id is not null", Ct, id));
        var statementData = await _h.ScalarAsync<string>("select data::text from hrm.employee_letters where id = (select statement_letter_id from hrm.final_settlements where id = $1)", Ct, id);
        Assert.Contains("180000.00", statementData, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Hr, $"{S}/{id}/documents", new { }, Ct)).Status); // issued once

        // FR-HRM-ONB-17: the employee sees the status, their own net and the documents, and acknowledges them.
        var mine = await _h.GetAsync(user, "/api/hrm/me/settlement", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        var own = mine.Json.GetProperty("items")[0];
        Assert.Equal(("approved", expected, 2, true), (own.GetProperty("status").GetString(), own.GetProperty("netAmount").GetDecimal(), own.GetProperty("documents").GetArrayLength(), own.GetProperty("canAcknowledge").GetBoolean()));
        var (_, colleague) = await r.HireAsync(r.LastMonth.AddYears(-1), 30_000m);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(colleague, $"/api/hrm/me/settlement/{id}/acknowledge", new { }, Ct)).Status); // only one's own
        Assert.Empty((await _h.GetAsync(colleague, "/api/hrm/me/settlement", Ct)).Json.GetProperty("items").EnumerateArray());
        var ack = await _h.PostAsync(user, $"/api/hrm/me/settlement/{id}/acknowledge", new { }, Ct);
        Assert.True(ack.Status == HttpStatusCode.OK, ack.Body);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.employee_letters where source_id = $1 and status = 'acknowledged'", Ct, id));

        // The run locks only now; its lock settles the loan in the loan ledger and posts the leave paid out (S1.41, S1.32).
        var locked = await r.LockRunAsync(run);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.Equal("settled|0.0000", await _h.ScalarAsync<string>("select l.status || '|' || (select sum(amount) from hrm.loan_transactions t where t.loan_id = l.id) from hrm.loans l where l.id = $1", Ct, loan));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.loan_transactions where loan_id = $1 and kind = 'settlement_recovery' and amount = -30000", Ct, loan));
        Assert.Equal(-10m, await _h.ScalarAsync<decimal>("select coalesce(sum(quantity), 0) from hrm.leave_ledger where employment_id = $1 and kind = 'encashment' and source_type = 'hrm.final_settlements'", Ct, e));

        // A final-settlement run is never reopened (ruling Q6): a mistake is an adjustment (FR-XM-27).
        var reopen = await _h.PostAsync(r.Hr, $"/api/hrm/pay-runs/{run}/reopen", new { reason = "TEST mistake" }, Ct);
        Assert.True(reopen.Status == HttpStatusCode.Conflict && reopen.Body.Contains("errors.hrm.settlement.run_reopen", StringComparison.Ordinal), reopen.Body);

        // Paid (S1.40a reports it through the run's stages): the settlement is paid and never changes again (FR-XM-05); the run is never reopened (Q6).
        var paid = await r.InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPaidAsync(run, r.Hr, null, Ct));
        Assert.True(paid.Changed, paid.ErrorKey);
        Assert.Equal("paid", await StatusAsync(id));
        var final = await r.DetailAsync(id);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Maker, $"{S}/{id}/calculate", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Maker, $"{S}/{id}/cancel", new { reason = "TEST" }, Ct)).Status);
        await RefusedAsync("ck_final_settlement_lines_frozen", "update hrm.final_settlement_lines set amount = amount + 1 where settlement_id = $1", id);
        await RefusedAsync("ck_final_settlement_lines_frozen", "delete from hrm.final_settlement_lines where settlement_id = $1", id);
        await RefusedAsync("ck_final_settlements_lock", "update hrm.final_settlements set net_amount = 1 where id = $1", id);
        await RefusedAsync("ck_final_settlements_lock", "delete from hrm.final_settlements where id = $1", id);
        await RefusedAsync("ck_final_settlement_items_frozen", "update hrm.final_settlement_items set reason = 'x' where settlement_id = $1", id);
        Assert.Equal("paid", final.GetProperty("status").GetString());
    }

    /// <summary>S1.83b (R-2145, D4; what R-468 left to S1.43): the liability set aside for a leaver is released by the settlement that pays it, or that says nothing is due.</summary>
    /// <summary>R-3521: a settlement never keeps pointing to a cancelled letter, and the leaver can always accept it.</summary>
    [Fact]
    public async Task R3521_FR_HRM_PAY_27_FR_HRM_ONB_17_FR_XM_05_a_letter_of_the_settlement_that_is_made_anew_is_the_one_the_leaver_accepts()
    {
        const string Letters = "/api/hrm/letters";
        const string Lock = "ck_final_settlements_lock";
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(grantsNone: true);
        var (e, user) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        var id = await r.OpenAsync(await r.SeparationAsync(e, "retirement", r.LastMonth, 0, r.LastMonth.AddDays(9), completed: true));
        await r.CalculateAsync(id);
        await r.CalculateRunAsync(await RunOfAsync(id));
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.DocumentType, id, r.Approver)).Status);
        async Task MakeAsync()
        {
            var made = await _h.PostAsync(r.Maker, $"{S}/{id}/documents", new { }, Ct);
            Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        }

        async Task<JsonElement> DocumentsAsync() => (await _h.GetAsync(r.Maker, $"{S}/{id}", Ct)).Json.GetProperty("documents");
        async Task<JsonElement> LetterAsync(Guid letter) => (await _h.GetAsync(r.Approver, $"{Letters}/{letter}", Ct)).Json.GetProperty("letter");
        async Task<Answer> CancelAsync(Guid letter, bool reissue) =>
            await _h.PostAsync(r.Approver, $"{Letters}/{letter}/cancel", new { reason = "TEST misprint", reissue, rowVersion = (await LetterAsync(letter)).GetProperty("rowVersion").GetInt64() }, Ct);
        async Task<JsonElement> MineAsync() => (await _h.GetAsync(user, "/api/hrm/me/settlement", Ct)).Json.GetProperty("items")[0];
        Task<Answer> AcceptAsync() => _h.PostAsync(user, $"/api/hrm/me/settlement/{id}/acknowledge", new { }, Ct);

        await MakeAsync();
        var first = (await DocumentsAsync()).GetProperty("statementLetterId").GetGuid();
        var letter = (await DocumentsAsync()).GetProperty("finalLetterId").GetGuid();
        await RefusedAsync(Lock, "update hrm.final_settlements set statement_letter_id = null where id = $1", id); // while the letter stands

        // The statement is cancelled and made anew: until the new one is given the leaver has nothing to accept, and then it is that one.
        var replaced = await CancelAsync(first, reissue: true);
        Assert.True(replaced.Status == HttpStatusCode.OK, replaced.Body);
        var next = replaced.Json.GetProperty("reissued");
        var second = next.GetProperty("id").GetGuid();
        Assert.Equal(JsonValueKind.Null, (await DocumentsAsync()).GetProperty("statementLetterId").ValueKind);
        var waiting = await MineAsync();
        Assert.False(waiting.GetProperty("canAcknowledge").GetBoolean());
        Assert.Equal(letter, Assert.Single(waiting.GetProperty("documents").EnumerateArray()).GetProperty("letterId").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, (await AcceptAsync()).Status);
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Contains("errors.hrm.settlement.cancel_letters_first", (await _h.PostAsync(checker, $"{S}/{id}/cancel", new { reason = "TEST" }, Ct)).Body, StringComparison.Ordinal);
        var issued = await _h.PostAsync(r.Approver, $"{Letters}/{second}/issue", new { rowVersion = next.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(issued.Status == HttpStatusCode.OK, issued.Body);
        Assert.Equal(second, (await DocumentsAsync()).GetProperty("statementLetterId").GetGuid());
        Assert.Equal(await _h.ScalarAsync<Guid>("select generated_document_id from hrm.employee_letters where id = $1", Ct, second), (await DocumentsAsync()).GetProperty("statementDocumentId").GetGuid());

        // Cancelled without a new one: "Make documents" makes that one again and leaves the other; a draft that waits is taken up, not doubled.
        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(letter, reissue: false)).Status);
        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(second, reissue: true)).Status);
        await MakeAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Maker, $"{S}/{id}/documents", new { }, Ct)).Status);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.employee_letters where source_id = $1 and status = 'issued'", Ct, id));
        Assert.Equal(5L, await _h.ScalarAsync<long>("select count(*) from hrm.employee_letters where source_id = $1", Ct, id));

        var mine = await MineAsync();
        Assert.Equal((true, 2), (mine.GetProperty("canAcknowledge").GetBoolean(), mine.GetProperty("documents").GetArrayLength()));
        var accepted = await AcceptAsync();
        Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.employee_letters where source_id = $1 and status = 'acknowledged'", Ct, id));

        // Once accepted, both stay.
        foreach (var name in new[] { "statementLetterId", "finalLetterId" })
        {
            var stays = await CancelAsync((await DocumentsAsync()).GetProperty(name).GetGuid(), reissue: true);
            Assert.True(stays.Status == HttpStatusCode.Conflict && stays.Body.Contains("errors.hrm.letters.settlement_accepted", StringComparison.Ordinal), stays.Body);
        }

        await RefusedAsync(Lock, "update hrm.final_settlements set final_letter_id = null where id = $1", id);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.employee_letters where source_id = $1 and status = 'acknowledged'", Ct, id));
    }

    /// <summary>R-3522: "all dues are settled" is a full-and-final letter; its two kinds need no amount in the text.</summary>
    [Fact]
    public async Task R3522_FR_HRM_PAY_27_an_own_full_and_final_text_without_an_amount_is_issued()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(grantsNone: true);
        var (e, _) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        var id = await r.OpenAsync(await r.SeparationAsync(e, "retirement", r.LastMonth, 0, r.LastMonth.AddDays(9), completed: true));
        await r.CalculateAsync(id);
        await r.CalculateRunAsync(await RunOfAsync(id));
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.DocumentType, id, r.Approver)).Status);
        var own = await _h.PostAsync(r.Admin, "/api/doc/templates", new { code = "letter_full_final_letter", name = new { en = "Own" }, kind = "letter", entityType = "hrm.employee_letters", language = "en", outputFormat = "pdf",
            companyId = r.Company, body = "<p>{{ employee.full_name }}: all dues are settled.</p>" }, Ct);
        Assert.True(own.Status == HttpStatusCode.Created, own.Body);
        var draft = (await _h.GetAsync(r.Admin, $"/api/doc/templates/{own.Json.GetProperty("id").GetGuid()}/versions", Ct)).Json.EnumerateArray().Single();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Admin, $"/api/doc/templates/versions/{draft.GetProperty("id").GetGuid()}/activate", new { rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        var made = await _h.PostAsync(r.Maker, $"{S}/{id}/documents", new { }, Ct);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        Assert.True(await _h.ScalarAsync<bool>("select contains_salary from hrm.employee_letters where id = $1", Ct, made.Json.GetProperty("finalLetterId").GetGuid())); // still closed to whoever may not see a salary
    }

    [Fact]
    public async Task FR_HRM_CMP_07_FR_XM_29_FR_XM_05_S183b_the_lock_of_a_settlement_releases_what_was_set_aside_for_the_leaver_once_also_when_it_paid_nothing_and_nobody_elses()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.LeaveYearFromAsync(r.LastMonth.AddMonths(-1)); // both months of the case lie in one leave year (R-3220)
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(false, "termination"); // TEST ONLY: a termination earns none
        var leaveCode = SettlementRig.Code("TL");
        var type = await _h.PostAsync(r.Hr, "/api/hrm/leave-types", new
        {
            companyId = r.Company, code = leaveCode, nameI18n = new { en = "TEST annual", ur = "ٹیسٹ سالانہ" }, isPaid = true, counting = "working_days", unit = "day",
            requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        }, Ct);
        Assert.True(type.Status == HttpStatusCode.Created, type.Body);
        var from = r.Today.AddYears(-10);
        var (leavePolicy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "leave", new { types = new[] { new { leaveType = leaveCode, entitlement = new { model = "manual" }, encashment = new { cap = 10 } } } }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Hr, r.Company, "leave", from, Ct, (leavePolicy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]))).Status);

        // Four people on 60,000, three whole years at the end of the month before last; the first holds 13 days of leave.
        var before = r.LastMonth.AddMonths(-1);
        var people = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            people.Add((await r.HireAsync(before.AddYears(-3), 60_000m)).Employment);
        }

        var (resigned, dismissed, unsettled, stays) = (people[0], people[1], people[2], people[3]);
        var opening = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{resigned}/leave-ledger", new { leaveTypeId = type.Json.GetProperty("id").GetGuid(), kind = "opening", quantity = 13m, entryDate = Iso(before), reason = "TEST taken over" }, Ct);
        Assert.True(opening.Status == HttpStatusCode.Created, opening.Body);
        var currency = (await _h.ScalarAsync<string>("select currency_code from hrm.pay_groups where id = $1", Ct, r.O.PayGroup)).Trim();

        // Set aside for the month before last (TEST ONLY, by hand): 3 x 60,000 = 180,000 of gratuity each; 10 of the 13 days x 60,000 / 30 = 20,000 of leave.
        var earlier = await r.RegularMonthAsync(before);
        await r.AccrueAsync(earlier);
        Assert.All(await Task.WhenAll(people.Select(p => r.LiabilityAsync(p, "gratuity"))), l => Assert.Equal($"180000:180000:{currency}", l));
        Assert.Equal($"20000:20000:{currency}", await r.LiabilityAsync(resigned, "leave_encashment"));

        // Three leave in the last month. The first settlement pays 180,000 and 20,000; the second pays no gratuity (a termination, TEST ONLY); the third leaver has no settlement yet.
        var lastDay = r.LastMonth.AddDays(19);
        foreach (var (employment, kind, gratuity) in new[] { (resigned, "resignation", 180_000m), (dismissed, "termination", 0m) })
        {
            var id = await r.OpenAsync(await r.SeparationAsync(employment, kind, r.LastMonth, 0, lastDay, completed: true));
            var calculated = await r.CalculateAsync(id);
            Assert.Equal(gratuity, SettlementRig.Line(calculated, "gratuity").GetProperty("amount").GetDecimal());
            var run = await RunOfAsync(id);
            await r.CalculateRunAsync(run);
            var sent = await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct);
            Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
            Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.DocumentType, id, r.Approver)).Status);
            Assert.Equal($"180000:180000:{currency}", await r.LiabilityAsync(employment, "gratuity")); // approved is not settled: the lock is
            var locked = await r.LockRunAsync(run);
            Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
            Assert.Equal($"180000:180000:{currency},-180000:0:{currency}", await r.LiabilityAsync(employment, "gratuity"));
            Assert.Equal(gratuity == 0m ? 1 : 2, await _h.ScalarAsync<int>("select (e->>'liabilitiesReleased')::int from hrm.pay_runs r, jsonb_array_elements(r.stage_log) e where r.id = $1 and e ? 'liabilitiesReleased'", Ct, run));
        }

        await r.SeparationAsync(unsettled, "resignation", r.LastMonth, 0, lastDay, completed: true);

        // One closing movement each, in the settlement's period, in the pay group's currency; the rows before it are untouched (FR-XM-05).
        Assert.Equal($"180000:180000:{currency},-180000:0:{currency}", await r.LiabilityAsync(resigned, "gratuity"));
        Assert.Equal($"20000:20000:{currency},-20000:0:{currency}", await r.LiabilityAsync(resigned, "leave_encashment"));
        Assert.Equal($"180000:180000:{currency},-180000:0:{currency}", await r.LiabilityAsync(dismissed, "gratuity"));
        Assert.Equal($"180000:180000:{currency}", await r.LiabilityAsync(unsettled, "gratuity"));
        Assert.Equal($"180000:180000:{currency}", await r.LiabilityAsync(stays, "gratuity"));

        // Finance hears of each release like of any accrual: the kind and the movement of the period, never a person.
        var own = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, r.O.PayGroup, r.LastMonth);
        Assert.Equal($"gratuity:-180000:{currency},gratuity:-180000:{currency},leave_encashment:-20000:{currency}", await _h.ScalarAsync<string>("""
            select string_agg((k->>'kind') || ':' || (k->>'movement')::numeric(19,0) || ':' || (o.payload->>'currencyCode'), ',' order by k->>'kind')
            from hrm.outbox_messages o, jsonb_array_elements(o.payload->'byKind') k where o.event_type = 'hrm.liability.accrued' and o.aggregate_id = $1
            """, Ct, own));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.liability.accrued' and aggregate_id = $1 and (payload::text like '%' || $2 || '%' or payload::text like '%' || $3 || '%')", Ct,
            own, resigned.ToString(), dismissed.ToString()));

        // The month's own accrual, and the earlier month's again, set nothing aside for them a second time; the one who stays goes on.
        Assert.Equal(own, await r.RegularMonthAsync(r.LastMonth));
        await r.AccrueAsync(own);
        await r.AccrueAsync(earlier);
        Assert.Equal($"180000:180000:{currency},-180000:0:{currency}", await r.LiabilityAsync(resigned, "gratuity"));
        Assert.Equal($"180000:180000:{currency},-180000:0:{currency}", await r.LiabilityAsync(dismissed, "gratuity"));
        Assert.StartsWith("180000:180000", await r.LiabilityAsync(stays, "gratuity"), StringComparison.Ordinal);
    }

    /// <summary>
    /// Review S1.83b M2 (R-2147): somebody who leaves on the last day of the leave year is paid the same whether the year end was confirmed before or after the settlement, and when the leaving was recorded only
    /// after it; never in both years, never lost. TEST ONLY: up to 8 days paid out at 60,000 / 30 = 2,000 a day, up to 5 carried over: 15 days are 16,000 (a cap, and at a year end a lapse of 2), 6 days are 12,000.
    /// </summary>
    [Theory]
    [InlineData("year end first")]
    [InlineData("settlement first")]
    [InlineData("leaving recorded after the year end")]
    public async Task FR_HRM_PAY_26_FR_HRM_LVE_11_FR_HRM_LVE_13_S183b_leaving_on_the_last_day_of_the_leave_year_pays_the_same_whatever_came_first(string order)
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(true);
        var type = await PayableLeaveAsync(r, new { cap = 8, rateBasis = "basic" }, new { cap = 5, expiryMonths = 3 });
        var year = r.Today.Year - 1;
        var last = new DateOnly(year, 12, 31);
        var people = new List<Guid>();
        foreach (var days in new[] { 15m, 6m, 15m })
        {
            people.Add((await r.HireAsync(new DateOnly(year - 1, 1, 1), 60_000m)).Employment);
            await LeaveEntryAsync(r, people[^1], type, days, new DateOnly(year, 6, 1));
        }

        var (many, few, stays) = (people[0], people[1], people[2]);
        Dictionary<Guid, Guid> separations = [];
        async Task LeaveAsync()
        {
            foreach (var e in new[] { many, few })
            {
                separations[e] = await r.SeparationAsync(e, "retirement", new DateOnly(year, 12, 1), 0, last, completed: true);
            }
        }

        async Task SettleAsync()
        {
            foreach (var (e, amount) in new[] { (many, 16_000m), (few, 12_000m) })
            {
                var id = await r.OpenAsync(separations[e]);
                Assert.Equal(amount, SettlementRig.Line(await r.CalculateAsync(id), "leave_encashment").GetProperty("amount").GetDecimal());
                Assert.Equal(amount, await OwedAsync(r, e, last)); // the liability of a person who has left: the same rule
                await SettledAsync(r, id);
            }
        }

        if (order == "year end first")
        {
            await LeaveAsync();
            await YearEndAsync(r, year);
            await SettleAsync();
        }
        else if (order == "settlement first")
        {
            await LeaveAsync();
            await SettleAsync();
            await YearEndAsync(r, year);
        }
        else
        {
            await YearEndAsync(r, year); // both were taken to be staying: 5 carried and 8 paid out of 15 (2 lapsed), 5 carried and 1 paid out of 6
            await LeaveAsync();
            await SettleAsync();
        }

        // Payroll is given no year-end payout of a leaver (the settlement paid it), and that of the one who stays.
        var fed = await r.InCustomerScopeAsync(sp => sp.GetRequiredService<ILeaveEncashments>().ForAsync(people, new DateOnly(year, 1, 1), r.Today, Ct));
        Assert.Equal([(stays, 8m)], fed.Where(f => f.Source == "year_end").Select(f => (f.EmploymentId, f.Units)).ToList());

        // The ledger gives out exactly the days paid, once, over both years: 8 and 6. Recorded late, the year end had already taken out 8 and 1: nothing more, and 5 from the year that holds the carried days.
        Assert.Equal((-8m, -6m), (await PaidOutAsync(many), await PaidOutAsync(few)));
        var late = order == "leaving recorded after the year end";
        Assert.Equal(late ? $"{year + 1}:-5" : $"{year}:-6", await SettlementEntriesAsync(few));
        Assert.Equal(late ? string.Empty : $"{year}:-8", await SettlementEntriesAsync(many));
        Assert.Equal(late ? 2L : 0L, await _h.ScalarAsync<long>("select count(*) from hrm.leave_ledger where employment_id = any($1) and reason = 'year_end_in'", Ct, new[] { many, few }));
        Assert.Equal(5m, await _h.ScalarAsync<decimal>("select sum(quantity) from hrm.leave_ledger where employment_id = $1 and leave_year = $2", Ct, stays, year + 1));

        Task<decimal> PaidOutAsync(Guid e) => _h.ScalarAsync<decimal>("select sum(quantity) from hrm.leave_ledger where employment_id = $1 and kind = 'encashment'", Ct, e);
        Task<string> SettlementEntriesAsync(Guid e) => _h.ScalarAsync<string>("select coalesce(string_agg(leave_year || ':' || quantity::int, ',' order by leave_year), '') from hrm.leave_ledger where employment_id = $1 and source_type = 'hrm.final_settlements'", Ct, e);
    }

    /// <summary>
    /// CR-230, R-3234: a leaving recorded late. The nightly job had let 10 days lapse after the last day; the settlement pays 8 of them (TEST ONLY: 2,000 a day), so the lapse is taken back and the leave year ends
    /// at what was never paid, never below zero. A lapse from before the last day stays.
    /// </summary>
    [Fact]
    public async Task FR_HRM_PAY_26_FR_HRM_LVE_04_CR_230_days_that_lapsed_after_the_last_day_and_are_paid_by_the_settlement_leave_the_account_once()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(true);
        var type = await PayableLeaveAsync(r, new { cap = 8, rateBasis = "basic" }, null);
        var year = r.Today.Year - 1;
        var leaver = (await r.HireAsync(new DateOnly(year - 1, 1, 1), 60_000m)).Employment;
        await LeaveEntryAsync(r, leaver, type, 3m, new DateOnly(year, 5, 1), new DateOnly(year, 6, 30));
        await LeaveEntryAsync(r, leaver, type, 10m, new DateOnly(year, 6, 1), new DateOnly(year, 8, 15), "grant");
        await using (var jobs = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await jobs.QueueAsync("hrm.leave_expiry", ct: Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        }

        Assert.Equal(0m, await BalanceAsync());
        var id = await r.OpenAsync(await r.SeparationAsync(leaver, "retirement", new DateOnly(year, 7, 1), 0, new DateOnly(year, 7, 31), completed: true));
        Assert.Equal(16_000m, SettlementRig.Line(await r.CalculateAsync(id), "leave_encashment").GetProperty("amount").GetDecimal());
        await SettledAsync(r, id);
        Assert.Equal(2m, await BalanceAsync()); // 13 in, 3 lapsed before the last day, 8 paid
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.leave_ledger where employment_id = $1 and reverses_entry_id is not null", Ct, leaver));

        Task<decimal> BalanceAsync() => _h.ScalarAsync<decimal>("select sum(quantity) from hrm.leave_ledger where employment_id = $1 and leave_year = $2", Ct, leaver, year);
    }

    /// <summary>
    /// Re-check of S1.83b, M3 (R-2147): somebody leaves on 10 January with 15 days of the old leave year. TEST ONLY: up to 8 days paid out at 2,000 a day, up to 5 carried over. With the year end confirmed first the
    /// 5 carried days are 10,000 (the 8 are paid by payroll, 2 lapse). Settled before it, the line waits and names the year end: nothing can be sent, nothing is released, the old year's days stay owed; after the
    /// year end it pays the same 10,000.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FR_HRM_PAY_26_FR_HRM_LVE_11_FR_HRM_CMP_07_S183b_leaving_just_after_the_leave_year_waits_for_its_year_end_and_is_then_paid_the_same(bool yearEndFirst)
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(true);
        var type = await PayableLeaveAsync(r, new { cap = 8, rateBasis = "basic" }, new { cap = 5, expiryMonths = 3 });
        var year = r.Today.AddDays(-15).Year - 1; // the last day lies behind today, whatever the date
        var last = new DateOnly(year + 1, 1, 10);
        var leaver = (await r.HireAsync(new DateOnly(year - 1, 1, 1), 60_000m)).Employment;
        await LeaveEntryAsync(r, leaver, type, 15m, new DateOnly(year, 6, 1));
        var separation = await r.SeparationAsync(leaver, "retirement", new DateOnly(year, 12, 20), 0, last, completed: true);
        if (yearEndFirst)
        {
            await YearEndAsync(r, year);
        }

        var id = await r.OpenAsync(separation);
        if (!yearEndFirst)
        {
            var waits = await r.CalculateAsync(id);
            var line = SettlementRig.Line(waits, "leave_encashment");
            Assert.Equal(("incomplete", "errors.hrm.settlement.leave_waits_for_year_end", 0m), (line.GetProperty("status").GetString(), line.GetProperty("reasonKey").GetString(), line.GetProperty("amount").GetDecimal()));
            Assert.Contains("errors.hrm.settlement.lines_incomplete", waits.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
            Assert.Equal(16_000m, await OwedAsync(r, leaver, last)); // as for anybody: 8 of the 15 days are payable
            Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct)).Status);
            await YearEndAsync(r, year);
        }

        Assert.Equal(10_000m, SettlementRig.Line(await r.CalculateAsync(id), "leave_encashment").GetProperty("amount").GetDecimal());
        Assert.Equal(10_000m, await OwedAsync(r, leaver, last));
        await SettledAsync(r, id);
        Assert.Equal($"{year}:-8,{year + 1}:-5", await _h.ScalarAsync<string>("select string_agg(leave_year || ':' || quantity::int, ',' order by leave_year) from hrm.leave_ledger where employment_id = $1 and kind = 'encashment'", Ct, leaver));
    }

    /// <summary>
    /// Review S1.83b L1 and the release's limit (R-2145): a settlement that locks before the month's salary run does not make the nightly job take the month as done; and leave that no policy decides on is unpaid
    /// for want of a rule, so what was set aside for it stays.
    /// </summary>
    [Fact]
    public async Task FR_HRM_CMP_07_S183b_a_release_is_no_accrual_of_its_month_and_never_clears_leave_that_no_policy_decided_on()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.LeaveYearFromAsync(r.LastMonth.AddMonths(-2)); // the three months of the case lie in one leave year (R-3220)
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync();
        var type = await PayableLeaveAsync(r, new { cap = 10 }, null);
        var (m0, m1, m2) = (r.LastMonth.AddMonths(-2), r.LastMonth.AddMonths(-1), r.LastMonth);
        var leaver = (await r.HireAsync(m1.AddYears(-3).AddDays(4), 60_000m)).Employment;
        var stays = (await r.HireAsync(m1.AddYears(-3).AddDays(4), 60_000m)).Employment;
        await LeaveEntryAsync(r, leaver, type, 13m, m0);
        var p0 = await r.RegularMonthAsync(m0);
        await r.AccrueAsync(p0);
        Assert.StartsWith("120000:120000", await r.LiabilityAsync(leaver, "gratuity"), StringComparison.Ordinal); // two whole years at 60,000 (TEST ONLY)
        Assert.StartsWith("20000:20000", await r.LiabilityAsync(leaver, "leave_encashment"), StringComparison.Ordinal);

        // From the next month the leave policy names another type only: nothing says what happens to the 13 days.
        await PayableLeaveAsync(r, new { cap = 10 }, null, m1);
        var id = await r.OpenAsync(await r.SeparationAsync(leaver, "retirement", m1, 0, m1.AddDays(19), completed: true));
        Assert.Equal("not_applicable", SettlementRig.Line(await r.CalculateAsync(id), "leave_encashment").GetProperty("status").GetString());
        await SettledAsync(r, id);
        Assert.Contains(",-120000:0:", await r.LiabilityAsync(leaver, "gratuity"), StringComparison.Ordinal);
        Assert.DoesNotContain(",", await r.LiabilityAsync(leaver, "leave_encashment"), StringComparison.Ordinal); // still 20,000

        // The month's salary run and the next one are locked before the nightly job runs: the job does both months, 60,000 more for the third year in the first of them.
        var p1 = await r.RegularMonthAsync(m1);
        await r.RegularMonthAsync(m2);
        await using (var jobs = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await jobs.QueueAsync("hrm.liability_accrue", ct: Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        }

        Assert.Equal(60_000m, await _h.ScalarAsync<decimal>("select sum(movement) from hrm.liability_accruals where employment_id = $1 and kind = 'gratuity' and pay_period_id = $2", Ct, stays, p1));
        Assert.Contains(",-120000:0:", await r.LiabilityAsync(leaver, "gratuity"), StringComparison.Ordinal);
    }

    /// <summary>
    /// Review of S1.83b, L7: one settlement pays the days of one leave type and leaves those of another, which no policy decides on any more. What was set aside goes down by what was paid; the rest
    /// stays for the undecided days, and no later accrual touches it.
    /// </summary>
    [Fact]
    public async Task FR_HRM_CMP_07_FR_HRM_LVE_13_S183d_days_no_policy_decided_on_keep_their_set_aside_when_another_leave_type_is_paid()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.LeaveYearFromAsync(r.LastMonth.AddMonths(-2)); // the three months of the case lie in one leave year (R-3220)
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync();
        var (m0, m1) = (r.LastMonth.AddMonths(-2), r.LastMonth.AddMonths(-1));
        var types = new List<(Guid Id, string Code)>();
        for (var i = 0; i < 2; i++)
        {
            var code = SettlementRig.Code("TL");
            var type = await _h.PostAsync(r.Hr, "/api/hrm/leave-types", new
            {
                companyId = r.Company, code, nameI18n = new { en = "TEST leave", ur = "ٹیسٹ رخصت" }, isPaid = true, counting = "working_days", unit = "day", requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
            }, Ct);
            Assert.True(type.Status == HttpStatusCode.Created, type.Body);
            types.Add((type.Json.GetProperty("id").GetGuid(), code));
        }

        async Task PolicyAsync(DateOnly from, params string[] codes)
        {
            var rules = codes.Select(c => new { leaveType = c, entitlement = new { model = "manual" }, encashment = new { cap = 10 } }).ToArray();
            var (policy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "leave", new { types = rules }, from, Ct);
            var set = await _h.ActivateSetAsync(r.Hr, r.Company, "leave", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
            Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        }

        await PolicyAsync(r.Today.AddYears(-10), types[0].Code, types[1].Code);
        var leaver = (await r.HireAsync(m1.AddYears(-3).AddDays(4), 60_000m)).Employment;
        await LeaveEntryAsync(r, leaver, types[0].Id, 13m, m0);
        await LeaveEntryAsync(r, leaver, types[1].Id, 5m, m0);
        await r.AccrueAsync(await r.RegularMonthAsync(m0));
        Assert.StartsWith("30000:30000", await r.LiabilityAsync(leaver, "leave_encashment"), StringComparison.Ordinal); // by hand: (10 of 13 + 5) days x 60,000 / 30 (TEST ONLY)

        // From the next month the policy names the first type only. The settlement pays its 10 days, 20,000; nothing says what happens to the other 5.
        await PolicyAsync(m1, types[0].Code);
        var id = await r.OpenAsync(await r.SeparationAsync(leaver, "retirement", m1, 0, m1.AddDays(19), completed: true));
        Assert.Equal(20_000m, SettlementRig.Line(await r.CalculateAsync(id), "leave_encashment").GetProperty("amount").GetDecimal());
        await SettledAsync(r, id);
        var currency = (await _h.ScalarAsync<string>("select currency_code from hrm.pay_groups where id = $1", Ct, r.O.PayGroup)).Trim();
        Assert.Equal($"30000:30000:{currency},-20000:10000:{currency}", await r.LiabilityAsync(leaver, "leave_encashment"));
        Assert.Contains(",-120000:0:", await r.LiabilityAsync(leaver, "gratuity"), StringComparison.Ordinal);

        // Finance hears of the 20,000 only, and the month's own accrual leaves the rest as it is.
        var own = await r.RegularMonthAsync(m1);
        Assert.Equal(-20_000m, await _h.ScalarAsync<decimal>(
            "select sum((k->>'movement')::numeric) from hrm.outbox_messages o, jsonb_array_elements(o.payload->'byKind') k where o.event_type = 'hrm.liability.accrued' and o.aggregate_id = $1 and k->>'kind' = 'leave_encashment'", Ct, own));
        await r.AccrueAsync(own);
        Assert.Equal($"30000:30000:{currency},-20000:10000:{currency}", await r.LiabilityAsync(leaver, "leave_encashment"));
    }

    /// <summary>A TEST leave type of the company and, from the day, the one leave policy, which names only this type.</summary>
    private async Task<Guid> PayableLeaveAsync(SettlementRig r, object encashment, object? carryForward, DateOnly? from = null)
    {
        var code = SettlementRig.Code("TL");
        var type = await _h.PostAsync(r.Hr, "/api/hrm/leave-types", new
        {
            companyId = r.Company, code, nameI18n = new { en = "TEST annual", ur = "ٹیسٹ سالانہ" }, isPaid = true, counting = "working_days", unit = "day",
            requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        }, Ct);
        Assert.True(type.Status == HttpStatusCode.Created, type.Body);
        var start = from ?? r.Today.AddYears(-10);
        object rule = carryForward is null
            ? new { leaveType = code, entitlement = new { model = "manual" }, encashment }
            : new { leaveType = code, entitlement = new { model = "manual" }, encashment, carryForward };
        var (policy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "leave", new { types = new[] { rule } }, start, Ct);
        var set = await _h.ActivateSetAsync(r.Hr, r.Company, "leave", start, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        return type.Json.GetProperty("id").GetGuid();
    }

    private async Task LeaveEntryAsync(SettlementRig r, Guid employment, Guid type, decimal days, DateOnly date, DateOnly? expires = null, string kind = "opening")
    {
        var entry = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{employment}/leave-ledger", new { leaveTypeId = type, kind, quantity = days, entryDate = Iso(date), expiresOn = expires is { } e ? Iso(e) : null, reason = "TEST taken over" }, Ct);
        Assert.True(entry.Status == HttpStatusCode.Created, entry.Body);
    }

    /// <summary>The settlement's run calculated, the settlement sent and approved by a checker, the run approved and locked.</summary>
    private async Task SettledAsync(SettlementRig r, Guid settlement)
    {
        var run = await RunOfAsync(settlement);
        await r.CalculateRunAsync(run);
        var sent = await _h.PostAsync(r.Maker, $"{S}/{settlement}/submit", new { }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.DocumentType, settlement, r.Approver)).Status);
        var locked = await r.LockRunAsync(run);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
    }

    /// <summary>The year end of the leave year, confirmed by a second person.</summary>
    private async Task YearEndAsync(SettlementRig r, int year)
    {
        await using (var jobs = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await jobs.QueueAsync("hrm.leave_year_end", new { leave_year = year }, company: r.Company, ct: Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        }

        var run = await _h.ScalarAsync<Guid>("select id from hrm.leave_year_end_runs where company_id = $1 and status = 'preview'", Ct, r.Company);
        var held = await _h.PostAsync(r.Hr, $"/api/hrm/leave-year-end-runs/{run}/confirm", new { reason = "TEST year closed" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var approved = await _h.PostAsync(await _h.UserAsync(Ct, null, "hr_admin"), $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Checked" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    private static Task<decimal?> OwedAsync(SettlementRig r, Guid employment, DateOnly day) => r.InCustomerScopeAsync(async sp =>
        (await sp.GetServices<ILiabilityCalculator>().Single(c => c.Kind == "leave_encashment").CalculateAsync(employment, day, Ct)).Amount);

    [Fact]
    public async Task FR_XM_29_each_of_the_six_open_item_kinds_blocks_completion_and_each_of_the_three_resolutions_releases_it()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        var from = r.Today.AddYears(-5);
        var (notice, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "notice_period", new { bands = new[] { new { serviceMonthsFrom = 0, days = 7 } } }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Hr, r.Company, "notice_period", from, Ct, (notice, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]))).Status);
        var hrRole = await _h.ScalarAsync<Guid>("select id from iam.roles where code = 'hr_admin'", Ct);
        var template = await _h.PostAsync(r.Hr, "/api/hrm/checklist-setup/templates", new
        {
            companyId = r.Company, code = SettlementRig.Code("OFF"), kind = "offboarding", name = new { en = "Offboarding", ur = "آف بورڈنگ" }, appliesRule = new { conditions = Array.Empty<object>() }, seq = 1,
            items = new object[]
            {
                new { title = new { en = "Return the access card", ur = "رسائی کارڈ واپس کریں" }, ownerKind = "hr", ownerRoleId = hrRole, dueOffsetDays = 0, isClearance = true },
                new { title = new { en = "Hand over the files" }, ownerKind = "employee", dueOffsetDays = -1, isClearance = true },
            },
        }, Ct);
        Assert.True(template.Status == HttpStatusCode.Created, template.Body);
        await r.SettingAsync("hrm.sep.recorded_exit_needs_approval", false);

        // The leaver manages someone whose resignation waits for their decision (an approval task in their queue).
        var (leaver, leaverUser) = await r.HireAsync(r.Today.AddYears(-2), 900_000m, role: "line_manager"); // one day of it covers what is recovered: in the last week of a month the last day is one of the first of the next (review finding 6)
        var (_, reportUser) = await r.HireAsync(r.Today.AddYears(-1), 30_000m, manager: leaver);
        var (_, colleague) = await r.HireAsync(r.Today.AddYears(-3), 45_000m); // who takes the leaver's tasks
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(reportUser, "/api/hrm/separations", new { }, Ct)).Status);
        var exit = await _h.PostAsync(r.Hr, "/api/hrm/separations", new { employmentId = leaver, kind = "termination", lastWorkingDay = Iso(r.Today.AddDays(6)), note = "TEST leaver" }, Ct);
        Assert.True(exit.Status is HttpStatusCode.Accepted or HttpStatusCode.Created, exit.Body);
        var separation = exit.Json.GetProperty("id").GetGuid();
        var loan = await r.LoanAsync(leaver, 20_000m);
        var advance = await r.LoanAsync(leaver, 8_000m, "advance");
        await r.DraftClaimAsync(leaver);

        var id = await r.OpenAsync(separation);
        var asset = await _h.PostAsync(r.Maker, $"{S}/{id}/assets", new { title = "TEST phone", amount = 4_000m }, Ct);
        Assert.True(asset.Status == HttpStatusCode.Created, asset.Body);
        var d = await r.CalculateAsync(id);
        var sources = d.GetProperty("items").EnumerateArray().GroupBy(i => i.GetProperty("source").GetString()!).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(new Dictionary<string, int> { ["approval"] = 1, ["assets"] = 1, ["clearance"] = 2, ["expenses"] = 1, ["loans"] = 2 }, sources); // advances are loans of kind advance
        Assert.Equal("blocked", d.GetProperty("status").GetString());
        Assert.Contains("errors.hrm.settlement.items_open", d.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));

        // Ruling Q1: no gratuity rule is "rule not configured", never zero, and blocks completion with its message.
        var gratuity = SettlementRig.Line(d, "gratuity");
        Assert.Equal(("rule_missing", "errors.hrm.pay.gratuity.no_rule", 0m), (gratuity.GetProperty("status").GetString(), gratuity.GetProperty("reasonKey").GetString(), gratuity.GetProperty("amount").GetDecimal()));
        Assert.Contains("errors.hrm.settlement.lines_incomplete", d.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
        var refused = await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct);
        Assert.True(refused.Status == HttpStatusCode.Conflict && refused.Body.Contains("errors.hrm.settlement.items_open", StringComparison.Ordinal), refused.Body);

        // Not every way fits every item; a write-off needs a reason.
        Assert.Equal(HttpStatusCode.Conflict, (await r.ResolveAsync(id, SettlementRig.Item(d, "loans"), "reassigned", "TEST", r.Hr)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await r.ResolveAsync(id, SettlementRig.Item(d, "clearance"), "recovered")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await r.ResolveAsync(id, SettlementRig.Item(d, "assets"), "written_off")).Status);

        // Review S1.43 finding 8: a task is never handed to the leaver, nor to someone without a current employment in the company.
        var toLeaver = await r.ResolveAsync(id, SettlementRig.Item(d, "clearance", 0), "reassigned", "TEST hand over", leaverUser);
        Assert.True(toLeaver.Status == HttpStatusCode.BadRequest && toLeaver.Body.Contains("errors.hrm.settlement.handover_to_leaver", StringComparison.Ordinal), toLeaver.Body);
        var toStranger = await r.ResolveAsync(id, SettlementRig.Item(d, "clearance", 0), "reassigned", "TEST hand over", r.O.Approver);
        Assert.True(toStranger.Status == HttpStatusCode.BadRequest && toStranger.Body.Contains("errors.hrm.settlement.handover_not_colleague", StringComparison.Ordinal), toStranger.Body);

        // Reassigned: a clearance task to a named person, and the approval task handed over in the approval engine (it leaves the leaver's queue).
        Assert.Equal(HttpStatusCode.OK, (await r.ResolveAsync(id, SettlementRig.Item(d, "clearance", 0), "reassigned", "TEST hand over", colleague)).Status);
        Assert.Equal(colleague, await _h.ScalarAsync<Guid>("select owner_user_id from hrm.checklist_items where id = $1", Ct,
            Guid.Parse(d.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == SettlementRig.Item(d, "clearance", 0)).GetProperty("key").GetString()!)));
        var handed = await r.ResolveAsync(id, SettlementRig.Item(d, "approval"), "reassigned", "TEST leaving", colleague);
        Assert.True(handed.Status == HttpStatusCode.OK, handed.Body);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from wf.workflow_tasks where assignee_user_id = $1 and status = 'pending'", Ct, leaverUser));

        // Recovered: the loan and the asset become recovery lines. An unsubmitted claim is not paid by the settlement run, so "recovered" is refused for it (review S1.43
        // finding 3): it is finished at its source or written off with approval (below).
        var loanItem = d.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == loan.ToString()).GetProperty("id").GetGuid();
        var advanceItem = d.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == advance.ToString()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await r.ResolveAsync(id, loanItem, "recovered")).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.ResolveAsync(id, SettlementRig.Item(d, "assets"), "recovered")).Status);
        var claimRecovered = await r.ResolveAsync(id, SettlementRig.Item(d, "expenses"), "recovered", "TEST nothing to claim");
        Assert.True(claimRecovered.Status == HttpStatusCode.Conflict && claimRecovered.Body.Contains("errors.hrm.settlement.claim_not_in_run", StringComparison.Ordinal), claimRecovered.Body);

        // Written off with approval: the other clearance task, the advance and the draft claim. The asker never approves their own (FR-XM-32); a write-off waiting blocks completion.
        var writer = await _h.UserAsync(Ct, null, "payroll_manager");
        var w1 = await r.ResolveAsync(id, SettlementRig.Item(d, "clearance", 1), "written_off", "TEST files lost with the leaver", user: writer);
        Assert.True(w1.Status == HttpStatusCode.Accepted, w1.Body);
        var w2 = await r.ResolveAsync(id, advanceItem, "written_off", "TEST advance forgiven");
        Assert.True(w2.Status == HttpStatusCode.Accepted, w2.Body);
        Assert.Contains("errors.hrm.settlement.writeoff_waiting", (await r.DetailAsync(id)).GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
        Assert.NotEqual(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.WriteOffDocumentType, SettlementRig.Item(d, "clearance", 1), writer)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.WriteOffDocumentType, SettlementRig.Item(d, "clearance", 1), r.Approver)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.WriteOffDocumentType, advanceItem, r.Approver)).Status);
        var w3 = await r.ResolveAsync(id, SettlementRig.Item(d, "expenses"), "written_off", "TEST claim abandoned by the leaver");
        Assert.True(w3.Status == HttpStatusCode.Accepted, w3.Body);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.WriteOffDocumentType, SettlementRig.Item(d, "expenses"), r.Approver)).Status);
        Assert.Equal("written_off|0.0000", await _h.ScalarAsync<string>("select l.status || '|' || (select sum(amount) from hrm.loan_transactions t where t.loan_id = l.id) from hrm.loans l where l.id = $1", Ct, advance));

        // With a gratuity rule that grants none and the separation in effect, every line can complete; only the run is left to work the lines out.
        await r.GratuityPolicyAsync(grantsNone: true);
        var lastDay = r.Today.AddDays(6);
        var cutOff = await _h.ScalarAsync<DateOnly>("select cut_off_date from hrm.pay_periods where pay_group_id = $1 and start_date <= $2 and end_date >= $2", Ct, r.O.PayGroup, lastDay);
        // Past the period's cut-off the run may be calculated. Time only moves forward: once today is already past the cut-off (any day after the cut-off day of the month) the
        // distance is negative, and going back would put the clock before the roles' start dates (a 403), so the test would pass or fail by the calendar date (R-620).
        _h.Clock.Advance(TimeSpan.FromDays(Math.Max(cutOff.DayNumber, lastDay.DayNumber) - r.Today.DayNumber + 1)); // and past the last working day (R-3859)
        await _h.ExecAsync("update hrm.employments set separation_date = $1 where id = $2", Ct, lastDay, leaver); // as S1.25b's completion job leaves it
        var ready = await r.CalculateAsync(id);
        Assert.Equal("calculated", ready.GetProperty("status").GetString());
        Assert.Equal(["errors.hrm.settlement.run_not_calculated"], ready.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(20_000m, SettlementRig.Line(ready, "loan_recovery").GetProperty("amount").GetDecimal());
        Assert.Equal(4_000m, SettlementRig.Line(ready, "asset_recovery").GetProperty("amount").GetDecimal());
        Assert.Equal("waived", (await _h.ScalarAsync<string?>("select 'waived' where exists (select 1 from hrm.final_settlement_items where settlement_id = $1 and resolution = 'written_off' and status = 'resolved')", Ct, id)));
        await r.CalculateRunAsync(await RunOfAsync(id));
        var sent = await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        Assert.Equal("waived", await _h.ScalarAsync<string>("select clearance_status from hrm.final_settlements where id = $1", Ct, id));

        // Something new opens while the request waits (a claim drafted): the approval is refused until it is gone; the writer of a write-off is a subject too.
        var late = await r.DraftClaimAsync(leaver);
        var blocked = await r.DecideAsync(SettlementEvents.DocumentType, id, r.Approver);
        Assert.True(blocked.Status != HttpStatusCode.OK && blocked.Body.Contains("errors.hrm.settlement.items_open", StringComparison.Ordinal), blocked.Body);
        await _h.ExecAsync("update hrm.expense_claims set status = 'cancelled' where id = $1", Ct, late);
        Assert.NotEqual(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.DocumentType, id, writer)).Status);
        var approved = await r.DecideAsync(SettlementEvents.DocumentType, id, r.Approver);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("approved", await StatusAsync(id));
        await RefusedAsync("ck_final_settlements_approval_needs_clearance", "update hrm.final_settlements set clearance_status = 'pending' where id = $1", id);
    }

    /// <summary>
    /// G6 (lines B26 and B31, R-3288): a field task nobody else works on is an open item until somebody else has it; the provident fund that still holds money of the leaver is a reminder on the page and holds nothing up.
    /// </summary>
    [Fact]
    public async Task G6_FR_XM_29_FR_HRM_TFA_23_FR_HRM_PAY_26_an_open_field_task_holds_the_settlement_up_and_an_open_provident_fund_only_reminds()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        var (leaver, leaverUser) = await r.HireAsync(r.Today.AddYears(-2), 90_000m);
        var (colleague, _) = await r.HireAsync(r.Today.AddYears(-3), 45_000m);
        async Task<Guid> FieldTaskAsync(string status, params Guid[] people)
        {
            var task = (Guid)(await _h.RowAsync("hrm.tasks", r.Company, new Dictionary<string, object?> { ["status"] = status, ["closure_reason"] = status == "closed" ? "cancelled" : null }, Ct))["id"]!;
            foreach (var person in people)
            {
                await _h.RowAsync("hrm.task_assignees", r.Company, new Dictionary<string, object?> { ["task_id"] = task, ["employment_id"] = person, ["active"] = true }, Ct);
            }

            return task;
        }

        var alone = await FieldTaskAsync("in_progress", leaver);
        await FieldTaskAsync("in_progress", leaver, colleague); // somebody else works on it too
        await FieldTaskAsync("submitted", leaver);              // handed in: the reviewer has it
        await FieldTaskAsync("closed", leaver);
        var separation = await r.SeparationAsync(leaver, "resignation", r.Today.AddDays(-10), 0, r.Today.AddDays(5), completed: false);
        var id = await r.OpenAsync(separation);
        var d = await r.CalculateAsync(id);
        var item = d.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("source").GetString() == "field_tasks");
        Assert.Equal((alone.ToString(), "open"), (item.GetProperty("key").GetString(), item.GetProperty("status").GetString()));
        Assert.Contains("errors.hrm.settlement.items_open", d.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(HttpStatusCode.Conflict, (await r.ResolveAsync(id, item.GetProperty("id").GetGuid(), "reassigned", "TEST", r.Hr)).Status); // a field task is given away on its own page

        // Somebody else has the task: the item is gone at the next calculation.
        await _h.RowAsync("hrm.task_assignees", r.Company, new Dictionary<string, object?> { ["task_id"] = alone, ["employment_id"] = colleague, ["active"] = true }, Ct);
        d = await r.CalculateAsync(id);
        Assert.DoesNotContain(d.GetProperty("items").EnumerateArray(), i => i.GetProperty("source").GetString() == "field_tasks" && i.GetProperty("status").GetString() == "open");
        Assert.DoesNotContain("errors.hrm.settlement.items_open", d.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));

        // The fund: no word without an account or with an empty one; with a balance the page names the scheme, and nothing is held up.
        Assert.Equal(0, d.GetProperty("fundsNotPaidOut").GetArrayLength());
        var account = (Guid)(await _h.RowAsync("hrm.provident_fund_accounts", r.Company, new Dictionary<string, object?> { ["employment_id"] = leaver, ["scheme_code"] = "test_pf", ["status"] = "active", ["opened_on"] = r.Today.AddYears(-1), ["closed_on"] = null }, Ct))["id"]!;
        Assert.Equal(0, (await r.DetailAsync(id)).GetProperty("fundsNotPaidOut").GetArrayLength());
        await _h.ExecAsync("""
            insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by)
            select gen_random_uuid(), company_id, id, opened_on, 'employee_contribution', 1000, 'test', gen_random_uuid(), now(), created_by from hrm.provident_fund_accounts where id = $1
            """, Ct, account);
        d = await r.CalculateAsync(id);
        Assert.Equal("test_pf", d.GetProperty("fundsNotPaidOut").EnumerateArray().Single().GetString());
        Assert.DoesNotContain("errors.hrm.settlement.items_open", d.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
        Assert.NotEqual(Guid.Empty, leaverUser);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task FR_XM_32_GHR_06_nobody_works_on_their_own_settlement_amounts_need_the_salary_class_and_the_rights_are_checked(bool elsewhere)
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(grantsNone: true);
        var (e, user) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        var separation = await r.SeparationAsync(e, "retirement", r.LastMonth, 0, r.LastMonth.AddDays(9), completed: true);

        // Rights: an employee neither opens nor reads another's settlement; a payroll officer of their own leaving is refused (FR-XM-32).
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, S, new { separationId = separation }, Ct)).Status);
        var another = await _h.LinkAsync(e, r.Maker, elsewhere, Ct);
        var own = await _h.PostAsync(r.Maker, S, new { separationId = separation }, Ct);
        Assert.True(own.Status == HttpStatusCode.Forbidden && own.Body.Contains("errors.hrm.settlement.own_settlement", StringComparison.Ordinal), own.Body);
        await _h.UnlinkAsync(another, Ct);
        await _h.LinkAsync(e, user, elsewhere, Ct); // from here the leaver is the person, by whichever employment
        var id = await r.OpenAsync(separation);
        var (_, colleague) = await r.HireAsync(r.LastMonth.AddYears(-1), 30_000m);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(colleague, $"{S}/{id}", Ct)).Status); // an employee has no read of HR's settlements (review finding 7)
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, $"{S}/{id}/calculate", new { }, Ct)).Status);

        // GHR-06: a reader without the salary class sees the settlement but no amount and no step.
        var blind = await _h.UserAsync(Ct);
        await _h.AssignAsync(blind, await _h.RoleAsync(Ct, [SettlementPermissions.Read], [("*", "all")]), null, r.Today.AddDays(-1), null, Ct);
        var line = await _h.PostAsync(r.Maker, $"{S}/{id}/lines", new { kind = "other", componentId = r.Components["bonus"].Id, amount = 1_234m, note = "TEST" }, Ct);
        Assert.True(line.Status == HttpStatusCode.Created, line.Body);
        var seen = await r.DetailAsync(id, blind);

        // Review S1.43 finding 7 (FR-HRM-ONB-17): even with HR's read right, the leaver never reads their own settlement through HR's endpoints (their own page shows it once
        // approved, without HR's working); the employee role reads only through /api/hrm/me/settlement.
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, [SettlementPermissions.Read], [("*", "all")], [("*", "class:salary", "read_only")]), null, r.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, $"{S}/{id}", Ct)).Status);
        Assert.Equal(0, (await _h.GetAsync(user, $"{S}?employmentId={e}", Ct)).Json.GetProperty("total").GetInt32());
        var mine = await _h.GetAsync(user, "/api/hrm/me/settlement", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        Assert.Equal(JsonValueKind.Null, mine.Json.GetProperty("items")[0].GetProperty("netAmount").ValueKind); // a draft shows no amount to the leaver
        Assert.False(seen.GetProperty("amountsShown").GetBoolean());
        Assert.All(seen.GetProperty("lines").EnumerateArray(), l => Assert.Equal(JsonValueKind.Null, l.GetProperty("amount").ValueKind));
        Assert.Equal(1_234m, SettlementRig.Line(await r.DetailAsync(id), "other").GetProperty("amount").GetDecimal());
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.final_settlements' and entity_id = $1 and actor_user_id = $2", Ct, id, r.Maker) > 0);

        // A manual line's component must pay the right way and the policy names the components of the kinds it knows.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Maker, $"{S}/{id}/lines", new { kind = "asset_recovery", componentId = r.Components["bonus"].Id, amount = 1m, note = "TEST" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Maker, $"{S}/{id}/lines", new { kind = "asset_recovery", amount = 1m, note = "TEST" }, Ct)).Status);

        // FR-XM-32: a payroll manager who added a line is a subject of the approval and cannot decide it; another one can.
        var helper = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(helper, $"{S}/{id}/lines", new { kind = "bonus", amount = 100m, note = "TEST helper" }, Ct)).Status);
        await r.CalculateAsync(id);
        await r.CalculateRunAsync(await RunOfAsync(id));
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.DocumentType, id, helper)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.DocumentType, id, r.Approver)).Status);

        // The lock of the run needs every leaver's settlement approved: it is now, so the run may lock.
        Assert.Equal("approved", await StatusAsync(id));
    }

    [Fact]
    public async Task Q6_FR_XM_06_FR_HRM_LND_06_a_settlement_is_cancelled_and_redone_before_the_lock_a_run_never_calculated_is_cancelled_with_it_and_an_active_bond_must_be_in_it()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(grantsNone: true);
        var (e, _) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        var separation = await r.SeparationAsync(e, "retirement", r.LastMonth, 0, r.LastMonth.AddDays(9), completed: true);

        // Cancelled before the run was calculated: the run is cancelled with it and keeps its number (FR-XM-06); a redo makes a new run.
        var first = await r.OpenAsync(separation);
        var firstRun = await RunOfAsync(first);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Maker, $"{S}/{first}/cancel", new { }, Ct)).Status); // a reason is required
        var asset = await _h.PostAsync(r.Maker, $"{S}/{first}/assets", new { title = "TEST badge" }, Ct);
        Assert.True(asset.Status == HttpStatusCode.Created, asset.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Maker, $"{S}/{first}/cancel", new { reason = "TEST wrong date" }, Ct)).Status);
        Assert.Equal("cancelled", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, firstRun));
        Assert.False(string.IsNullOrEmpty(await _h.ScalarAsync<string>("select run_no from hrm.pay_runs where id = $1", Ct, firstRun)));

        // The redo takes over the open asset; calculated and then cancelled, the run stays (attendance is locked for it) and the next redo takes it over.
        var second = await r.OpenAsync(separation);
        Assert.NotEqual(firstRun, await RunOfAsync(second));
        Assert.Equal(1, (await r.DetailAsync(second)).GetProperty("items").EnumerateArray().Count(i => i.GetProperty("source").GetString() == "assets"));
        await r.CalculateAsync(second);
        var run = await RunOfAsync(second);
        await r.CalculateRunAsync(run);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Maker, $"{S}/{second}/cancel", new { reason = "TEST redo" }, Ct)).Status);
        Assert.Equal("calculated", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run));
        var third = await r.OpenAsync(separation);
        Assert.Equal(run, await RunOfAsync(third));
        await RefusedAsync("ck_final_settlements_lock", "update hrm.final_settlements set status = 'draft' where id = $1", second);

        // The run cannot lock while its leaver's settlement is not approved (FR-XM-29).
        var locked = await r.LockRunAsync(run);
        Assert.True(locked.Status == HttpStatusCode.Conflict && locked.Body.Contains("errors.hrm.settlement.run_settlement_not_approved", StringComparison.Ordinal), locked.Body);

        // LND-06 with FR-XM-29 (rule training_bonds_final_settlement_recovery): an active bond whose obligation runs past the last day must be in the settlement as
        // bond_recovery before it is sent for approval; a waived bond no longer stops it. TEST bond, written by SQL (bonds are the later bond part, R-404).
        var bond = Guid.CreateVersion7();
        await using (var c = await _h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(c, """
                insert into hrm.training_bonds (id, company_id, employment_id, bond_amount, currency_code, obligation_until, recovery_rule, status, created_at, created_by, updated_at, updated_by)
                select $1, company_id, employment_id, 50000, currency_code, last_working_day + 200, 'full', 'active', now(), created_by, now(), created_by from hrm.final_settlements where id = $2
                """, Ct, bond, third);
        }

        var withBond = await _h.PostAsync(r.Maker, $"{S}/{third}/submit", new { }, Ct); // review finding 20: the service names it first
        Assert.True(withBond.Status == HttpStatusCode.Conflict && withBond.Body.Contains("errors.hrm.settlement.bond_missing", StringComparison.Ordinal), withBond.Body);
        await RefusedAsync("ck_final_settlements_bond_recovery", "update hrm.final_settlements set status = 'submitted' where id = $1", third);
        await using (var c = await _h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(c, "update hrm.training_bonds set status = 'waived' where id = $1", Ct, bond);
            await AccessHarness.ExecAsync(c, "update hrm.final_settlements set status = 'submitted' where id = $1", Ct, third);
        }

        Assert.Equal("submitted", await StatusAsync(third));
    }

    [Fact]
    public async Task S143_review_FR_XM_05_FR_XM_29_the_run_pays_exactly_the_lines_a_sent_settlement_fixes_its_run_a_changed_loan_stops_the_lock_and_an_approved_one_is_undone_by_a_checker()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(grantsNone: true);
        var (e, _) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        var loan = await r.LoanAsync(e, 6_000m);
        var separation = await r.SeparationAsync(e, "retirement", r.LastMonth, 0, r.LastMonth.AddDays(9), completed: true);
        var id = await r.OpenAsync(separation);
        var run = await RunOfAsync(id);
        Assert.Equal(HttpStatusCode.OK, (await r.ResolveAsync(id, SettlementRig.Item(await r.DetailAsync(id), "loans"), "recovered")).Status);
        var asset = await _h.PostAsync(r.Maker, $"{S}/{id}/assets", new { title = "TEST tablet", amount = 1_000m }, Ct);
        Assert.True(asset.Status == HttpStatusCode.Created, asset.Body);
        Assert.Equal(HttpStatusCode.OK, (await r.ResolveAsync(id, asset.Json.GetProperty("id").GetGuid(), "recovered")).Status);
        var bonus = await _h.PostAsync(r.Maker, $"{S}/{id}/lines", new { kind = "bonus", amount = 10_000m, note = "TEST bonus" }, Ct);
        Assert.True(bonus.Status == HttpStatusCode.Created, bonus.Body);
        await r.CalculateAsync(id);
        await r.CalculateRunAsync(run);

        // Finding 2: a line removed after the run was calculated is still in the run's result, so the settlement is stale until the run is calculated again.
        var bonusLine = SettlementRig.Line(await r.DetailAsync(id), "bonus").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Maker, $"{S}/{id}/lines/{bonusLine}/remove", new { }, Ct)).Status);
        var stale = await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct);
        Assert.True(stale.Status == HttpStatusCode.Conflict && stale.Body.Contains("errors.hrm.settlement.run_stale", StringComparison.Ordinal), stale.Body);
        Assert.Equal(HttpStatusCode.Accepted, (await r.RecalculateRunAsync(run)).Status);
        var days = DateTime.DaysInMonth(r.LastMonth.Year, r.LastMonth.Month);
        var expected = decimal.Round(40_000m * 10m / days, 4, MidpointRounding.AwayFromZero) - 6_000m - 1_000m; // TEST ONLY: ten days' basic less the loan and the tablet
        Assert.Equal(expected, (await r.DetailAsync(id)).GetProperty("result").GetProperty("net").GetDecimal());

        // Finding 4: once sent, the leaver's result is fixed: the run is not calculated again for them.
        var sent = await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var frozen = await r.RecalculateRunAsync(run);
        Assert.True(frozen.Status == HttpStatusCode.Conflict && frozen.Body.Contains("errors.hrm.settlement.run_frozen", StringComparison.Ordinal), frozen.Body);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.DocumentType, id, r.Approver)).Status);

        // Finding 5: a repayment after the approval changes the loan; the lock is refused in words (no server error) and nothing is posted.
        await _h.ExecAsync("""
            insert into hrm.loan_transactions (id, company_id, loan_id, kind, amount, txn_date, source_type, created_at, created_by)
            values ($1, $2, $3, 'early_settlement', -1000, $4, 'test', now(), $5)
            """, Ct, Guid.CreateVersion7(), r.Company, loan, r.LastMonth.AddDays(5), r.Hr);
        var locked = await r.LockRunAsync(run);
        Assert.True(locked.Status == HttpStatusCode.Conflict && locked.Body.Contains("errors.hrm.settlement.loan_changed", StringComparison.Ordinal), locked.Body);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.loan_transactions where loan_id = $1 and kind = 'settlement_recovery'", Ct, loan));

        // Finding 10: the maker cannot undo the approval; a checker who did not work on it can (before the lock), holding the run row.
        var byMaker = await _h.PostAsync(r.Maker, $"{S}/{id}/cancel", new { reason = "TEST loan repaid" }, Ct);
        Assert.True(byMaker.Status == HttpStatusCode.Forbidden && byMaker.Body.Contains("errors.hrm.settlement.cancel_needs_checker", StringComparison.Ordinal), byMaker.Body);
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        var cancelled = await _h.PostAsync(checker, $"{S}/{id}/cancel", new { reason = "TEST loan repaid" }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);

        // Finding 9: the tablet recovered on the cancelled settlement is still owed: an open item until the redo, which carries it as open.
        var between = await r.InCustomerScopeAsync(sp => sp.GetRequiredService<ISeparationClearance>().OpenItemsAsync(e, Ct));
        Assert.Contains(between.Items, i => i.Source == "assets");
        var redo = await r.OpenAsync(separation);
        var carried = (await r.DetailAsync(redo)).GetProperty("items").EnumerateArray().Where(i => i.GetProperty("source").GetString() == "assets").ToList();
        Assert.Equal(("open", 1_000m), (Assert.Single(carried).GetProperty("status").GetString(), carried[0].GetProperty("amount").GetDecimal()));
    }

    [Fact]
    public async Task S175d_review_N3_FR_XM_29_FR_HRM_EXP_04_money_paid_out_after_a_write_off_was_asked_for_keeps_the_item_open_and_an_advance_given_up_takes_no_payout()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.SettingAsync("hrm.sep.recorded_exit_needs_approval", false);
        var (leaver, _) = await r.HireAsync(r.Today.AddYears(-2), 150_000m);
        var currency = await _h.ScalarAsync<string>("select g.currency_code::text from hrm.pay_groups g where g.id = $1", Ct, r.O.PayGroup);
        var trip = (Guid)(await _h.RowAsync("hrm.travel_requests", r.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = leaver, ["currency_code"] = currency, ["status"] = "approved", ["estimated_cost"] = 1_000m, ["advance_requested"] = 1_000m, ["advance_approved"] = 1_000m, ["approved_at"] = null,
        }, Ct))["id"]!;
        await _h.RowAsync("hrm.travel_advance_entries", r.Company, new Dictionary<string, object?> { ["request_id"] = trip, ["kind"] = "paid", ["amount"] = 900m, ["claim_id"] = null }, Ct);
        var exit = await _h.PostAsync(r.Hr, "/api/hrm/separations", new { employmentId = leaver, kind = "termination", lastWorkingDay = Iso(r.Today.AddDays(6)), note = "TEST leaver" }, Ct);
        Assert.True(exit.Status is HttpStatusCode.Accepted or HttpStatusCode.Created, exit.Body);
        var id = await r.OpenAsync(exit.Json.GetProperty("id").GetGuid());
        var item = SettlementRig.Item(await r.CalculateAsync(id), "travel_advances");
        Task<Answer> PayAsync(decimal amount) => _h.PostAsync(r.Hr, $"/api/hrm/travel-requests/{trip}/advance-entries", new { kind = "paid", amount, date = Iso(r.Today), reference = "BANK-1" }, Ct);
        Task<string> StateAsync() => _h.ScalarAsync<string>("select status || '|' || coalesce(resolution, '') from hrm.final_settlement_items where id = $1", Ct, item);

        // 900 is to be given up; 60 more are paid out while the approver still thinks. The approval covers the 900 it was asked for, and the 60 block the settlement.
        Assert.Equal(HttpStatusCode.Accepted, (await r.ResolveAsync(id, item, "written_off", "TEST advance forgiven")).Status);
        var paid = await PayAsync(60m);
        Assert.True(paid.Status == HttpStatusCode.OK, paid.Body);
        var decided = await r.DecideAsync(SettlementEvents.WriteOffDocumentType, item, r.Approver);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal(900m, await _h.ScalarAsync<decimal>("select amount from hrm.travel_advance_entries where request_id = $1 and kind = 'written_off'", Ct, trip));
        Assert.Equal("open|", await StateAsync());
        Assert.Contains("errors.hrm.settlement.items_open", (await r.DetailAsync(id)).GetProperty("problems").EnumerateArray().Select(p => p.GetString()));

        // An advance that was given up takes no more payout, so a decided item never becomes untrue. The rest is decided like the first.
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(10m)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await r.ResolveAsync(id, item, "written_off", "TEST the rest too")).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.WriteOffDocumentType, item, r.Approver)).Status);
        Assert.Equal("resolved|written_off", await StateAsync());
        Assert.Equal(0m, await _h.ScalarAsync<decimal>("select sum(case kind when 'paid' then amount else -amount end) from hrm.travel_advance_entries where request_id = $1", Ct, trip));
    }

    [Fact]
    public async Task S175d_review_M3_FR_XM_29_FR_HRM_EXP_04_an_open_travel_advance_is_written_off_at_its_amount_with_the_second_approval_and_closes_its_ledger()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.SettingAsync("hrm.sep.recorded_exit_needs_approval", false);
        await r.SettingAsync("hrm.settlement.writeoff_threshold", 1000);
        var (leaver, _) = await r.HireAsync(r.Today.AddYears(-2), 150_000m);
        var currency = await _h.ScalarAsync<string>("select g.currency_code::text from hrm.pay_groups g where g.id = $1", Ct, r.O.PayGroup);
        var trip = (Guid)(await _h.RowAsync("hrm.travel_requests", r.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = leaver, ["currency_code"] = currency, ["status"] = "approved", ["estimated_cost"] = 90_000m, ["advance_requested"] = 90_000m, ["advance_approved"] = 90_000m,
        }, Ct))["id"]!;
        await _h.RowAsync("hrm.travel_advance_entries", r.Company, new Dictionary<string, object?> { ["request_id"] = trip, ["kind"] = "paid", ["amount"] = 90_000m, ["claim_id"] = null }, Ct);
        var exit = await _h.PostAsync(r.Hr, "/api/hrm/separations", new { employmentId = leaver, kind = "termination", lastWorkingDay = Iso(r.Today.AddDays(6)), note = "TEST leaver" }, Ct);
        Assert.True(exit.Status is HttpStatusCode.Accepted or HttpStatusCode.Created, exit.Body);
        var id = await r.OpenAsync(exit.Json.GetProperty("id").GetGuid());
        var item = SettlementRig.Item(await r.CalculateAsync(id), "travel_advances");

        var second = await _h.UserAsync(Ct, null, "finance_approver");
        var asked = await r.ResolveAsync(id, item, "written_off", "TEST advance forgiven");
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal("90000|true", await _h.ScalarAsync<string>("""
            select trim_scale((context -> 'values' ->> 'amount')::numeric) || '|' || (context -> 'values' ->> 'above_threshold') from wf.workflow_instances where document_id = $1
            """, Ct, item));
        var open = "select coalesce(sum(case kind when 'paid' then amount else -amount end), 0) from hrm.travel_advance_entries where request_id = $1";

        // S1.93 (R-2841): the second approver sees the amount when it is their turn; whoever only watches requests, and the inbox, do not.
        var request = await _h.ScalarAsync<Guid>("select id from wf.workflow_instances where document_id = $1", Ct, item);
        var watcher = await _h.UserAsync(Ct);
        await _h.AssignAsync(watcher, await _h.RoleAsync(Ct, ["wf.workflow_instances.read"], [("*", "all")], [("*", "class:salary", "read_only")]), null, r.Today.AddDays(-1), null, Ct);
        var watched = await _h.GetAsync(watcher, $"/api/wf/instances/{request}", Ct);
        Assert.True(watched.Status == HttpStatusCode.OK, watched.Body);
        Assert.DoesNotContain("90000", Erp.IntegrationTests.Web.Answers.WithoutIds(watched.Body), StringComparison.Ordinal);
        Assert.Contains("above_threshold", watched.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.WriteOffDocumentType, item, r.Approver)).Status);
        var waiting = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, request);
        Assert.Contains("90000", (await _h.GetAsync(second, $"/api/wf/tasks/{waiting}", Ct)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain("90000", Erp.IntegrationTests.Web.Answers.WithoutIds((await _h.GetAsync(second, "/api/wf/inbox", Ct)).Body), StringComparison.Ordinal);
        Assert.Equal(90_000m, await _h.ScalarAsync<decimal>(open, Ct, trip)); // one approval is not enough above the limit
        var decided = await r.DecideAsync(SettlementEvents.WriteOffDocumentType, item, second);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal((0m, 1L), (await _h.ScalarAsync<decimal>(open, Ct, trip), await _h.ScalarAsync<long>("select count(*) from hrm.travel_advance_entries where request_id = $1 and kind = 'written_off' and amount = 90000", Ct, trip)));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.travel_advance.recorded' and aggregate_id = $1 and payload ->> 'kind' = 'written_off'", Ct, trip));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Hr, $"/api/hrm/travel-requests/{trip}/close", null, Ct)).Status);
    }
}
