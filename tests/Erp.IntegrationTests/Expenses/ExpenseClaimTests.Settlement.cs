using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Expenses;

/// <summary>
/// What takes money off a claim (slice S1.75d; FR-HRM-EXP-04, FR-HRM-EXP-08, FR-XM-29, FR-XM-32, R-2050 to R-2059), on the rig of the claim tests: the company card and the travel advance,
/// each through real approvals and the real payroll input.
/// </summary>
public sealed partial class ExpenseClaimTests
{
    private async Task ApproveAsync(Org o, Answer submitted)
    {
        var approved = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{await TaskOfAsync(submitted)}/approve", new { comment = "ok" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    private async Task<(Guid Claim, Guid Line)> ApprovedClaimAsync(Org o, Guid user, Guid category, decimal amount, DateOnly date, Guid? trip = null, decimal other = 0m)
    {
        object[] lines = other == 0m ? [Line(category, date, amount, o.Currency)] : [Line(category, date, amount, o.Currency), Line(category, date, other, o.Currency)];
        var claim = await _h.PostAsync(user, Claims, new { title = "Claim", reimburseVia = "payroll", lines, submit = true, travelRequestId = trip }, Ct);
        Assert.True(claim.Status == HttpStatusCode.Accepted, claim.Body);
        await ApproveAsync(o, claim);
        var id = claim.Json.GetProperty("id").GetGuid();
        return (id, await _h.ScalarAsync<Guid>("select id from hrm.expense_claim_lines where claim_id = $1 and amount = $2 limit 1", Ct, id, amount));
    }

    private async Task<Answer> StatementAsync(Guid user, Guid company, string currency, string paidBy, params object[] lines) =>
        await _h.PostAsync(user, "/api/hrm/card-statements", new { companyId = company, statementRef = Code("ST"), currencyCode = currency, paidBy, lines }, Ct);

    private Task<decimal> PendingAsync(Guid claim) =>
        _h.ScalarAsync<decimal>("select coalesce(sum(amount), 0) from hrm.pay_inputs where source_type = 'expense_claim' and source_id = $1 and status = 'pending'", Ct, claim);

    private Task<string> NumberAsync(Guid user) => _h.ScalarAsync<string>("select employee_no from hrm.employments where user_ref = $1", Ct, user);

    private Task<string> ClaimNoAsync(Guid claim) => _h.ScalarAsync<string>("select claim_no from hrm.expense_claims where id = $1", Ct, claim);

    private Task<long> LoggedAsync(Guid user, string resource) => CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = $2", user, resource);

    private Task<string> StatusAsync(Guid claim) => _h.ScalarAsync<string>("select status || '/' || payment_status from hrm.expense_claims where id = $1", Ct, claim);

    [Fact]
    public async Task FR_HRM_EXP_08_a_line_the_company_paid_on_its_card_is_not_reimbursed_and_one_the_employee_paid_is()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var category = await CategoryAsync(o, Code("CD"));
        var day = Today.AddDays(-4);
        var company = await ApprovedClaimAsync(o, user!.Value, category, 700m, day, other: 45m);
        var employee = await ApprovedClaimAsync(o, user.Value, category, 811m, day);
        var whole = await ApprovedClaimAsync(o, user.Value, category, 922m, day);
        Assert.Equal((745m, 811m, 922m), (await PendingAsync(company.Claim), await PendingAsync(employee.Claim), await PendingAsync(whole.Claim)));

        var byCompany = await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 700m, employeeNo = await NumberAsync(user.Value) }, new { date = Iso(day), amount = 922m, employeeNo = await NumberAsync(user.Value) });
        Assert.True(byCompany.Status == HttpStatusCode.Created, byCompany.Body);
        Assert.Equal((2, 0), (byCompany.Json.GetProperty("matched").GetInt32(), byCompany.Json.GetProperty("alreadyReimbursed").GetInt32()));
        var byEmployee = await StatementAsync(o.Hr, o.Company, o.Currency, "employee", new { date = Iso(day), amount = 811m });
        Assert.Equal(1, byEmployee.Json.GetProperty("matched").GetInt32());

        Assert.Equal((45m, 811m, 0m), (await PendingAsync(company.Claim), await PendingAsync(employee.Claim), await PendingAsync(whole.Claim)));
        Assert.Equal("approved/pending", await StatusAsync(company.Claim));
        Assert.Equal("reimbursed/none", await StatusAsync(whole.Claim)); // nothing left to pay: finished, so it blocks no clearance
        Assert.Equal(1622m, await _h.ScalarAsync<decimal>("select sum((payload ->> 'amount')::numeric) from hrm.outbox_messages where event_type = 'hrm.expense_claim.company_paid' and aggregate_id = any($1)", Ct, (object)new[] { company.Claim, whole.Claim }));

        // Undoing the match pays the line again, also of a claim that ended only because the company had paid all of it (review H2).
        async Task<Guid> CardAsync(Guid line) => await _h.ScalarAsync<Guid>("select id from hrm.card_statement_lines where claim_line_id = $1", Ct, line);
        var undone = await _h.PostAsync(o.Hr, $"/api/hrm/card-statement-lines/{await CardAsync(company.Line)}/unmatch", null, Ct);
        Assert.True(undone.Status == HttpStatusCode.OK, undone.Body);
        Assert.Equal(745m, await PendingAsync(company.Claim));
        var reopened = await _h.PostAsync(o.Hr, $"/api/hrm/card-statement-lines/{await CardAsync(whole.Line)}/unmatch", null, Ct);
        Assert.True(reopened.Status == HttpStatusCode.OK, reopened.Body);
        Assert.Equal((922m, "approved/pending"), (await PendingAsync(whole.Claim), await StatusAsync(whole.Claim)));
        Assert.Equal(0m, await _h.ScalarAsync<decimal>("select sum((payload ->> 'amount')::numeric) from hrm.outbox_messages where event_type = 'hrm.expense_claim.company_paid' and aggregate_id = any($1)", Ct, (object)new[] { company.Claim, whole.Claim }));

        // Once the money went to the employee it stays: they claim the line again.
        var again = await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 700m, reference = await ClaimNoAsync(company.Claim) });
        Assert.Equal(1, again.Json.GetProperty("matched").GetInt32());
        await _h.ExecAsync("update hrm.expense_claims set status = 'reimbursed', payment_status = 'paid' where id = $1", Ct, company.Claim);
        var late = await _h.PostAsync(o.Hr, $"/api/hrm/card-statement-lines/{await CardAsync(company.Line)}/unmatch", null, Ct);
        Assert.Equal((HttpStatusCode.Conflict, true), (late.Status, late.Body.Contains("errors.hrm.card.claim_finished", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task FR_HRM_EXP_08_a_match_before_the_approval_leaves_the_line_out_a_return_lets_it_go_and_a_line_already_taken_is_only_listed()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var category = await CategoryAsync(o, Code("CD"));
        var day = Today.AddDays(-4);
        var waiting = await ClaimAsync(user!.Value, [Line(category, day, 530m, o.Currency), Line(category, day, 20m, o.Currency)], submit: true);
        var claim = waiting.Json.GetProperty("id").GetGuid();
        Assert.Equal(1, (await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 530m, employeeNo = await NumberAsync(user.Value) })).Json.GetProperty("matched").GetInt32());
        await ApproveAsync(o, waiting);
        Assert.Equal(20m, await PendingAsync(claim));

        var sent = await ClaimAsync(user.Value, [Line(category, day, 640m, o.Currency)], submit: true);
        var statement = await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 640m, employeeNo = await NumberAsync(user.Value) });
        Assert.Equal(1, statement.Json.GetProperty("matched").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Approver, $"/api/wf/tasks/{await TaskOfAsync(sent)}/return", new { comment = "change it" }, Ct)).Status);
        Assert.Equal("unmatched", await _h.ScalarAsync<string>("select match_status from hrm.card_statement_lines where statement_id = $1", Ct, statement.Json.GetProperty("id").GetGuid()));
        Assert.False(await _h.ScalarAsync<bool>("select company_paid from hrm.expense_claim_lines where claim_id = $1", Ct, sent.Json.GetProperty("id").GetGuid()));

        // A calculated run has the input: the transaction is matched and listed, the money is not touched (R-2051).
        var taken = await ApprovedClaimAsync(o, user.Value, category, 750m, day);
        await _h.ExecAsync("update hrm.pay_inputs set status = 'consumed' where source_id = $1", Ct, taken.Claim);
        var late = await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 750m, employeeNo = await NumberAsync(user.Value) });
        Assert.Equal((1, 1), (late.Json.GetProperty("matched").GetInt32(), late.Json.GetProperty("alreadyReimbursed").GetInt32()));
        Assert.Equal((0m, false), (await _h.ScalarAsync<decimal>("select company_paid_total from hrm.expense_claims where id = $1", Ct, taken.Claim), await _h.ScalarAsync<bool>("select company_paid from hrm.expense_claim_lines where id = $1", Ct, taken.Line)));
    }

    [Fact]
    public async Task FR_HRM_EXP_08_FR_XM_32_another_company_is_out_of_reach_and_nobody_matches_their_own_claim_even_without_a_cardholder()
    {
        var o = await OrgAsync();
        var other = await _h.CompanyAsync(Ct);
        var (_, finance) = await HireAsync(o, role: "payroll_manager");
        await _h.AssignAsync(finance!.Value, await _h.RoleAsync(Ct, ["hrm.expense_claims.create", "hrm.expense_claims.read"], [("*", "all")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
        var limited = await _h.UserAsync(Ct);
        var role = await _h.RoleAsync(Ct, ["hrm.card_statements.manage", "hrm.card_statements.read", "hrm.card_statement_lines.read"], [("*", "all")], [("*", "class:salary", "editable")]);
        await _h.AssignAsync(limited, role, o.Company, _h.Today.AddDays(-1), null, Ct);
        var day = Today.AddDays(-4);

        Assert.Equal(HttpStatusCode.Created, (await StatementAsync(limited, o.Company, o.Currency, "company", new { date = Iso(day), amount = 1m })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await StatementAsync(limited, other, o.Currency, "company", new { date = Iso(day), amount = 1m })).Status);
        var foreign = (await StatementAsync(o.Hr, other, o.Currency, "company", new { date = Iso(day), amount = 1m })).Json.GetProperty("id").GetGuid();
        var foreignLine = await _h.ScalarAsync<Guid>("select id from hrm.card_statement_lines where statement_id = $1", Ct, foreign);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(limited, $"/api/hrm/card-statements/{foreign}/rematch", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(limited, $"/api/hrm/card-statement-lines/{foreignLine}/ignore", new { reason = "x" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await StatementAsync(o.Hr, o.Company, o.Currency, "", new { date = Iso(day), amount = 1m })).Status); // who pays is never assumed

        var category = await CategoryAsync(o, Code("CD"));
        var (_, ownLine) = await ApprovedClaimAsync(o, finance.Value, category, 333m, day);
        var statement = await StatementAsync(finance.Value, o.Company, o.Currency, "company", new { date = Iso(day), amount = 333m });
        Assert.True(statement.Status == HttpStatusCode.Created, statement.Body);
        Assert.Equal(0, statement.Json.GetProperty("matched").GetInt32());
        var line = await _h.ScalarAsync<Guid>("select id from hrm.card_statement_lines where statement_id = $1", Ct, statement.Json.GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(finance.Value, $"/api/hrm/card-statement-lines/{line}/match", new { claimLineId = ownLine }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Hr, $"/api/hrm/card-statement-lines/{line}/match", new { claimLineId = ownLine }, Ct)).Status); // somebody else may
    }

    [Fact]
    public async Task FR_HRM_EXP_08_a_statement_file_is_read_with_the_columns_the_person_chose_and_stores_nothing()
    {
        var o = await OrgAsync();
        var before = await CountAsync("select count(*) from hrm.card_statements");
        async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(params (string Name, string Value)[] fields)
        {
            using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(o.Hr));
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(Encoding.UTF8.GetBytes("Transaction Date,Amount,Description\n03/04/2026,\"1,250.50\",Hotel\n03/04/2026,\"12,50\",Taxi\n"));
            file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
            form.Add(file, "file", "card.csv");
            foreach (var (name, value) in fields)
            {
                form.Add(new StringContent(value), name);
            }

            using var response = await client.PostAsync(new Uri("/api/hrm/card-statements/read-file", UriKind.Relative), form, Ct);
            return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement);
        }

        var headers = await SendAsync();
        Assert.True(headers.Status == HttpStatusCode.OK, headers.Body.ToString());
        Assert.Equal("Transaction Date", headers.Body.GetProperty("columns").GetProperty("date").GetString());
        var read = await SendAsync(("dateColumn", "Transaction Date"), ("amountColumn", "Amount"), ("merchantColumn", "Description"), ("dateFormat", "dd/MM/yyyy"));
        Assert.True(read.Status == HttpStatusCode.OK, read.Body.ToString());
        var line = Assert.Single(read.Body.GetProperty("lines").EnumerateArray());
        Assert.Equal(("2026-04-03", "1250.50", "Hotel"), (line.GetProperty("date").GetString(), line.GetProperty("amount").GetString(), line.GetProperty("merchant").GetString()));
        Assert.Equal(3, Assert.Single(read.Body.GetProperty("problems").EnumerateArray()).GetProperty("rowNo").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(("dateColumn", "Transaction Date"), ("amountColumn", "Amount"))).Status);
        Assert.Equal(before, await CountAsync("select count(*) from hrm.card_statements"));
    }

    private async Task<Guid> TripAsync(Org o, Guid user, decimal? advance, decimal? allowed = null)
    {
        var made = await _h.PostAsync(user, "/api/hrm/travel-requests", new
        {
            purpose = "Client visit", startDate = Iso(Today.AddDays(-9)), endDate = Iso(Today.AddDays(-2)), estimatedCost = 2000m, advanceRequested = advance, submit = true,
            legs = new[] { new { fromPlace = "Lahore", toPlace = "Karachi", travelOn = Iso(Today.AddDays(-9)), mode = "air" } },
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Accepted, made.Body);
        Assert.Matches(@"^TR-\d{4}-\d{5}$", made.Json.GetProperty("requestNo").GetString()!);
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(user, $"/api/wf/tasks/{await TaskOfAsync(made)}/approve", new { comment = "mine" }, Ct)).Status); // FR-XM-32
        if (allowed is { } amount)
        {
            var decided = await _h.PostAsync(o.Approver, $"/api/hrm/travel-requests/{id}/advance-decision", new { amount }, Ct);
            Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        }

        await ApproveAsync(o, made);
        if (advance is not null)
        {
            Assert.Equal("finance", (await OpenStepAsync(made)).Step);
            var approver = await _h.UserAsync(Ct, null, "payroll_manager"); // who approves the advance is not who records its payout (R-3349)
            var finance = await _h.PostAsync(approver, $"/api/wf/tasks/{await TaskOfAsync(made)}/approve", new { comment = "ok" }, Ct);
            Assert.True(finance.Status == HttpStatusCode.OK, finance.Body);
        }

        Assert.Equal("approved", await _h.ScalarAsync<string>("select status from hrm.travel_requests where id = $1", Ct, id));
        return id;
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-EMP-13")]
    public async Task FR_XM_32_FR_HRM_EXP_02_FR_HRM_EXP_04_X4_a_claim_and_a_trip_a_colleague_enters_for_one_employment_are_never_decided_by_the_person_through_another()
    {
        var o = await OrgAsync();
        var (employment, _) = await HireAsync(o, withUser: false);
        var person = await _h.UserAsync(Ct, null, "hr_admin", "payroll_manager");
        await _h.LinkAsync(employment, person, elsewhere: true, Ct);
        var claim = await ClaimAsync(o.Hr, [Line(await CategoryAsync(o, Code("OWN")), Today, 100m, o.Currency)], submit: true, employment: employment);
        Assert.True(claim.Status == HttpStatusCode.Accepted, claim.Body);
        var trip = await _h.PostAsync(o.Hr, "/api/hrm/travel-requests", new
        {
            employmentId = employment, purpose = "Client visit", startDate = Iso(Today.AddDays(2)), endDate = Iso(Today.AddDays(4)), estimatedCost = 2000m, advanceRequested = 500m, submit = true,
            legs = new[] { new { fromPlace = "Lahore", toPlace = "Karachi", travelOn = Iso(Today.AddDays(2)), mode = "air" } },
        }, Ct);
        Assert.True(trip.Status == HttpStatusCode.Accepted, trip.Body);
        foreach (var asked in new[] { claim, trip })
        {
            await _h.NotTheirsToDecideAsync(person, asked.Json.GetProperty("instanceId").GetGuid(), Ct);
            await ApproveAsync(o, asked);
        }

        await _h.NotTheirsToDecideAsync(person, trip.Json.GetProperty("instanceId").GetGuid(), Ct); // nor the step of finance
    }

    private Task<Answer> EntryAsync(Guid user, Guid trip, string kind, decimal amount) =>
        _h.PostAsync(user, $"/api/hrm/travel-requests/{trip}/advance-entries", new { kind, amount, date = Iso(Today), reference = "BANK-1" }, Ct);

    private Task<decimal> OpenAsync(Guid trip) => _h.ScalarAsync<decimal>("select coalesce(sum(case kind when 'paid' then amount else -amount end), 0) from hrm.travel_advance_entries where request_id = $1", Ct, trip);

    [Fact]
    public async Task FR_HRM_EXP_04_FR_XM_29_an_advance_is_paid_used_by_the_trips_claim_returned_and_blocks_clearance_while_open()
    {
        var o = await OrgAsync();
        var (employment, user) = await HireAsync(o);
        var category = await CategoryAsync(o, Code("TV"));
        var trip = await TripAsync(o, user!.Value, 1500m, allowed: 1000m);
        Assert.Equal(HttpStatusCode.Conflict, (await EntryAsync(o.Finance, trip, "paid", 1000.01m)).Status); // what was allowed, not what was asked
        var paid = await EntryAsync(o.Finance, trip, "paid", 1000m);
        Assert.True(paid.Status == HttpStatusCode.OK, paid.Body);
        Assert.Equal(HttpStatusCode.Forbidden, (await EntryAsync(user.Value, trip, "returned", 1m)).Status);

        async Task<bool> BlocksAsync()
        {
            var answer = await _h.GetAsync(o.Hr, $"/api/hrm/employments/{employment}/clearance", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return answer.Body.Contains("travel_advances", StringComparison.Ordinal);
        }

        Assert.True(await BlocksAsync());
        var day = Today.AddDays(-5);
        var small = await ApprovedClaimAsync(o, user.Value, category, 700m, day, trip);
        Assert.Equal((0m, 300m, "reimbursed/none"), (await PendingAsync(small.Claim), await OpenAsync(trip), await StatusAsync(small.Claim)));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Finance, $"/api/hrm/travel-requests/{trip}/close", null, Ct)).Status);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.pay_inputs where employment_id = $1 and amount < 0", employment)); // nothing is ever deducted from salary

        var excess = await ApprovedClaimAsync(o, user.Value, category, 400m, day, trip);
        Assert.Equal((100m, 0m), (await PendingAsync(excess.Claim), await OpenAsync(trip)));
        Assert.False(await BlocksAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await EntryAsync(o.Finance, trip, "returned", 1m)).Status);
        var closed = await _h.PostAsync(o.Finance, $"/api/hrm/travel-requests/{trip}/close", null, Ct);
        Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await EntryAsync(o.Finance, trip, "paid", 1m)).Status);
        var after = await _h.PostAsync(user.Value, Claims, new { title = "Late", reimburseVia = "payroll", lines = new[] { Line(category, day, 5m, o.Currency) }, travelRequestId = trip }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, after.Status);
    }

    [Fact]
    public async Task FR_HRM_EXP_04_FR_XM_32_GHR_06_a_return_is_recorded_nobody_settles_their_own_trip_and_the_ledger_is_kept_by_the_database()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var trip = await TripAsync(o, user!.Value, 500m);
        Assert.Equal(HttpStatusCode.OK, (await EntryAsync(o.Finance, trip, "paid", 500m)).Status);
        Assert.Equal(HttpStatusCode.OK, (await EntryAsync(o.Finance, trip, "returned", 500m)).Status);
        Assert.Equal(0m, await OpenAsync(trip));

        var (_, own) = await HireAsync(o, role: "payroll_manager");
        await _h.AssignAsync(own!.Value, await _h.RoleAsync(Ct, ["hrm.travel_requests.create", "hrm.travel_requests.read"], [("*", "all")], []), null, _h.Today.AddDays(-1), null, Ct);
        var mine = await TripAsync(o, own.Value, 100m);
        var refused = await EntryAsync(own.Value, mine, "paid", 100m);
        Assert.Equal((HttpStatusCode.Forbidden, true), (refused.Status, refused.Body.Contains("errors.hrm.travel.own_request", StringComparison.Ordinal)));

        var plain = await TripAsync(o, user.Value, null); // no advance: the manager alone decides

        // A draft keeps its trip when a client that does not know trips saves it (an older app); the empty id takes it off.
        var category = await CategoryAsync(o, Code("TV"));
        var lines = new[] { Line(category, Today.AddDays(-5), 5m, o.Currency) };
        var draft = (await _h.PostAsync(user.Value, Claims, new { title = "Draft", reimburseVia = "payroll", lines, travelRequestId = plain }, Ct)).Json.GetProperty("id").GetGuid();
        Task<bool> LinkedAsync() => _h.ScalarAsync<bool>("select travel_request_id is not null from hrm.expense_claims where id = $1", Ct, draft);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(user.Value, $"{Claims}/{draft}", new { title = "Older app", reimburseVia = "payroll", lines }, Ct)).Status);
        Assert.True(await LinkedAsync());
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(user.Value, $"{Claims}/{draft}", new { title = "No trip", reimburseVia = "payroll", lines, travelRequestId = Guid.Empty }, Ct)).Status);
        Assert.False(await LinkedAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await EntryAsync(o.Finance, plain, "paid", 1m)).Status);
        var stranger = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(stranger, $"/api/hrm/travel-requests/{plain}/details", Ct)).Status);

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.travel_advance_entries set amount = 1 where request_id = $1", Ct, trip));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("insert into hrm.travel_advance_entries (id, company_id, request_id, kind, amount, entry_date, reference, created_at, created_by) select gen_random_uuid(), company_id, id, 'returned', 1, current_date, 'X', now(), created_by from hrm.travel_requests where id = $1", Ct, trip));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.travel_requests set advance_approved = 1 where id = $1", Ct, trip));
    }

    [Fact]
    public async Task FR_HRM_EXP_05_the_payment_batch_route_pays_the_same_as_payroll_after_the_company_card_and_the_advance()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var category = await CategoryAsync(o, Code("PB"));
        var trip = await TripAsync(o, user!.Value, 200m);
        Assert.Equal(HttpStatusCode.OK, (await EntryAsync(o.Finance, trip, "paid", 200m)).Status);
        var day = Today.AddDays(-5);
        var claim = await _h.PostAsync(user.Value, Claims, new
        {
            title = "Trip", reimburseVia = "payment_batch", submit = true, travelRequestId = trip, lines = new[] { Line(category, day, 600m, o.Currency), Line(category, day, 150m, o.Currency) },
        }, Ct);
        Assert.True(claim.Status == HttpStatusCode.Accepted, claim.Body);
        await ApproveAsync(o, claim);
        var id = claim.Json.GetProperty("id").GetGuid();
        Assert.Equal((0m, 200m), (await PendingAsync(id), await _h.ScalarAsync<decimal>("select advance_applied_total from hrm.expense_claims where id = $1", Ct, id)));
        Assert.Equal(1, (await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 150m, employeeNo = await NumberAsync(user.Value) })).Json.GetProperty("matched").GetInt32());

        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date <= $2 and end_date >= $2", Ct, o.PayGroup, Today);
        var payer = await _h.UserAsync(Ct, null, "payroll_manager");
        var listed = await _h.GetAsync(payer, $"/api/hrm/expense-payments/waiting?payGroupId={o.PayGroup}&payPeriodId={period}", Ct);
        Assert.True(listed.Status == HttpStatusCode.OK, listed.Body);
        Assert.Equal((750m, 400m), listed.Json.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("claimId").GetGuid() == id).Select(i => (i.GetProperty("approvedTotal").GetDecimal(), i.GetProperty("payable").GetDecimal())).Single());
        var made = await _h.PostAsync(payer, "/api/hrm/pay-runs", new { payGroupId = o.PayGroup, payPeriodId = period, kind = "expense_payment", claimIds = new[] { id } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Equal(400m, await PendingAsync(id)); // 750 approved, 150 paid by the company, 200 advanced

        // The run has the claim: undoing the match now would pay a line the run does not know.
        var card = await _h.ScalarAsync<Guid>("select c.id from hrm.card_statement_lines c join hrm.expense_claim_lines l on l.id = c.claim_line_id where l.claim_id = $1", Ct, id);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"/api/hrm/card-statement-lines/{card}/unmatch", null, Ct)).Status);
    }

    private async Task<(Guid Payer, Guid Period)> PayerAsync(Org o) => (await _h.UserAsync(Ct, null, "payroll_manager"),
        await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date <= $2 and end_date >= $2", Ct, o.PayGroup, Today));

    private async Task<Guid> BatchClaimAsync(Org o, Guid user, Guid category, DateOnly day, params decimal[] amounts)
    {
        var claim = await _h.PostAsync(user, Claims, new { title = "Batch", reimburseVia = "payment_batch", submit = true, lines = amounts.Select(a => Line(category, day, a, o.Currency)).ToArray() }, Ct);
        Assert.True(claim.Status == HttpStatusCode.Accepted, claim.Body);
        await ApproveAsync(o, claim);
        return claim.Json.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task S175d_review_H1_FR_HRM_EXP_05_a_payment_run_made_while_a_card_match_is_being_written_pays_what_is_left_after_it()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var day = Today.AddDays(-5);
        var claim = await BatchClaimAsync(o, user!.Value, await CategoryAsync(o, Code("PB")), day, 600m, 150m);
        var (payer, period) = await PayerAsync(o);

        // Another transaction (an import) has the claim and takes the 150 off; the run is asked for before it commits.
        Task<Answer> run;
        await using (var import = await _h.OwnerAsync(null, Ct))
        {
            await using var tx = await import.BeginTransactionAsync(Ct);
            await AccessHarness.ExecAsync(import, "update hrm.expense_claims set company_paid_total = 150 where id = $1", Ct, claim);
            await AccessHarness.ExecAsync(import, "update hrm.expense_claim_lines set company_paid = true where claim_id = $1 and amount = 150", Ct, claim);
            run = _h.PostAsync(payer, "/api/hrm/pay-runs", new { payGroupId = o.PayGroup, payPeriodId = period, kind = "expense_payment", claimIds = new[] { claim } }, Ct);
            while (await _h.ScalarAsync<long>("select count(*) from pg_locks l join pg_stat_activity a on a.pid = l.pid where not l.granted and a.datname = current_database()", Ct) == 0)
            {
                Assert.False(run.IsCompleted, run.IsCompleted ? (await run).Body : null); // the rendezvous: the run stands at the claim before the import commits
            }

            await tx.CommitAsync(Ct);
        }

        var made = await run;
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Equal(600m, await PendingAsync(claim)); // never the 750 the list showed when the run was asked for
    }

    [Fact]
    public async Task S175d_review_H2_FR_HRM_EXP_08_a_card_transaction_never_stops_the_cash_refund_of_somebody_else()
    {
        var o = await OrgAsync();
        var (_, holder) = await HireAsync(o);
        var (_, payer) = await HireAsync(o);
        var category = await CategoryAsync(o, Code("CD"));
        var day = Today.AddDays(-4);
        var cash = await ApprovedClaimAsync(o, payer!.Value, category, 500m, day);
        var (cardholder, other) = (await NumberAsync(holder!.Value), await NumberAsync(payer.Value));

        var unnamed = await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 500m });
        Assert.Equal((0, 1), (unnamed.Json.GetProperty("matched").GetInt32(), unnamed.Json.GetProperty("unmatched").GetInt32()));
        Assert.Equal(0, (await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 500m, employeeNo = cardholder })).Json.GetProperty("matched").GetInt32());
        Assert.Equal((500m, "approved/pending"), (await PendingAsync(cash.Claim), await StatusAsync(cash.Claim)));

        // The person who chooses sees whose claim it is; the number of nobody in the company is refused with its line.
        var line = await _h.ScalarAsync<Guid>("select id from hrm.card_statement_lines where statement_id = $1", Ct, unnamed.Json.GetProperty("id").GetGuid());
        var candidates = await _h.GetAsync(o.Hr, $"/api/hrm/card-statement-lines/{line}/candidates", Ct);
        Assert.Equal(other, Assert.Single(candidates.Json.GetProperty("items").EnumerateArray()).GetProperty("employeeNo").GetString());
        var wrong = await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 1m }, new { date = Iso(day), amount = 2m, employeeNo = "NOBODY-1" });
        Assert.Equal((HttpStatusCode.BadRequest, true), (wrong.Status, wrong.Body.Contains("errors.hrm.card.cardholder_unknown", StringComparison.Ordinal) && wrong.Body.Contains("lines[1]", StringComparison.Ordinal)));

        // Named, it is matched; the same purchase on an overlapping statement does not take the person's next equal claim.
        var named = await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 500m, employeeNo = other });
        Assert.Equal((1, "reimbursed/none"), (named.Json.GetProperty("matched").GetInt32(), await StatusAsync(cash.Claim)));
        var next = await ApprovedClaimAsync(o, payer.Value, category, 500m, day);
        Assert.Equal(0, (await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 500m, employeeNo = other })).Json.GetProperty("matched").GetInt32());
        Assert.Equal(500m, await PendingAsync(next.Claim));
    }

    [Fact]
    public async Task S175d_review_M1_FR_HRM_EXP_08_a_cancelled_run_takes_the_company_paid_line_off_before_the_next_run_pays_the_claim()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var day = Today.AddDays(-5);
        var claim = await BatchClaimAsync(o, user!.Value, await CategoryAsync(o, Code("PB")), day, 600m, 40m);
        var (payer, period) = await PayerAsync(o);
        object Body() => new { payGroupId = o.PayGroup, payPeriodId = period, kind = "expense_payment", claimIds = new[] { claim } };
        var first = await _h.PostAsync(payer, "/api/hrm/pay-runs", Body(), Ct);
        Assert.True(first.Status == HttpStatusCode.Created, first.Body);
        var statement = await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 600m, employeeNo = await NumberAsync(user.Value) });
        Assert.Equal((1, 1), (statement.Json.GetProperty("matched").GetInt32(), statement.Json.GetProperty("alreadyReimbursed").GetInt32())); // the run has the money

        var cancelled = await _h.PostAsync(payer, $"/api/hrm/pay-runs/{first.Json.GetProperty("id").GetGuid()}/cancel", new { reason = "made too early" }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.False(await _h.ScalarAsync<bool>("select already_reimbursed from hrm.card_statement_lines where statement_id = $1", Ct, statement.Json.GetProperty("id").GetGuid()));
        var second = await _h.PostAsync(payer, "/api/hrm/pay-runs", Body(), Ct);
        Assert.True(second.Status == HttpStatusCode.Created, second.Body);
        Assert.Equal(40m, await PendingAsync(claim));
    }

    [Fact]
    public async Task S175d_review_M1_FR_HRM_EXP_08_taking_the_employee_out_of_a_run_takes_the_company_paid_line_off_too()
    {
        var o = await OrgAsync();
        var category = await CategoryAsync(o, Code("PB"));
        var day = Today.AddDays(-5);
        var (payer, period) = await PayerAsync(o);
        var (employment, user) = await HireAsync(o);
        var claim = await BatchClaimAsync(o, user!.Value, category, day, 600m, 40m);
        var made = await _h.PostAsync(payer, "/api/hrm/pay-runs", new { payGroupId = o.PayGroup, payPeriodId = period, kind = "expense_payment", claimIds = new[] { claim } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var run = made.Json.GetProperty("id").GetGuid();
        var statement = await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 600m, employeeNo = await NumberAsync(user.Value) });
        Assert.Equal((1, 1), (statement.Json.GetProperty("matched").GetInt32(), statement.Json.GetProperty("alreadyReimbursed").GetInt32())); // the run has the money
        await using (var jobs = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(payer, $"/api/hrm/pay-runs/{run}/calculate", new { acceptOpenItems = true }, Ct)).Status);
            await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        }

        var excluded = await _h.PostAsync(payer, $"/api/hrm/pay-runs/{run}/flags/resolve", new { action = "exclude", employmentIds = new[] { employment }, reason = "Not this month" }, Ct);
        Assert.True(excluded.Status == HttpStatusCode.OK, excluded.Body);
        Assert.False(await _h.ScalarAsync<bool>("select already_reimbursed from hrm.card_statement_lines where statement_id = $1", Ct, statement.Json.GetProperty("id").GetGuid()));
        Assert.Equal(("approved/pending", 600m), (await StatusAsync(claim), await _h.ScalarAsync<decimal>("select company_paid_total from hrm.expense_claims where id = $1", Ct, claim)));
        var again = await _h.PostAsync(payer, "/api/hrm/pay-runs", new { payGroupId = o.PayGroup, payPeriodId = period, kind = "expense_payment", claimIds = new[] { claim } }, Ct);
        Assert.True(again.Status == HttpStatusCode.Created, again.Body);
        Assert.Equal(40m, await PendingAsync(claim));
    }

    /// <summary>Another session holds what the decision on a claim and the card matching take first; the calls stand there with nothing else in hand, then go on.</summary>
    private async Task<T> BehindAsync<T>(Guid company, int calls, Func<Task<T>> start, Func<Npgsql.NpgsqlConnection, Task>? meanwhile = null)
    {
        Task<T> running;
        await using (var holder = await _h.OwnerAsync(null, Ct))
        {
            await using var tx = await holder.BeginTransactionAsync(Ct);
            await AccessHarness.ExecAsync(holder, "select pg_advisory_xact_lock(hashtextextended('hrm.expense_settlement:' || $1::uuid::text, 0))", Ct, company);
            running = start();
            while (await _h.ScalarAsync<long>("select count(*) from pg_locks l join pg_stat_activity a on a.pid = l.pid where not l.granted and l.locktype = 'advisory' and a.datname = current_database()", Ct) < calls)
            {
                Assert.False(running.IsCompleted); // the rendezvous: every call waits before the holder goes on
            }

            if (meanwhile is not null)
            {
                await meanwhile(holder);
            }

            await tx.CommitAsync(Ct);
        }

        return await running;
    }

    [Fact]
    public async Task S175d_review_N1_FR_HRM_EXP_08_a_decision_on_a_claim_and_an_import_that_names_it_wait_for_each_other_with_nothing_in_hand()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var day = Today.AddDays(-5);
        var submitted = await _h.PostAsync(user!.Value, Claims, new { title = "Card", reimburseVia = "payment_batch", submit = true, lines = new[] { Line(await CategoryAsync(o, Code("PB")), day, 600m, o.Currency) } }, Ct);
        Assert.True(submitted.Status == HttpStatusCode.Accepted, submitted.Body);
        var claim = submitted.Json.GetProperty("id").GetGuid();

        // Neither the claim nor the change log is taken yet by the one that waits, so the other can finish: this is what ended in a deadlock.
        async Task FreeAsync(Npgsql.NpgsqlConnection other)
        {
            await AccessHarness.ExecAsync(other, "select 1 from hrm.expense_claims where id = $1 for update nowait", Ct, claim);
            Assert.True(await AccessHarness.ScalarAsync<bool>(other, "select pg_try_advisory_xact_lock(hashtext('aud.change_log.chain'))", Ct));
        }

        await BehindAsync(o.Company, 1, async () => { await ApproveAsync(o, submitted); return true; }, FreeAsync);
        Assert.Equal("approved/pending", await StatusAsync(claim));
        var number = await NumberAsync(user.Value);
        var imported = await BehindAsync(o.Company, 1, () => StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 600m, employeeNo = number }), FreeAsync);
        Assert.True(imported.Status == HttpStatusCode.Created, imported.Body);
        Assert.Equal(1, imported.Json.GetProperty("matched").GetInt32());
        Assert.Equal("reimbursed/none", await StatusAsync(claim)); // the company paid all of it
    }

    [Fact]
    public async Task S175d_review_N2_N4_FR_HRM_EXP_08_an_earlier_copy_without_a_cardholder_leaves_the_choice_to_a_person_and_a_match_undone_twice_is_a_plain_conflict()
    {
        var o = await OrgAsync();
        var category = await CategoryAsync(o, Code("PB"));
        var (_, user) = await HireAsync(o);
        var day = Today.AddDays(-5);
        var first = await BatchClaimAsync(o, user!.Value, category, day, 260m);
        var number = await NumberAsync(user.Value);

        // The first statement names nobody; a person matches its transaction to the first claim. The second claim is another purchase of the same amount on the same day, paid in cash.
        var plain = await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 260m });
        Assert.Equal(0, plain.Json.GetProperty("matched").GetInt32());
        var card = await _h.ScalarAsync<Guid>("select id from hrm.card_statement_lines where statement_id = $1", Ct, plain.Json.GetProperty("id").GetGuid());
        var line = await _h.ScalarAsync<Guid>("select id from hrm.expense_claim_lines where claim_id = $1", Ct, first);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Hr, $"/api/hrm/card-statement-lines/{card}/match", new { claimLineId = line }, Ct)).Status);
        var second = await BatchClaimAsync(o, user.Value, category, day, 260m);

        // A later statement lists the same purchase again, now with the cardholder: it must not take the second claim by itself (N2).
        var later = await StatementAsync(o.Hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 260m, employeeNo = number });
        Assert.Equal(0, later.Json.GetProperty("matched").GetInt32());
        Assert.Equal("approved/pending", await StatusAsync(second));

        // Two people undo the same match at once: one does, the other is told it is not matched any more (N4), and the claim pays again once.
        var answers = await BehindAsync(o.Company, 2, () => Task.WhenAll(Enumerable.Range(0, 2).Select(_ => _h.PostAsync(o.Hr, $"/api/hrm/card-statement-lines/{card}/unmatch", null, Ct))));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(a => a.Status).Order());
        Assert.Contains("errors.hrm.card.not_matched", answers.Single(a => a.Status == HttpStatusCode.Conflict).Body, StringComparison.Ordinal);
        Assert.Equal(("approved/pending", 0m), (await StatusAsync(first), await _h.ScalarAsync<decimal>("select company_paid_total from hrm.expense_claims where id = $1", Ct, first)));
    }

    [Fact]
    public async Task S175d_review_M2_M4_GHR_02_GHR_06_the_itinerary_is_not_for_every_reader_and_amounts_shown_are_in_the_access_log()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var trip = await TripAsync(o, user!.Value, 300m);
        Task<Answer> DetailsAsync(Guid who) => _h.GetAsync(who, $"/api/hrm/travel-requests/{trip}/details", Ct);
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        foreach (var reader in new[] { auditor, o.Finance })
        {
            var seen = await DetailsAsync(reader);
            Assert.True(seen.Status == HttpStatusCode.OK, seen.Body);
            Assert.Equal((true, 0, false), (seen.Json.GetProperty("legsHidden").GetBoolean(), seen.Json.GetProperty("legs").GetArrayLength(), seen.Body.Contains("Karachi", StringComparison.Ordinal)));
        }

        Assert.Equal(1, (await DetailsAsync(o.Approver)).Json.GetProperty("legs").GetArrayLength()); // HR (R-2131)
        var own = await DetailsAsync(user.Value);
        Assert.Equal((false, 1), (own.Json.GetProperty("legsHidden").GetBoolean(), own.Json.GetProperty("legs").GetArrayLength()));

        var hr = o.Hr;
        var before = await LoggedAsync(hr, "hrm.travel_requests");
        Assert.Equal(300m, (await DetailsAsync(hr)).Json.GetProperty("advanceRequested").GetDecimal());
        Assert.Equal(before + 1, await LoggedAsync(hr, "hrm.travel_requests"));

        var day = Today.AddDays(-4);
        await ApprovedClaimAsync(o, user.Value, await CategoryAsync(o, Code("CD")), 77m, day);
        var statement = (await StatementAsync(hr, o.Company, o.Currency, "company", new { date = Iso(day), amount = 77m })).Json.GetProperty("id").GetGuid();
        var (lines, choices) = (await LoggedAsync(hr, "hrm.card_statement_lines"), await LoggedAsync(hr, "hrm.expense_claim_lines"));
        var line = (await _h.GetAsync(hr, $"/api/hrm/card-statements/{statement}/lines", Ct)).Json.GetProperty("items")[0].GetProperty("id").GetGuid();
        Assert.Equal(1, (await _h.GetAsync(hr, $"/api/hrm/card-statement-lines/{line}/candidates", Ct)).Json.GetProperty("items").GetArrayLength());
        Assert.Equal((lines + 1, choices + 1), (await LoggedAsync(hr, "hrm.card_statement_lines"), await LoggedAsync(hr, "hrm.expense_claim_lines")));
    }

    [Fact]
    public async Task S175d_review_L1_L5_FR_HRM_EXP_04_the_approver_sees_other_open_advances_and_a_payout_is_never_dated_before_the_approval()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var trip = await TripAsync(o, user!.Value, 1000m);
        var early = await _h.PostAsync(o.Finance, $"/api/hrm/travel-requests/{trip}/advance-entries", new { kind = "paid", amount = 1000m, date = Iso(Today.AddDays(-1)), reference = "BANK-1" }, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, true), (early.Status, early.Body.Contains("errors.hrm.travel.date_before_approval", StringComparison.Ordinal)));
        Assert.Equal(HttpStatusCode.OK, (await EntryAsync(o.Finance, trip, "paid", 1000m)).Status);

        var claim = await ClaimAsync(user.Value, [Line(await CategoryAsync(o, Code("TV")), Today.AddDays(-5), 1000m, o.Currency)], submit: true); // names no trip
        var url = $"{Claims}/{claim.Json.GetProperty("id").GetGuid()}/detail";
        var seen = Assert.Single((await _h.GetAsync(o.Approver, url, Ct)).Json.GetProperty("openAdvances").EnumerateArray());
        Assert.Equal((trip, 1000m), (seen.GetProperty("requestId").GetGuid(), seen.GetProperty("open").GetDecimal()));
        Assert.Equal(0, (await _h.GetAsync(user.Value, url, Ct)).Json.GetProperty("openAdvances").GetArrayLength());
    }
}
