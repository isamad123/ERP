#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Identity;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

// The offer of an own employee (review G15, R-3572 to R-3576, R-3578): the pay goes with the promotion, the new job takes nothing of the old one along, and the offer says what really happened.
public sealed partial class OfferHireRoleTests
{
    private const string PendingPay = "select id from iam.maker_checker_requests where action_type = 'hrm.compensation.change' and subject_id = $1 and status = 'pending'";

    /// <summary>A second HR administrator decides the promotion or transfer that waits.</summary>
    private async Task DecideMoveAsync(Guid employment, string decision)
    {
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.employment_events where employment_id = $1 and status = 'pending_approval'", Ct, employment);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance);
        var answer = await _h.PostAsync(await _h.UserAsync(Ct, null, "hr_admin"), $"/api/wf/tasks/{task}/{decision}", new { comment = "TEST " + decision }, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
    }

    private async Task<Answer> PayAsync(Guid payroll, Guid employment, string decision) =>
        await _h.PostAsync(payroll, $"/api/iam/maker-checker-requests/{await _h.ScalarAsync<Guid>(PendingPay, Ct, employment)}/{decision}", new { reason = "TEST" }, Ct);

    private async Task LinkAsync(OfferCase c, Guid employment) =>
        await _h.ExecAsync("update hrm.candidates set employment_id = $1 where id = $2", Ct, employment, c.Candidate);

    private async Task<JsonElement> OfferAsync(Guid user, OfferCase c) => (await _h.GetAsync(user, $"{Staff}/offers/{c.Offer}", Ct)).Json;

    private Task<DateOnly> StartAsync(OfferCase c) => _h.ScalarAsync<DateOnly>("select start_date from hrm.offers where id = $1", Ct, c.Offer);

    private async Task<Guid> ComponentAsync(OfferCase c) => await _h.ScalarAsync<Guid>("select id from hrm.pay_components where company_id = $1 and code = $2", Ct, c.Rig.Company, c.Component);

    /// <summary>A salary payroll records itself; the company needs no second person for it.</summary>
    private async Task SalaryAsync(Guid payroll, OfferCase c, Guid employment, Guid structure, DateOnly from, decimal amount)
    {
        var given = await _h.PostAsync(payroll, $"/api/hrm/employments/{employment}/compensation",
            new { structureId = structure, validFrom = Iso(from), reasonCode = "increment", lines = new[] { new { componentId = await ComponentAsync(c), amount } } }, Ct);
        Assert.True(given.Status == HttpStatusCode.Created, given.Body);
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("return")]
    [InlineData("withdraw")]
    [Trait("Requirement", "FR-HRM-PAY-04")]
    public async Task FR_HRM_REC_11_FR_XM_32_G15_the_pay_of_a_promotion_never_takes_effect_without_the_promotion(string end)
    {
        var (c, hr, payroll) = await AcceptedAsync();
        var own = c.Rig.First.Employment;
        await LinkAsync(c, own);
        var structure = await StructureAsync(_h, c);
        await SalaryAsync(payroll, c, own, structure, _h.Today.AddDays(-200), 70000m); // the salary of the old job
        var moved = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, structure, new { kind = "promotion", reasonCode = "vacancy" }), Ct);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        Assert.Equal(("pending_approval", "waiting_for_move"), (moved.Json.GetProperty("move").GetString(), moved.Json.GetProperty("compensation").GetString()));
        Assert.Equal(("waiting", "waiting_for_move"), ((await OfferAsync(hr, c)).GetProperty("moveState").GetString(), await StateAsync(hr, c.Offer)));

        // The payroll manager sees what the pay goes with, and cannot give it while that waits.
        var list = await _h.GetAsync(payroll, "/api/iam/maker-checker-requests/pending", Ct);
        Assert.Contains("hrm.pay.change.move.waiting", list.Body, StringComparison.Ordinal);
        var early = await PayAsync(payroll, own, "approve");
        Assert.Equal((HttpStatusCode.BadRequest, "errors.hrm.pay.compensation_move_waiting"), (early.Status, early.Json.GetProperty("title").GetString()));

        if (end == "withdraw")
        {
            var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.employment_events where employment_id = $1 and status = 'pending_approval'", Ct, own);
            await _h.AssignAsync(hr, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct); // whoever works here holds it; it is what lets a person take back a request of their own
            var withdrawn = await _h.PostAsync(hr, $"/api/wf/instances/{instance}/withdraw", new { comment = "TEST", reason = "TEST" }, Ct);
            Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        }
        else
        {
            await DecideMoveAsync(own, end);
        }

