#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>Review S1.66d: H1 (an application never adopts another person's candidate row), H2 (an erasure touches only the candidate's own messages), H3 (FR-XM-32: nobody decides their own offer).</summary>
public sealed partial class InternalJobTests
{
    [Fact]
    public async Task FR_HRM_REC_15_an_employee_who_types_a_colleagues_address_never_takes_over_the_colleagues_application()
    {
        var s = await SetUpAsync();
        var url = $"{Me}/internal-jobs/{s.Posting.Posting}/apply";
        var made = await _h.PostAsync(s.Employee, url, Apply(answers: new[] { new { questionId = s.Posting.Question, value = true } }), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var application = made.Json.GetProperty("id").GetGuid();
        var nameBefore = await _h.ScalarAsync<string>("select c.first_name from hrm.candidates c join hrm.applications a on a.candidate_id = c.id where a.id = $1", Ct, application);

        // The colleague records the first employee's address as their own primary personal e-mail, then applies.
        var other = s.Rig.Second;
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, other.Employment);
        await _h.RowAsync("hrm.person_contacts", Guid.Empty, new Dictionary<string, object?> { ["person_id"] = person, ["kind"] = "email_personal", ["value"] = s.Email, ["is_primary"] = true }, Ct);
        var second = await _h.PostAsync(other.User, url, Apply(answers: new[] { new { questionId = s.Posting.Question, value = true } }), Ct);
        Assert.Equal(HttpStatusCode.Conflict, second.Status);

        // Nothing of the first candidate changed, and the colleague sees and can withdraw nothing of it.
        Assert.Equal(nameBefore, await _h.ScalarAsync<string>("select c.first_name from hrm.candidates c join hrm.applications a on a.candidate_id = c.id where a.id = $1", Ct, application));
        Assert.Equal(s.EmployeeEmployment, await _h.ScalarAsync<Guid>("select c.employment_id from hrm.candidates c join hrm.applications a on a.candidate_id = c.id where a.id = $1", Ct, application));
        Assert.Equal(0, (await _h.GetAsync(other.User, $"{Me}/internal-applications", Ct)).Json.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(other.User, $"{Me}/internal-applications/{application}/withdraw", new { }, Ct)).Status);
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, application));
    }

    [Fact]
    public async Task FR_HRM_REC_15_an_outside_candidates_row_is_never_adopted_by_an_employee_with_the_same_address()
    {
        var s = await SetUpAsync();
        var url = $"{Me}/internal-jobs/{s.Posting.Posting}/apply";
        // An outside candidate holds the address (a row with a real address hash and no employment): made by an application, then freed from its employment.
        var first = await _h.PostAsync(s.Employee, url, Apply(answers: new[] { new { questionId = s.Posting.Question, value = true } }), Ct);
        Assert.True(first.Status == HttpStatusCode.Created, first.Body);
        var candidate = await _h.ScalarAsync<Guid>("select candidate_id from hrm.applications where id = $1", Ct, first.Json.GetProperty("id").GetGuid());
        await _h.ExecAsync("update hrm.candidates set employment_id = null, source = 'careers_page' where id = $1", Ct, candidate);
        await _h.ExecAsync("delete from hrm.application_answers where candidate_id = $1", Ct, candidate);
        await _h.ExecAsync("update hrm.applications set status = 'withdrawn' where candidate_id = $1", Ct, candidate);

        var applied = await _h.PostAsync(s.Employee, url, Apply(answers: new[] { new { questionId = s.Posting.Question, value = true } }), Ct);
        Assert.True(applied.Status == HttpStatusCode.Conflict, applied.Body);
        Assert.True(await _h.ScalarAsync<bool>("select employment_id is null from hrm.candidates where id = $1", Ct, candidate));
        Assert.Equal("careers_page", await _h.ScalarAsync<string>("select source from hrm.candidates where id = $1", Ct, candidate));
    }

    [Fact]
    public async Task FR_HRM_REC_15_an_internal_candidates_erasure_leaves_the_employees_other_mail_alone()
    {
        var s = await SetUpAsync();
        var made = await _h.PostAsync(s.Employee, $"{Me}/internal-jobs/{s.Posting.Posting}/apply", Apply(answers: new[] { new { questionId = s.Posting.Question, value = true } }), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var candidate = await _h.ScalarAsync<Guid>("select candidate_id from hrm.applications where id = $1", Ct, made.Json.GetProperty("id").GetGuid());
        var system = await _h.ScalarAsync<Guid>("select id from iam.users limit 1", Ct);
        await _h.ExecAsync("insert into ntf.outbound_messages (id, channel, recipient, payload, attempts, status, event_code, secret, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'email', $1, '{}'::jsonb, 0, 'queued', 'hrm.payslip.available', decode('0102', 'hex'), now(), $2, now(), $2)", Ct, s.Email, system);
        await _h.ExecAsync("insert into ntf.outbound_messages (id, channel, recipient, payload, attempts, status, event_code, secret, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'email', $1, '{}'::jsonb, 1, 'sent', 'hrm.candidate.application_received', decode('0102', 'hex'), now(), $2, now(), $2)", Ct, s.Email, system);

        var erased = await _h.PostAsync(s.Rig.Admin, $"{Staff}/candidates/{candidate}/erase", new { reason = "asked" }, Ct);
        Assert.True(erased.Status == HttpStatusCode.OK, erased.Body);
        // The candidate's own mail is erased, the employee's payslip notice still goes to the employee's address with its secret.
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.payslip.available' and secret is not null", Ct, s.Email));
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from ntf.outbound_messages where recipient = $1 and event_code like 'hrm.candidate.%'", Ct, s.Email));
    }
}
