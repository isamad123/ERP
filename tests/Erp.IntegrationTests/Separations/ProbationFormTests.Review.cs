#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Separations;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Policies;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Privacy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Separations;

/// <summary>The findings of the review of G30 (<c>docs/reviews/G30-review.md</c>, R-3701 to R-3708), each on the real API with the shipped roles.</summary>
public sealed partial class ProbationFormTests
{
    /// <summary>As <see cref="RigAsync"/>, with a probation policy that names no form.</summary>
    private async Task<Rig> PlainRigAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await _h.ProbationAsync(o.Approver, o.Company, Ct);
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (employment, person) = await o.HireAsync("employee", managerEmployment);
        return new Rig(o, o.Approver, await _h.UserAsync(Ct, null, "hr_admin"), manager, managerEmployment, person, employment, await RecordAsync(employment), string.Empty);
    }

    private async Task<JsonElement> RowAsync(Rig r, Guid user) =>
        (await _h.GetAsync(user, "/api/hrm/probations?pageSize=200", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == r.Record).Clone();

    private Task<string> StateAsync(Rig r) => _h.ScalarAsync<string>("select status from hrm.probation_records where id = $1", Ct, r.Record);

    private Task<Guid> InstanceAsync(Rig r) => _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.probation_records where id = $1", Ct, r.Record);

    private Task<string> RequestAsync(Guid instance) => _h.ScalarAsync<string>("select status from wf.workflow_instances where id = $1", Ct, instance);

    private Task<bool> ClearedAsync(Rig r) => _h.ScalarAsync<bool>(
        "select proposed_outcome is null and proposed_extension_to is null and proposal_comments is null and proposed_by is null and proposed_at is null and workflow_instance_id is null from hrm.probation_records where id = $1", Ct, r.Record);

    private Task<DateOnly> EndAsync(Rig r) => _h.ScalarAsync<DateOnly>("select end_date from hrm.probation_records where id = $1", Ct, r.Record);

    /// <summary>The three direct ways and the confirmation entered as a job change, by HR; the answers of each.</summary>
    private async Task<List<string>> DirectWaysAsync(Rig r)
    {
        var version = await _h.ScalarAsync<long>("select row_version from hrm.probation_records where id = $1", Ct, r.Record);
        var employment = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, r.Employment);
        var direct = $"/api/hrm/employments/{r.Employment}/probation";
        var answers = new List<string>();
        foreach (var (path, body) in new (string, object)[]
        {
            (direct + "/extend", new { extendedTo = Iso(r.Org.Today.AddYears(1)), rowVersion = version }), (direct + "/not-confirm", new { rowVersion = version }), (direct + "/confirm", new { rowVersion = employment }),
            ($"/api/hrm/employments/{r.Employment}/events", new { kind = "confirmation", reasonCode = "probation_completed", effectiveDate = Iso(r.Org.Today), rowVersion = employment }),
        })
        {
            var got = await _h.PostAsync(r.Hr, path, body, Ct);
            answers.Add($"{(int)got.Status} {got.Body}");
        }

        return answers;
    }

    [Fact]
    public async Task G30_R_3701_FR_HRM_ONB_12_a_probation_extended_by_a_review_and_then_directly_can_be_reviewed_again()
    {
        var r = await PlainRigAsync();
        var end = await EndAsync(r);
        await ProposeAsync(r, "extend", "more time", end.AddMonths(1));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "approve")).Status);
        Assert.True(await ClearedAsync(r));

        async Task ExtendDirectlyAsync(DateOnly to)
        {
            var version = await _h.ScalarAsync<long>("select row_version from hrm.probation_records where id = $1", Ct, r.Record);
            var extended = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Employment}/probation/extend", new { extendedTo = Iso(to), rowVersion = version }, Ct);
            Assert.True(extended.Status == HttpStatusCode.OK, extended.Body);
        }

        await ExtendDirectlyAsync(end.AddMonths(2));
        Assert.False((await RowAsync(r, r.Hr)).GetProperty("waiting").GetBoolean());

        // A record extended before the repair still holds its finished proposal: it waits for nobody either.
        await _h.ExecAsync("""
            update hrm.probation_records set proposed_outcome = 'extend', proposed_extension_to = $2, proposed_at = now(), proposed_by = $3, workflow_instance_id =
              (select id from wf.workflow_instances where document_id = $1 order by created_at desc limit 1) where id = $1
            """, Ct, r.Record, end.AddMonths(1), r.Manager);
        Assert.False((await RowAsync(r, r.Hr)).GetProperty("waiting").GetBoolean());
        Assert.DoesNotContain(r.Record.ToString(), (await _h.GetAsync(r.Hr, "/api/hrm/probations?waiting=true&pageSize=200", Ct)).Body, StringComparison.Ordinal);
        await ExtendDirectlyAsync(end.AddMonths(3));
        await ProposeAsync(r);
        Assert.Contains(r.Record.ToString(), (await _h.GetAsync(r.Hr, "/api/hrm/probations?waiting=true&pageSize=200", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "approve")).Status);
        Assert.Equal("confirmed", await StateAsync(r));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task G30_R_3702_FR_HRM_ONB_12_nothing_is_decided_directly_while_a_proposal_is_open(bool withForm)
    {
        var r = withForm ? await RigAsync() : await PlainRigAsync();
        if (withForm)
        {
            await ProposedAsync(r);
        }
        else
        {
            await ProposeAsync(r);
        }

        Assert.All(await DirectWaysAsync(r), a => Assert.Contains(Prefix + "proposal_open", a, StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "return")).Status);
        Assert.All(await DirectWaysAsync(r), a => Assert.Contains(Prefix + "proposal_open", a, StringComparison.Ordinal));
        Assert.Equal("in_progress", await StateAsync(r));

        // The proposal gone, the direct ways are what they were: open without a form, shut with one.
        await ProposeAsync(r);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "reject")).Status);
        if (withForm)
        {
            Assert.All(await DirectWaysAsync(r), a => Assert.Contains(Prefix + "review_form_decides", a, StringComparison.Ordinal));
        }
        else
        {
            Assert.StartsWith("200 ", (await DirectWaysAsync(r))[0], StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("withdraw")]
    [InlineData("cancel")]
    public async Task G30_R_3702_FR_HRM_ONB_12_a_request_whose_probation_moved_on_without_it_can_be_ended_and_never_approved(string how)
    {
        var r = await RigAsync();
        var response = await ProposedAsync(r);
        var instance = await InstanceAsync(r);

        // What a confirmation that was already on its way, or a direct decision before the repair, leaves behind.
        await _h.ExecAsync("update hrm.probation_records set status = 'confirmed', decision_date = $2 where id = $1", Ct, r.Record, r.Org.Today);
        var approved = await DecideAsync(r, r.Hr, "approve");
        Assert.True(approved.Status == HttpStatusCode.BadRequest && approved.Body.Contains(Prefix + "probation_not_waiting", StringComparison.Ordinal), approved.Body);

        var ended = how switch
        {
            "reject" => await DecideAsync(r, r.Hr, "reject"),
            "withdraw" => await _h.PostAsync(r.Manager, $"/api/wf/instances/{instance}/withdraw", new { reason = "over" }, Ct),
            _ => await _h.PostAsync(await _h.UserAsync(Ct, null, "tenant_admin"), $"/api/wf/instances/{instance}/cancel", new { reason = "over" }, Ct),
        };
        Assert.True(ended.Status == HttpStatusCode.OK, ended.Body);
        Assert.Contains(await RequestAsync(instance), new[] { "rejected", "cancelled", "withdrawn" });
        Assert.True(await ClearedAsync(r));
        Assert.Equal(("confirmed", "draft"), (await StateAsync(r), await StatusAsync(response)));
    }

    [Fact]
    public async Task G30_R_3703_FR_XM_32_the_managers_part_is_written_and_signed_by_one_person_and_HR_begins_a_form_of_its_own_instead()
    {
        var r = await RigAsync();
        var response = await StartAsync(r.Manager, r.Address);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Manager, response, Filled)).Status);
        var read = await FormVersionAsync(r);

        // HR opens the manager's draft: HR's own questions only.
        var hr = await DetailAsync(r.Hr, response);
        Assert.Equal((false, true), (hr.GetProperty("canEdit").GetBoolean(), hr.GetProperty("mayBeginAnew").GetBoolean()));
        Assert.Equal(["papers", "hr_mark", "hr_note"], hr.GetProperty("hrQuestions").EnumerateArray().Select(e => e.GetString()!));
        Assert.Contains(ManagerWord, hr.GetRawText(), StringComparison.Ordinal);
        var changed = await SaveAsync(r.Hr, response, new { quality = new { rating = 1 }, team = new { rating = 1 }, note = "another word" });
        Assert.True(changed.Status == HttpStatusCode.BadRequest && changed.Body.Contains("errors.hrm.form.answer_unknown_block", StringComparison.Ordinal), changed.Body);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Hr, response, new { papers = true })).Status);
        var stored = await _h.ScalarAsync<string>("select answers::text from hrm.form_responses where id = $1", Ct, response);
        Assert.True(stored.Contains(ManagerWord, StringComparison.Ordinal) && stored.Contains("papers", StringComparison.Ordinal), stored);
        Assert.Equal(3.5m, await _h.ScalarAsync<decimal>("select score from hrm.form_responses where id = $1", Ct, response));

        // Nobody signs for the manager, and the manager signs the version they read.
        var forManager = await _h.PostAsync(r.Hr, r.Proposal, new { outcome = "confirm", formRowVersion = await FormVersionAsync(r) }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, Prefix + "review_form_other"), (forManager.Status, forManager.Text("title")));
        var blind = await _h.PostAsync(r.Manager, r.Proposal, new { outcome = "confirm" }, Ct);
        Assert.True(blind.Status == HttpStatusCode.BadRequest && blind.Body.Contains("formRowVersion", StringComparison.Ordinal), blind.Body);
        var old = await _h.PostAsync(r.Manager, r.Proposal, new { outcome = "confirm", formRowVersion = read }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, Prefix + "review_form_changed"), (old.Status, old.Text("title")));
        Assert.Equal("draft", await StatusAsync(response));
        Assert.Equal((true, false), ((await RowAsync(r, r.Manager)).GetProperty("reviewForm").GetProperty("mine").GetBoolean(), (await RowAsync(r, r.Hr)).GetProperty("reviewForm").GetProperty("mine").GetBoolean()));

        // HR takes the review over openly: a new form, and the manager's draft goes. A second person of HR does not write in it either.
        var hrs = await StartAsync(r.Hr, r.Address + "?anew=true");
        Assert.NotEqual(response, hrs);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.form_responses where id = $1", Ct, response));
        Assert.Equal(hrs, (await _h.PostAsync(r.Hr, r.Address + "?anew=true", null, Ct)).Json.GetProperty("responseId").GetGuid()); // one's own is never begun anew
        Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync(r.SecondHr, hrs, new { quality = new { rating = 1 } })).Status);
        Assert.Equal((HttpStatusCode.Conflict, Prefix + "review_form_other"), await ErrorAsync(r.Manager, r.Address + "?anew=true"));
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Hr, hrs, new { quality = new { rating = 3 }, team = new { rating = 3 }, papers = true })).Status);
        await ProposeAsync(r, by: r.Hr);
        Assert.NotEqual(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "approve")).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.SecondHr, "approve")).Status);
        Assert.Equal(("locked", "confirmed"), (await StatusAsync(hrs), await StateAsync(r)));
    }

    private async Task<(HttpStatusCode, string?)> ErrorAsync(Guid user, string address)
    {
        var got = await _h.PostAsync(user, address, null, Ct);
        return (got.Status, got.Text("title"));
    }

    [Fact]
    public async Task G30_R_3704_R_1748_the_form_of_an_earlier_review_stays_readable_when_the_next_one_ends_not_confirmed()
    {
        var r = await RigAsync();
        var first = await ProposedAsync(r, "extend", "more time", (await EndAsync(r)).AddMonths(1));
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Hr, first, new { papers = true })).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "approve")).Status);
        async Task<(HttpStatusCode, bool, bool)> PersonAsync(Guid second)
        {
            var list = (await _h.GetAsync(r.Person, "/api/hrm/form-responses/mine", Ct)).Body;
            return ((await _h.GetAsync(r.Person, $"/api/hrm/form-responses/{first}/detail", Ct)).Status, list.Contains(first.ToString(), StringComparison.Ordinal), list.Contains(second.ToString(), StringComparison.Ordinal));
        }

        Assert.Equal((HttpStatusCode.OK, true, false), await PersonAsync(Guid.NewGuid()));
        var second = await StartAsync(r.Manager, r.Address);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Manager, second, Filled)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Hr, second, new { papers = true })).Status);
        await ProposeAsync(r, "not_confirm", "not enough");
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "approve")).Status);
        Assert.Equal(("not_confirmed", "locked"), (await StateAsync(r), await StatusAsync(second)));
        Assert.Equal((HttpStatusCode.OK, true, false), await PersonAsync(second)); // exactly as before the second review
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Person, $"/api/hrm/form-responses/{second}/detail", Ct)).Status);
    }

    [Fact]
    public async Task G30_R_3707_FR_HRM_ONB_12_a_proposal_sent_back_goes_on_with_the_new_line_manager_or_another_person_of_HR()
    {
        var r = await RigAsync();
        await ProposedAsync(r);
        var instance = await InstanceAsync(r);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "return")).Status);
        var (nextEmployment, next) = await r.Org.HireAsync("line_manager");
        await _h.ExecAsync("update hrm.employment_assignments set manager_employment_id = $2 where employment_id = $1", Ct, r.Employment, nextEmployment);
        var response = await StartAsync(next, r.Address);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(next, response, Filled)).Status);
        await ProposeAsync(r, by: next);
        var renewed = await InstanceAsync(r);
        Assert.NotEqual(instance, renewed);
        Assert.Equal("cancelled", await RequestAsync(instance));
        Assert.Equal(next, await _h.ScalarAsync<Guid>("select proposed_by from hrm.probation_records where id = $1", Ct, r.Record));
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Hr, response, new { papers = true })).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "approve")).Status);
        Assert.Equal(("confirmed", "locked"), (await StateAsync(r), await StatusAsync(response)));

        // Without a form: HR proposes what the manager does not send again, and another person of HR signs.
        var plain = await PlainRigAsync();
        await ProposeAsync(plain);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(plain, plain.Hr, "return")).Status);
        await ProposeAsync(plain, by: plain.Hr);
        Assert.NotEqual(HttpStatusCode.OK, (await DecideAsync(plain, plain.Hr, "approve")).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(plain, plain.SecondHr, "approve")).Status);
        Assert.Equal("confirmed", await StateAsync(plain));
    }

    [Fact]
    public async Task G30_R_3708_FR_HRM_PRF_03_a_probation_has_one_form_and_the_policy_never_names_one_that_is_not_in_use()
    {
        var r = await RigAsync();
        var version = await _h.ScalarAsync<Guid>("select active_version_id from hrm.form_definitions where company_id = $1 and code = $2", Ct, r.Org.Company, r.Form);
        var second = await _h.PostAsync(r.Manager, "/api/hrm/form-responses", new { formVersionId = version, subjectEmploymentId = r.Employment, contextType = "probation", contextId = r.Record }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.form.response.probation_elsewhere"), (second.Status, second.Text("title")));

        // In use: the form is not retired, and the refusal names the policy.
        var form = await _h.ScalarAsync<Guid>("select id from hrm.form_definitions where company_id = $1 and code = $2", Ct, r.Org.Company, r.Form);
        var policy = await _h.ScalarAsync<Guid>("select id from hrm.policies where company_id = $1 and policy_type = 'probation'", Ct, r.Org.Company);
        var kept = await _h.PostAsync(r.Hr, $"/api/hrm/forms/{form}/retire", null, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.form.in_use"), (kept.Status, kept.Text("title")));
        Assert.Equal([await _h.ScalarAsync<string>("select code from hrm.policies where id = $1", Ct, policy)], kept.Json.GetProperty("policies").EnumerateArray().Select(e => e.GetString()!));

        // A draft that names a form retired since cannot be activated; the version in force stays.
        var other = await FormAsync(r.Hr, r.Org.Company);
        var draft = await _h.PostAsync(r.Hr, $"/api/hrm/policies/{policy}/versions", new { parameters = new { months = 3, extensionMonthsMax = 3, reviewForm = other } }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var otherId = await _h.ScalarAsync<Guid>("select id from hrm.form_definitions where company_id = $1 and code = $2", Ct, r.Org.Company, other);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Hr, $"/api/hrm/forms/{otherId}/retire", null, Ct)).Status);
        var (id, rowVersion) = (draft.Json.GetProperty("id").GetGuid(), draft.Json.GetProperty("rowVersion").GetInt64());
        var refused = await _h.PostAsync(r.Hr, $"/api/hrm/policy-versions/{id}/activate", new { effectiveFrom = Iso(r.Org.Today), rowVersion }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.policy.review_form_unknown"), (refused.Status, refused.Text("title")));
        await StartAsync(r.Manager, r.Address);
    }

    [Fact]
    public async Task G30_R_3708_FR_HRM_ONB_12_an_approval_in_the_moment_HR_saves_an_answer_waits_for_the_answer()
    {
        var r = await RigAsync();
        var response = await ProposedAsync(r);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Hr, response, new { papers = true })).Status);

        // Another person's saving is under way: it holds the form. The approval waits for it and then counts it, instead of failing.
        await using var other = await _h.OwnerAsync(ct: Ct);
        await using var tx = await other.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(other, "update hrm.form_responses set answers = answers || '{\"hr_note\": \"at the last moment\"}', row_version = row_version + 1 where id = $1", Ct, response);
        var saving = await AccessHarness.ScalarAsync<string>(other, "select pg_current_xact_id()::xid::text", Ct);
        var approval = DecideAsync(r, r.Hr, "approve");
        while (!approval.IsCompleted && await _h.ScalarAsync<long>("select count(*) from pg_locks where not granted and transactionid::text = $1", Ct, saving) == 0)
        {
            await Task.Delay(20, Ct);
        }

        Assert.False(approval.IsCompleted, "the approval did not wait for the answer that was being saved");
        await tx.CommitAsync(Ct);
        var signed = await approval;
        Assert.True(signed.Status == HttpStatusCode.OK, signed.Body);
        Assert.Equal(("locked", "confirmed"), (await StatusAsync(response), await StateAsync(r)));
        Assert.Contains("at the last moment", await _h.ScalarAsync<string>("select answers::text from hrm.form_responses where id = $1", Ct, response), StringComparison.Ordinal);
    }

    private sealed record As(Guid UserId) : ICurrentActor;

    [Fact]
    public async Task G30_R_3664_FR_XM_32_nobody_begins_the_form_about_themself_and_neither_its_history_nor_the_data_copy_leads_to_it()
    {
        var r = await RigAsync();
        await GiveHrAsync(r.Person);
        Assert.Equal((HttpStatusCode.Forbidden, Prefix + "own_separation"), await ErrorAsync(r.Person, r.Address));
        Assert.Equal((HttpStatusCode.Forbidden, Prefix + "own_separation"), await ErrorAsync(r.Person, r.Address + "?anew=true"));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.form_responses where context_id = $1", Ct, r.Record));
        var response = await ProposedAsync(r);

        await InCustomerAsync(async services =>
        {
            // The gate itself, whatever else refuses the page today: the person is refused, HR is not; and the host uses it.
            var db = services.GetRequiredService<HrmDbContext>();
            Assert.Equal([response], await new ProbationFormHistoryGate(db, new As(r.Person)).RefusedAsync([response, Guid.NewGuid()], Ct));
            Assert.Empty(await new ProbationFormHistoryGate(db, new As(r.Hr)).RefusedAsync([response], Ct));
            Assert.Contains(services.GetServices<IRecordValueGate>(), g => g is ProbationFormHistoryGate);

            // The person's own copy of their data says neither that a form exists nor where it is.
            var subject = new PersonalDataSubject(await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, r.Employment), [r.Employment], [r.Person], r.Org.Hr);
            var section = await services.GetServices<IPersonalDataSource>().Single(x => x.ModuleCode == "hrm").ExportAsync(subject, Ct);
            Assert.DoesNotContain("review_form_response_id", section.Tables.Single(t => t.Table == "hrm.probation_records").Rows.SelectMany(x => x.Select(p => p.Key)));
            Assert.DoesNotContain(response.ToString(), string.Concat(section.Tables.SelectMany(t => t.Rows).Select(x => x.ToJsonString())), StringComparison.Ordinal);
            return true;
        });
    }

    private async Task GiveHrAsync(Guid user) =>
        await _h.AssignAsync(user, await _h.ScalarAsync<Guid>("select id from iam.roles where code = 'hr_admin' and source = 'module'", Ct), null, _h.Today.AddDays(-1), null, Ct);

    [Fact]
    public async Task G30_R_1751_FR_XM_29_a_persons_own_clearance_leaves_out_what_the_person_is_not_told_and_the_settlement_counts_it()
    {
        var r = await PlainRigAsync();
        await GiveHrAsync(r.Person);
        await ProposeAsync(r);
        var instance = (await InstanceAsync(r)).ToString();
        var address = $"/api/hrm/employments/{r.Employment}/clearance";
        var hr = await _h.GetAsync(r.Hr, address, Ct);
        Assert.Contains(instance, hr.Body, StringComparison.Ordinal);
        Assert.False(hr.Json.GetProperty("complete").GetBoolean());
        var own = await _h.GetAsync(r.Person, address, Ct);
        Assert.Equal(HttpStatusCode.OK, own.Status);
        Assert.True(!own.Body.Contains(instance, StringComparison.Ordinal) && !own.Body.Contains("probation", StringComparison.Ordinal), own.Body);
        Assert.True(own.Json.GetProperty("complete").GetBoolean());
        var whole = await InCustomerAsync(sp => sp.GetRequiredService<Erp.Hrm.Contracts.Separations.ISeparationClearance>().OpenItemsAsync(r.Employment, Ct));
        Assert.True(!whole.Complete && whole.Items.Any(i => i.Key == instance));
    }

    [Fact]
    public async Task G30_FR_XM_32_a_person_is_recognised_through_every_employment_of_theirs_in_a_probation_review()
    {
        // The person reviewed signs in through another employment; the one on probation names no user.
        var r = await RigAsync();
        var (other, user) = await r.Org.HireAsync("hr_admin");
        await _h.ExecAsync("update hrm.employments set is_primary = false, user_ref = null, person_id = (select person_id from hrm.employments where id = $1) where id = $2", Ct, other, r.Employment);
        Assert.Equal((HttpStatusCode.Forbidden, Prefix + "own_separation"), await ErrorAsync(user, r.Address));
        var response = await ProposedAsync(r);
        Assert.Contains(user, await _h.ScalarAsync<Guid[]>("select subject_user_ids from wf.workflow_instances where id = $1", Ct, await InstanceAsync(r)));
        foreach (var page in new[] { "/api/hrm/probations?pageSize=200", r.Address, "/api/hrm/form-responses/mine", $"/api/hrm/form-responses/{response}/detail" })
        {
            var got = await _h.GetAsync(user, page, Ct);
            Assert.True(!got.Body.Contains(response.ToString(), StringComparison.Ordinal) && !got.Body.Contains(ManagerWord, StringComparison.Ordinal), page + ": " + got.Body);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await SaveAsync(user, response, new { papers = true })).Status);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.Hr, response, new { papers = true })).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await DecideAsync(r, user, "approve")).Status);
        Assert.Equal("submitted", await StatusAsync(response));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "return")).Status);
        var own = await _h.PostAsync(user, r.Proposal, new { outcome = "confirm", formRowVersion = await FormVersionAsync(r) }, Ct);
        Assert.Equal((HttpStatusCode.Forbidden, Prefix + "own_separation"), (own.Status, own.Text("title")));

        // "Not confirmed" starts an exit; the person does not decide that one either.
        await ProposeAsync(r, "not_confirm", "not enough");
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r, r.Hr, "approve")).Status);
        Assert.Contains(user, await _h.ScalarAsync<Guid[]>("select i.subject_user_ids from wf.workflow_instances i join hrm.separations s on s.workflow_instance_id = i.id where s.source_probation_id = $1", Ct, r.Record));
    }

    private async Task<T> InCustomerAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        await using var scope = _h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct));
        return await action(scope.ServiceProvider);
    }
}