        // The request for the pay ended with it, the old salary stands and the offer says what happened.
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from iam.maker_checker_requests where action_type = 'hrm.compensation.change' and subject_id = $1 and status = 'pending'", Ct, own));
        Assert.Equal(70000m, await _h.ScalarAsync<decimal>("select sum(gross_amount) from hrm.compensation_assignments where employment_id = $1", Ct, own));
        var offer = await OfferAsync(hr, c);
        Assert.Equal(("refused", "move_refused"), (offer.GetProperty("moveState").GetString(), offer.GetProperty("compensationState").GetString()));
        Assert.False(offer.GetProperty("compensationAssigned").GetBoolean());
        var alone = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/compensation", new { structureId = structure, rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.offer.move_refused"), (alone.Status, alone.Json.GetProperty("title").GetString()));

        // Asked again from the offer: one place, one person, and the pay after the promotion.
        Assert.True((await _h.GetAsync(hr, $"{Staff}/offers/{c.Offer}/hire", Ct)).Json.GetProperty("ready").GetBoolean());
        var again = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, structure, new { kind = "promotion", reasonCode = "vacancy" }), Ct);
        Assert.True(again.Status == HttpStatusCode.Created, again.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, structure, new { kind = "promotion", reasonCode = "vacancy" }), Ct)).Status);
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from hrm.requisition_hires where offer_id = $1", Ct, c.Offer));
        await DecideMoveAsync(own, "approve");
        Assert.Equal(("done", "waiting_for_approval"), ((await OfferAsync(hr, c)).GetProperty("moveState").GetString(), await StateAsync(hr, c.Offer)));
        Assert.Equal(HttpStatusCode.OK, (await PayAsync(payroll, own, "approve")).Status);
        Assert.Equal("assigned", await StateAsync(hr, c.Offer));
        Assert.Equal(("promotion_pay", await StartAsync(c)), await PayOfAsync(own));
    }

    private async Task<(string, DateOnly)> PayOfAsync(Guid employment) =>
        (await _h.ScalarAsync<string>("select reason_code from hrm.employment_events where employment_id = $1 and kind = 'salary_revision' and notes like 'offer:%'", Ct, employment),
         await _h.ScalarAsync<DateOnly>("select effective_date from hrm.employment_events where employment_id = $1 and kind = 'salary_revision' and notes like 'offer:%'", Ct, employment));

    [Fact]
    [Trait("Requirement", "FR-HRM-EMP-05")]
    public async Task FR_HRM_REC_11_FR_HRM_EMP_05_G15_a_moved_employee_leaves_the_old_position_grade_place_and_manager_behind()
    {
        var (c, hr, _) = await AcceptedAsync();
        var structure = await StructureAsync(_h, c);
        var company = c.Rig.Company;
        async Task<Guid> RowAsync(string table) => (Guid)(await _h.RowAsync(table, company, null, Ct))["id"]!;
        async Task<Guid> PositionAsync()
        {
            var made = await _h.PostAsync(c.Rig.Hr, "/api/hrm/positions", new { companyId = company, positionCode = "P" + Guid.NewGuid().ToString("N")[..7], title = "TEST place", orgUnitId = c.Rig.Place.OrgUnit, budgetedFte = 5, validFrom = Iso(_h.Today.AddYears(-2)) }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }

        var (oldPosition, newPosition) = (await PositionAsync(), await PositionAsync());
        var (oldGrade, newGrade, location) = (await RowAsync("hrm.grades"), await RowAsync("hrm.grades"), await RowAsync("org.locations"));
        var otherUnit = await RowAsync("org.org_units");
        await _h.ExecAsync("update org.org_units set is_active = true where id = $1", Ct, otherUnit);
        var newUnit = await _h.ScalarAsync<Guid>("select org_unit_id from hrm.requisitions where id = $1", Ct, c.Rig.Posting.Requisition);
        async Task<Guid> EmployeeAsync(Guid unit)
        {
            var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
            var made = await _h.PostAsync(c.Rig.Hr, "/api/hrm/employments", new
            {
                personId = person, companyId = company, employeeType = "permanent", joiningDate = Iso(_h.Today.AddYears(-1)),
                assignment = new { orgUnitId = unit, branchId = c.Rig.Place.Branch, title = "Clerk", positionId = oldPosition, gradeId = oldGrade, locationId = location, managerEmploymentId = c.Rig.Second.Employment, workSchedule = "early" },
            }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }

        // The request names no position and no grade, and HR takes the manager away: nothing of the old job stays but what belongs to the person's pay and working time.
        var own = await EmployeeAsync(otherUnit);
        await LinkAsync(c, own);
        async Task<Answer> MoveAsync(OfferCase x, object assignment) => await _h.PostAsync(hr, $"{Staff}/offers/{x.Offer}/hire",
            new { hire = new { assignment }, structureId = structure, rowVersion = await VersionAsync(_h, x.Offer), move = new { kind = "transfer", reasonCode = "business_need" } }, Ct);
        var moved = await MoveAsync(c, new { branchId = c.Rig.Place.Branch, clear = new[] { "managerEmploymentId" } });
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        await DecideMoveAsync(own, "approve");
        async Task<string> NewJobAsync(Guid employment) => await _h.ScalarAsync<string>("""
            select concat_ws('|', coalesce(position_id::text, '-'), coalesce(grade_id::text, '-'), coalesce(location_id::text, '-'), coalesce(manager_employment_id::text, '-'), title, work_schedule)
            from hrm.employment_assignments where employment_id = $1 order by valid_from desc limit 1
            """, Ct, employment);
        Assert.Equal("-|-|-|-|Accounts officer|early", await NewJobAsync(own));
        Assert.Equal(oldPosition, await _h.ScalarAsync<Guid>("select position_id from hrm.employment_assignments where employment_id = $1 order by valid_from limit 1", Ct, own)); // until the day of the offer

        // What HR names is taken; in the same department the place of work stays.
        var (application, candidate, email) = await c.Rig.ApplyAsync(posting: await NewPostingAsync(company, 1));
        await _h.ExecAsync("update hrm.applications set recruiter_user_id = $1 where id = $2", Ct, c.Rig.Recruiter, application);
        var other = await SignedAsync(new OfferCase(c.Rig, application, candidate, email, c.Component, await CreateAsync(_h, c.Rig.Recruiter, Draft(application, c.Component, _h.Clock.UtcNow.AddDays(7)))));
        var second = await EmployeeAsync(newUnit);
        await LinkAsync(other.Case, second);
        var named = await MoveAsync(other.Case, new { branchId = c.Rig.Place.Branch, positionId = newPosition, gradeId = newGrade, managerEmploymentId = c.Rig.First.Employment });
        Assert.True(named.Status == HttpStatusCode.Created, named.Body);
        await DecideMoveAsync(second, "approve");
        Assert.Equal($"{newPosition}|{newGrade}|{location}|{c.Rig.First.Employment}|Accounts officer|early", await NewJobAsync(second));
    }

    private async Task<CareersPosting> NewPostingAsync(Guid company, int headcount)
    {
        await using var o = await OwnerAsync(_h);
        return await CareersSupport.PostingAsync(o, company, Ct, "published", "TEST job " + Guid.NewGuid().ToString("N")[..6], headcount: headcount);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-04")]
    public async Task FR_HRM_REC_11_FR_HRM_PAY_04_G15_a_later_raise_is_said_before_the_move_and_the_pay_starts_after_it()
    {
        var (c, hr, payroll) = await AcceptedAsync();
        var own = c.Rig.First.Employment;
        await LinkAsync(c, own);
        var structure = await StructureAsync(_h, c);
        var start = await StartAsync(c);
        async Task<JsonElement> PrefillPayAsync() => (await _h.GetAsync(hr, $"{Staff}/offers/{c.Offer}/hire", Ct)).Json.GetProperty("pay");
        Assert.False((await PrefillPayAsync()).GetProperty("later").GetBoolean());
        await SalaryAsync(payroll, c, own, structure, start.AddDays(10), 80000m);
        var pay = await PrefillPayAsync();
        Assert.Equal((true, Iso(start.AddDays(10))), (pay.GetProperty("later").GetBoolean(), pay.GetProperty("laterFrom").GetString()));

        // Nothing is moved while the pay could not follow.
        async Task<Answer> MoveAsync(DateOnly? from) => await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", new
        {
            hire = new { assignment = new { branchId = c.Rig.Place.Branch } }, structureId = structure, payFrom = from is { } d ? Iso(d) : null, rowVersion = await VersionAsync(_h, c.Offer), move = new { kind = "promotion", reasonCode = "vacancy" },
        }, Ct);
        var refused = await MoveAsync(null);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.offer.later_pay"), (refused.Status, refused.Json.GetProperty("title").GetString()));
        var same = await MoveAsync(start.AddDays(10));
        Assert.Equal("errors.hrm.offer.pay_from", same.Json.GetProperty("errors").GetProperty("payFrom")[0].GetString());
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.employment_events where employment_id = $1 and kind = 'promotion'", Ct, own));

        var moved = await MoveAsync(start.AddDays(11));
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        await DecideMoveAsync(own, "approve");

        // Another raise comes first: the pay that waits is out of date, payroll refuses it, and the offer says why it is missing instead of "assigned".
        await SalaryAsync(payroll, c, own, structure, start.AddDays(20), 85000m);
        Assert.Equal("errors.hrm.pay.compensation_not_later", (await PayAsync(payroll, own, "approve")).Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, (await PayAsync(payroll, own, "reject")).Status);
        Assert.Equal("later_pay", await StateAsync(hr, c.Offer));
        async Task<Answer> AskAsync(DateOnly? from) => await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/compensation", new { structureId = structure, payFrom = from is { } d ? Iso(d) : null, rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.Equal("errors.hrm.offer.later_pay", (await AskAsync(null)).Json.GetProperty("title").GetString());
        var asked = await AskAsync(start.AddDays(30));
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal("errors.hrm.offer.compensation_pending", (await AskAsync(start.AddDays(30))).Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, (await PayAsync(payroll, own, "approve")).Status);
        Assert.Equal("assigned", await StateAsync(hr, c.Offer));
        Assert.Equal(150000m, await _h.ScalarAsync<decimal>("select gross_amount from hrm.compensation_assignments where employment_id = $1 and valid_from = $2", Ct, own, start.AddDays(30)));
        Assert.Equal("errors.hrm.offer.already_hired", (await AskAsync(start.AddDays(40))).Json.GetProperty("title").GetString());
    }

    [Fact]
    public async Task FR_HRM_REC_11_G15_an_old_salary_or_another_change_of_it_is_never_taken_for_the_pay_of_the_offer()
    {
        var (c, hr, payroll) = await AcceptedAsync();
        var own = c.Rig.First.Employment;
        await LinkAsync(c, own);
        var structure = await StructureAsync(_h, c);
        await SalaryAsync(payroll, c, own, structure, _h.Today.AddDays(-200), 70000m);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, structure, new { kind = "promotion", reasonCode = "vacancy" }), Ct)).Status);
        await DecideMoveAsync(own, "approve");
        Assert.Equal(HttpStatusCode.OK, (await PayAsync(payroll, own, "reject")).Status);
        Assert.Equal("failed", await StateAsync(hr, c.Offer)); // the old salary is not it

        // Another change of the person's salary waits: it is not the request of the offer either.
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.SetAsync(o, "hrm.pay.change_approval", "true", Ct);
        }

        var raise = await _h.PostAsync(payroll, $"/api/hrm/employments/{own}/compensation",
            new { structureId = structure, validFrom = Iso(_h.Today.AddDays(5)), reasonCode = "increment", lines = new[] { new { componentId = await ComponentAsync(c), amount = 71000m } } }, Ct);
        Assert.True(raise.Status == HttpStatusCode.Accepted, raise.Body);
        Assert.Equal("failed", await StateAsync(hr, c.Offer));
        var again = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/compensation", new { structureId = structure, rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.True(again.Status == HttpStatusCode.Accepted, again.Body);
        Assert.Equal("waiting_for_approval", await StateAsync(hr, c.Offer));
    }

    [Fact]
    [Trait("Requirement", "FR-XM-28")]
    public async Task FR_XM_28_FR_HRM_REC_11_G15_an_own_employee_who_applied_on_the_careers_page_is_named_by_HR_and_moved()
    {
        var (c, hr, _) = await AcceptedAsync();
        var structure = await StructureAsync(_h, c);
        var own = c.Rig.First.Employment;
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, own);

        // The application may still point to a job that ended long ago: that says nothing about the job they have now.
        await LinkAsync(c, (Guid)(await _h.RowAsync("hrm.employments", c.Rig.Company, new Dictionary<string, object?> { ["person_id"] = person, ["status"] = "separated", ["user_ref"] = null, ["is_primary"] = true,
            ["joining_date"] = _h.Today.AddYears(-5), ["service_start_date"] = _h.Today.AddYears(-5), ["separation_date"] = _h.Today.AddYears(-3), ["previous_employment_id"] = null, ["confirmation_date"] = null, ["expected_end_date"] = null }, Ct))["id"]!);

        // Hired as the same person: refused, and the answer names the employment to move.
        var hired = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", new { hire = new { personId = person, employeeType = "permanent", assignment = new { branchId = c.Rig.Place.Branch } }, structureId = structure, rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.employment.already_employed"), (hired.Status, hired.Json.GetProperty("title").GetString()));
        Assert.Equal(own, hired.Json.GetProperty("employmentId").GetGuid());

        async Task<Answer> MoveAsync(Guid user, Guid? employment) => await _h.PostAsync(user, $"{Staff}/offers/{c.Offer}/hire", new
        {
            hire = new { assignment = new { branchId = c.Rig.Place.Branch } }, structureId = structure, rowVersion = await VersionAsync(_h, c.Offer), move = new { kind = "promotion", reasonCode = "vacancy", employmentId = employment },
        }, Ct);
        async Task<string> TitleAsync(Guid user, Guid? employment) => (await MoveAsync(user, employment)).Json.GetProperty("title").GetString()!;
        Assert.Equal("errors.hrm.offer.not_internal", await TitleAsync(hr, null));
        Assert.Equal("errors.hrm.offer.not_internal", await TitleAsync(hr, Guid.NewGuid()));

        // Somebody of another company goes by the transfer between companies, also when HR names them.
        var elsewhere = await PartBRig.CreateAsync(_h);
        Assert.Equal("errors.hrm.offer.internal_other_company", await TitleAsync(hr, elsewhere.First.Employment));

        // Nobody carries out an offer for themselves, also when the application does not say whose it is.
        var self = await _h.UserAsync(Ct, null, "hr_admin");
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, self, c.Rig.Second.Employment);
        var mine = await MoveAsync(self, c.Rig.Second.Employment);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.offer.own_candidate"), (mine.Status, mine.Json.GetProperty("title").GetString()));

        // The form of the named employee, and the move. The page is tested with this very answer (R-3580).
        var form = await _h.GetAsync(hr, $"{Staff}/offers/{c.Offer}/hire?employmentId={own}", Ct);
        Web.WebAnswers.Same("offer-hire-own", form.Json);
        Assert.Equal((own, true, true), (form.Json.GetProperty("own").GetProperty("employmentId").GetGuid(), form.Json.GetProperty("own").GetProperty("current").GetBoolean(), form.Json.GetProperty("own").GetProperty("sameCompany").GetBoolean()));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(hr, $"{Staff}/offers/{c.Offer}/hire?employmentId={Guid.NewGuid()}", Ct)).Status);
        var people = await _h.ScalarAsync<int>("select count(*)::int from hrm.persons", Ct);
        var moved = await MoveAsync(hr, own);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        Assert.Equal(own, moved.Json.GetProperty("employmentId").GetGuid());
        Assert.Equal(people, await _h.ScalarAsync<int>("select count(*)::int from hrm.persons", Ct));

        // Once an offer belongs to somebody, nobody else is moved with it.
        await DecideMoveAsync(own, "reject");
        var wrong = await MoveAsync(hr, c.Rig.Second.Employment);
        Assert.Equal("errors.hrm.offer.other_employee", wrong.Json.GetProperty("errors").GetProperty("move.employmentId")[0].GetString());
    }

    [Fact]
    public async Task FR_XM_30_FR_XM_32_G15_an_employee_of_another_company_is_not_moved_and_nobody_asks_for_their_own_pay()
    {
        var (c, hr, payroll) = await AcceptedAsync();
        var structure = await StructureAsync(_h, c);
        var elsewhere = await PartBRig.CreateAsync(_h);
        await LinkAsync(c, elsewhere.First.Employment);
        Assert.False((await _h.GetAsync(hr, $"{Staff}/offers/{c.Offer}/hire", Ct)).Json.GetProperty("own").GetProperty("sameCompany").GetBoolean());
        foreach (var move in new object?[] { null, new { kind = "transfer", reasonCode = "business_need" } })
        {
            var refused = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, structure, move), Ct);
            Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.offer.internal_other_company"), (refused.Status, refused.Json.GetProperty("title").GetString()));
        }

        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.employment_events where employment_id = $1 and kind <> 'hire'", Ct, elsewhere.First.Employment));

        // An outside candidate is hired, payroll says no, and the new employee turns out to be the HR administrator who asks again: refused.
        await _h.ExecAsync("update hrm.candidates set employment_id = null where id = $1", Ct, c.Candidate);
        var hired = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, structure), Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        var employment = hired.Json.GetProperty("employmentId").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await PayAsync(payroll, employment, "reject")).Status);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, hr, employment);
        var mine = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/compensation", new { structureId = structure, rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.pay.compensation_own"), (mine.Status, mine.Json.GetProperty("title").GetString()));
    }

    [Fact]
    [Trait("Requirement", "GHR-06")]
    public async Task GHR_06_FR_HRM_REC_11_G15_the_hire_form_answers_the_city_and_the_identity_number_only_as_the_role_may_read_them()
    {
        var (c, hr, _) = await AcceptedAsync();
        await _h.ExecAsync("update hrm.candidates set city = 'Lahore', national_id_kind = 'cnic', national_id_last4 = '4321', national_id = '\\x01'::bytea where id = $1", Ct, c.Candidate);
        var open = (await _h.GetAsync(hr, $"{Staff}/offers/{c.Offer}/hire", Ct)).Json;
        Assert.Equal(("Lahore", "4321"), (open.GetProperty("city").GetString(), open.GetProperty("nationalId").GetProperty("last4").GetString()));
        var closed = await _h.UserAsync(Ct);
        await _h.AssignAsync(closed, await _h.RoleAsync(Ct, ["hrm.offers.hire", "hrm.offers.read", "hrm.candidates.read", "hrm.applications.read", "hrm.applications.manage"], [("*", "all")],
            [("hrm.candidates", "city", "hidden"), ("hrm.candidates", "national_id_last4", "masked")]), null, _h.Today.AddDays(-1), null, Ct);
        var answer = await _h.GetAsync(closed, $"{Staff}/offers/{c.Offer}/hire", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (answer.Json.GetProperty("city").ValueKind, answer.Json.GetProperty("nationalId").ValueKind));
        Assert.DoesNotContain("Lahore", answer.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("4321", Erp.IntegrationTests.Web.Answers.WithoutIds(answer.Body), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-REC-01")]
    public async Task FR_HRM_REC_01_G15_somebody_hired_on_a_request_takes_one_place_not_two()
    {
        var rig = (await SetUpAsync(_h, fx)) is var set ? set.Rig : null!;
        var posting = await NewPostingAsync(rig.Company, 2);
        var (application, candidate, email) = await rig.ApplyAsync(posting: posting);
        await _h.ExecAsync("update hrm.applications set recruiter_user_id = $1 where id = $2", Ct, rig.Recruiter, application);
        var (c, hr, _) = await SignedAsync(new OfferCase(rig, application, candidate, email, set.Component, await CreateAsync(_h, rig.Recruiter, Draft(application, set.Component, _h.Clock.UtcNow.AddDays(7)))));
        var unit = await _h.ScalarAsync<Guid>("select org_unit_id from hrm.requisitions where id = $1", Ct, posting.Requisition);

        // People there now, one place each request still seeks, and one more for the new request.
        var people = await _h.ScalarAsync<int>("select count(distinct employment_id)::int from hrm.employment_assignments where org_unit_id = $1", Ct, unit);
        var sought = await _h.ScalarAsync<int>("select sum(headcount)::int from hrm.requisitions where org_unit_id = $1 and status in ('pending', 'approved', 'open')", Ct, unit);
        await _h.ExecAsync("""
            insert into hrm.headcount_budgets (id, company_id, org_unit_id, grade_id, sanctioned_count, valid_from, created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, $3, null, $4, date '2020-01-01', now(), created_by, now(), created_by, 1 from org.companies where id = $2
            """, Ct, Guid.CreateVersion7(), rig.Company, unit, people + sought + 1);
        var draft = await _h.PostAsync(rig.Recruiter, Staff + "/requisitions", new { companyId = rig.Company, orgUnitId = unit, jobTitle = "Officer", headcount = 1, employmentType = "permanent", justification = "TEST" }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        async Task<string> CheckAsync() => (await _h.GetAsync(rig.Recruiter, $"{Staff}/requisitions/{draft.Json.GetProperty("id").GetGuid()}/check", Ct)).Json.GetProperty("result").GetString()!;
        Assert.Equal("ok", await CheckAsync());
        var hired = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, await StructureAsync(_h, c)), Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        Assert.Equal("open", await _h.ScalarAsync<string>("select status from hrm.requisitions where id = $1", Ct, posting.Requisition)); // it still seeks one
        Assert.Equal("ok", await CheckAsync()); // the person now stands where the place was sought
    }
}
