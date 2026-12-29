#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// The hire of an accepted offer done by the ready-made roles, each held by another person (G15, R-3466, R-3528, R-3529, R-3531; FR-HRM-REC-11, FR-HRM-PAY-04, FR-XM-28, FR-XM-32). One person with
/// the rights of two roles hid for two releases that nobody could hire: these tests never use one.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-REC-11")]
public sealed partial class OfferHireRoleTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public async ValueTask DisposeAsync()
    {
        await using var o = await OwnerAsync(_h);
        await CareersSupport.SetAsync(o, "hrm.pay.change_approval", "false", Ct);
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>An offer accepted and countersigned, with an HR administrator (the shipped role and nothing else) and a payroll manager of their own.</summary>
    private async Task<(OfferCase Case, Guid HrAdmin, Guid Payroll)> AcceptedAsync()
    {
        return await SignedAsync(await DraftedAsync(_h, fx));
    }

    /// <summary>The draft approved, sent, accepted and countersigned.</summary>
    private async Task<(OfferCase Case, Guid HrAdmin, Guid Payroll)> SignedAsync(OfferCase c)
    {
        var (offer, token) = await SentAsync(_h, fx, c);
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(_h, fx, token, c.Email)).Status);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var signed = await _h.PostAsync(hr, $"{Staff}/offers/{offer}/countersign", new { rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.True(signed.Status == HttpStatusCode.OK, signed.Body);
        return (c, hr, await _h.UserAsync(Ct, null, "payroll_manager"));
    }

    private static string Cnic() => string.Concat(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).Take(13).Select((b, i) => (char)('0' + (i == 0 ? (b % 7) + 1 : b % 10))));

    private async Task<object> BodyAsync(OfferCase c, Guid? structure, object? move = null) => new
    {
        hire = new { person = new { firstName = "Ayesha", lastName = "Khan " + Guid.NewGuid().ToString("N")[..6], gender = "female", dateOfBirth = "1994-03-12" }, employeeType = "permanent", assignment = new { branchId = c.Rig.Place.Branch } },
        structureId = structure, reasonCode = (string?)null, rowVersion = await VersionAsync(_h, c.Offer), move,
    };

    private async Task<string> StateAsync(Guid user, Guid offer) => (await _h.GetAsync(user, $"{Staff}/offers/{offer}", Ct)).Json.GetProperty("compensationState").GetString()!;

    [Fact]
    public async Task FR_HRM_REC_11_G15_the_hr_administrator_hires_by_the_name_of_the_structure_and_a_payroll_manager_approves_the_pay()
    {
        var (c, hr, payroll) = await AcceptedAsync();
        var structure = await StructureAsync(_h, c, "Office staff"); // the company has switched the second person off for payroll itself

        // HR sees the structures by name and which of them take the pay items of the offer, and nothing of what is in them.
        var other = await _h.PostAsync(payroll, "/api/hrm/salary-structures", new { companyId = c.Rig.Company, code = "E" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Empty one", ur = "خالی" } }, Ct);
        Assert.True(other.Status == HttpStatusCode.Created, other.Body);
        var prefill = await _h.GetAsync(hr, $"{Staff}/offers/{c.Offer}/hire", Ct);
        Assert.True(prefill.Status == HttpStatusCode.OK, prefill.Body);
        var choices = prefill.Json.GetProperty("pay").GetProperty("structures").EnumerateArray().ToList();
        var fits = choices.Single(x => x.GetProperty("id").GetGuid() == structure);
        Assert.Equal("Office staff", fits.GetProperty("name").GetProperty("en").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, fits.GetProperty("problem").ValueKind);
        Assert.Equal(["code", "id", "name", "problem"], fits.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("errors.hrm.pay.compensation_structure_empty", choices.Single(x => x.GetProperty("id").GetGuid() == other.Json.GetProperty("id").GetGuid()).GetProperty("problem").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(hr, $"/api/hrm/salary-structures?companyId={c.Rig.Company}", Ct)).Status);

        // The hire goes through and the pay waits, although payroll's own changes need no second person in this company.
        var hired = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, structure), Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        Assert.Equal("waiting_for_approval", hired.Json.GetProperty("compensation").GetString());
        var employment = hired.Json.GetProperty("employmentId").GetGuid();
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.compensation_assignments where employment_id = $1", Ct, employment));
        Assert.Equal("waiting_for_approval", await StateAsync(hr, c.Offer));

        // HR got no right over salaries with it: neither to read this one nor to give one, nor to approve their own request.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(hr, $"/api/hrm/employments/{employment}/compensation", Ct)).Status);
        var direct = await _h.PostAsync(hr, $"/api/hrm/employments/{employment}/compensation", new { structureId = structure, validFrom = Iso(_h.Today.AddDays(60)), reasonCode = "initial_pay", lines = Array.Empty<object>() }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, direct.Status);
        var request = await _h.ScalarAsync<Guid>("select id from iam.maker_checker_requests where action_type = 'hrm.compensation.change' and subject_id = $1 and status = 'pending'", Ct, employment);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(hr, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "me" }, Ct)).Status);

        // The payroll manager sees the amount of the offer and agrees: the salary is the offer's, from the day of the offer.
        var pending = await _h.GetAsync(payroll, "/api/iam/maker-checker-requests/pending", Ct);
        Assert.Contains("150000", pending.Body, StringComparison.Ordinal);
        var approved = await _h.PostAsync(payroll, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(150000m, await _h.ScalarAsync<decimal>("select l.amount from hrm.compensation_lines l join hrm.compensation_assignments a on a.id = l.assignment_id where a.employment_id = $1", Ct, employment));
        Assert.Equal(await _h.ScalarAsync<DateOnly>("select start_date from hrm.offers where id = $1", Ct, c.Offer), await _h.ScalarAsync<DateOnly>("select valid_from from hrm.compensation_assignments where employment_id = $1", Ct, employment));
        Assert.Equal("assigned", await StateAsync(hr, c.Offer));
    }

    [Fact]
    public async Task FR_HRM_REC_11_G15_a_structure_that_does_not_take_the_offer_is_refused_before_anybody_is_hired()
    {
        var (c, hr, payroll) = await AcceptedAsync();
        var empty = (await _h.PostAsync(payroll, "/api/hrm/salary-structures", new { companyId = c.Rig.Company, code = "E" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Empty", ur = "خالی" } }, Ct)).Json.GetProperty("id").GetGuid();
        var before = await _h.ScalarAsync<int>("select count(*)::int from hrm.employments where company_id = $1", Ct, c.Rig.Company);
        var refused = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, empty), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal("errors.hrm.pay.compensation_structure_empty", refused.Json.GetProperty("errors").GetProperty("structureId")[0].GetString());
        var unknown = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, Guid.NewGuid()), Ct);
        Assert.Equal("errors.hrm.pay.compensation_structure_unknown", unknown.Json.GetProperty("errors").GetProperty("structureId")[0].GetString());
        Assert.Equal(before, await _h.ScalarAsync<int>("select count(*)::int from hrm.employments where company_id = $1", Ct, c.Rig.Company));

        // A recruiter works on the offer but never hires.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(c.Rig.Recruiter, $"{Staff}/offers/{c.Offer}/hire", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, empty), Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_11_FR_XM_32_G15_a_refused_pay_request_can_be_asked_again_with_another_structure()
    {
        var (c, hr, payroll) = await AcceptedAsync();
        var first = await StructureAsync(_h, c, "First");
        var second = await StructureAsync(_h, c, "Second", approval: true);
        var hired = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, first), Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        var employment = hired.Json.GetProperty("employmentId").GetGuid();
        const string Waiting = "select id from iam.maker_checker_requests where action_type = 'hrm.compensation.change' and subject_id = $1 and status = 'pending'";
        var rejected = await _h.PostAsync(payroll, $"/api/iam/maker-checker-requests/{await _h.ScalarAsync<Guid>(Waiting, Ct, employment)}/reject", new { reason = "Use the second one" }, Ct);
        Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
        Assert.Equal("failed", await StateAsync(hr, c.Offer));

        var again = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/compensation", new { structureId = second, rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.True(again.Status == HttpStatusCode.Accepted, again.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(payroll, $"/api/iam/maker-checker-requests/{await _h.ScalarAsync<Guid>(Waiting, Ct, employment)}/approve", new { reason = "ok" }, Ct)).Status);
        Assert.Equal(second, await _h.ScalarAsync<Guid>("select structure_id from hrm.compensation_assignments where employment_id = $1", Ct, employment));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/compensation", new { structureId = second, rowVersion = await VersionAsync(_h, c.Offer) }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_11_FR_HRM_EMP_02_G15_the_whole_hire_form_is_taken_over_and_nothing_that_was_not_confirmed()
    {
        var (c, hr, payroll) = await AcceptedAsync();
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.ExecAsync(o, "update hrm.candidates set phone = '+923001234567', city = 'Lahore', national_id_kind = 'cnic', national_id_last4 = '4321', profile = '{\"education\":[\"BSc Accounting\"],\"experience\":[\"Clerk, 3 years\"],\"skills\":[\"Excel\"]}'::jsonb where id = $1", Ct, c.Candidate);
        }

        var structure = await StructureAsync(_h, c);
        var group = await _h.PostAsync(payroll, "/api/hrm/pay-groups", new { companyId = c.Rig.Company, code = "PG" + Guid.NewGuid().ToString("N")[..6], nameI18n = new { en = "Group", ur = "گروپ" }, frequency = "monthly", taxYearStartMonth = 1, cutOffDay = 25, paymentDay = 28 }, Ct);
        Assert.True(group.Status == HttpStatusCode.Created, group.Body);
        var prefill = (await _h.GetAsync(hr, $"{Staff}/offers/{c.Offer}/hire", Ct)).Json;
        Assert.Equal("Lahore", prefill.GetProperty("city").GetString());
        Web.WebAnswers.Same("offer-hire-outside", prefill); // the page is tested with this very answer (R-3580)
        Assert.Equal("BSc Accounting", prefill.GetProperty("profile").GetProperty("education")[0].GetString());
        Assert.Contains(prefill.GetProperty("hire").GetProperty("contacts").EnumerateArray(), x => x.GetProperty("value").GetString() == "+923001234567");

        var number = "N" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var cnic = Cnic();
        var hired = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", new
        {
            hire = new
            {
                person = new
                {
                    firstName = "Ayesha", lastName = "Khan " + number, gender = "female", dateOfBirth = "1994-03-12", fatherOrSpouseName = "Imran Khan",
                    identifiers = new[] { new { kind = "cnic", countryCode = "PK", value = cnic } },
                    contacts = new[] { new { kind = "mobile", value = "+923001234567", isPrimary = true } },
                    qualifications = new[] { new { kind = "education", title = "BSc Accounting" } },
                },
                employeeType = "permanent", employeeNo = number,
                assignment = new { branchId = c.Rig.Place.Branch, managerEmploymentId = c.Rig.First.Employment, payGroupId = group.Json.GetProperty("id").GetGuid() },
            },
            structureId = structure, rowVersion = await VersionAsync(_h, c.Offer),
        }, Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        var employment = hired.Json.GetProperty("employmentId").GetGuid();
        Assert.Equal(number, await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment));
        Assert.Equal(c.Rig.First.Employment, await _h.ScalarAsync<Guid>("select manager_employment_id from hrm.employment_assignments where employment_id = $1", Ct, employment));
        Assert.Equal(group.Json.GetProperty("id").GetGuid(), await _h.ScalarAsync<Guid>("select pay_group_id from hrm.employment_assignments where employment_id = $1", Ct, employment));
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
        Assert.Equal("BSc Accounting", await _h.ScalarAsync<string>("select string_agg(title, '|') from hrm.person_qualifications where person_id = $1", Ct, person)); // the experience was not ticked
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from hrm.person_identifiers where person_id = $1", Ct, person));
        Assert.Equal(new DateOnly(1994, 3, 12), await _h.ScalarAsync<DateOnly>("select date_of_birth from hrm.persons where id = $1", Ct, person));
    }

    [Fact]
    public async Task FR_XM_28_FR_HRM_REC_15_G15_an_own_employee_who_accepts_is_moved_and_never_hired_a_second_time()
    {
        var (c, hr, payroll) = await AcceptedAsync();
        var own = c.Rig.First.Employment;
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.ExecAsync(o, "update hrm.candidates set employment_id = $1 where id = $2", Ct, own, c.Candidate);
        }

        var structure = await StructureAsync(_h, c);
        var prefill = (await _h.GetAsync(hr, $"{Staff}/offers/{c.Offer}/hire", Ct)).Json.GetProperty("own");
        Assert.Equal(own, prefill.GetProperty("employmentId").GetGuid());
        Assert.True(prefill.GetProperty("current").GetBoolean() && prefill.GetProperty("sameCompany").GetBoolean());
        var people = await _h.ScalarAsync<int>("select count(*)::int from hrm.persons", Ct);
        var second = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, structure), Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.offer.internal_candidate"), (second.Status, second.Json.GetProperty("title").GetString()));

        var moved = await _h.PostAsync(hr, $"{Staff}/offers/{c.Offer}/hire", await BodyAsync(c, structure, new { kind = "promotion", reasonCode = "vacancy" }), Ct);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        Assert.Equal(own, moved.Json.GetProperty("employmentId").GetGuid());
        Assert.Equal(people, await _h.ScalarAsync<int>("select count(*)::int from hrm.persons", Ct));
        // A promotion waits for its own approval in this company, as one recorded on the employee's page does; the answer says so.
        Assert.Equal("pending_approval", moved.Json.GetProperty("move").GetString());
        Assert.Equal("Accounts officer", await _h.ScalarAsync<string>("select changes->'assignment'->>'title' from hrm.employment_events where employment_id = $1 and kind = 'promotion' and status = 'pending_approval'", Ct, own));
        Assert.Equal(await _h.ScalarAsync<DateOnly>("select start_date from hrm.offers where id = $1", Ct, c.Offer), await _h.ScalarAsync<DateOnly>("select effective_date from hrm.employment_events where employment_id = $1 and kind = 'promotion'", Ct, own));
        Assert.True(await _h.ScalarAsync<bool>("select is_move from hrm.requisition_hires where offer_id = $1", Ct, c.Offer));
        Assert.Equal("hired", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, c.Application));

        // The pay is approved after the promotion, never before it (R-3572).
        Assert.Equal("waiting_for_move", moved.Json.GetProperty("compensation").GetString());
        await DecideMoveAsync(own, "approve");
        Assert.Equal(HttpStatusCode.OK, (await PayAsync(payroll, own, "approve")).Status);
        Assert.Equal("assigned", await StateAsync(hr, c.Offer));
    }
}
