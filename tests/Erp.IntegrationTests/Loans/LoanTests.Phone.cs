using System.Net;

namespace Erp.IntegrationTests.Loans;

/// <summary>S1.74d with S1.93 (R-2684, R-2841): the right says who sees the amount of a request, the phone check of pay says where.</summary>
public sealed partial class LoanTests
{
    [Fact]
    public async Task R2684_FR_HRM_MSEC_09_MOB_81_an_amount_its_reader_may_see_does_not_reach_a_phone_before_the_check_and_is_named_there()
    {
        const string Amount = "31236";
        await Location.LocationRig.LicenseAsync(fx, _h.Code); // the add-on mobile.apps
        var rig = await RigAsync();
        var staff = await StaffAsync(rig, Today.AddYears(-2));
        var asked = await _h.PostAsync(staff.User, Loans, Ask(await TypeAsync(rig, LoanParameters()), 31_236m, 3, null, rig.Period.Id), Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var loan = asked.Json.GetProperty("id").GetGuid();
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.loans where id = $1", Ct, loan);
        var task = $"/api/wf/tasks/{await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance)}";
        Task<long> LoggedAsync(Guid user) => _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_id = $2 and 'context.principal' = any(fields)", Ct, user, instance);

        // The manager is the person asked. On a phone without the check: the request, no amount anywhere in the answer, the name of what waits and the code the app asks the password for.
        var phone = await _h.PhoneAsync(staff.ManagerUser, Ct);
        var before = await phone.GetAsync(task);
        Assert.True(before.Status == HttpStatusCode.OK, before.Body);
        Assert.DoesNotContain(Amount, before.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"principal\"", before.Body, StringComparison.Ordinal);
        var context = before.Json.GetProperty("context");
        Assert.Equal("errors.iam.step_up.required", context.GetProperty("phoneCheck").GetProperty("error").GetString());
        Assert.Equal("hrm.payslip.view", context.GetProperty("phoneCheck").GetProperty("function").GetString());
        Assert.Equal(["Amount"], context.GetProperty("phoneCheck").GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("en").GetString()));
        Assert.Contains("approve", context.GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(0L, await LoggedAsync(staff.ManagerUser)); // nothing was shown, so nothing is logged

        // The password proven again: the amount is there, and the look is logged. A phone that is not trusted gets it in no case.
        await _h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, phone.Session, _h.Clock.UtcNow);
        var after = await phone.GetAsync(task);
        Assert.Contains(Amount, after.Body, StringComparison.Ordinal);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, after.Json.GetProperty("context").GetProperty("phoneCheck").ValueKind);
        Assert.Equal(1L, await LoggedAsync(staff.ManagerUser));
        await _h.ExecAsync("update iam.devices set trust_state = 'pending' where id = $1", Ct, phone.Device);
        var pending = await phone.GetAsync(task);
        Assert.DoesNotContain(Amount, pending.Body, StringComparison.Ordinal);
        Assert.Equal("errors.iam.device.not_trusted", pending.Json.GetProperty("context").GetProperty("phoneCheck").GetProperty("error").GetString());

        // The applicant typed the amount; on their own phone it is their loan, which asks the check as the page of the loan does. A browser is never asked.
        var page = $"/api/wf/instances/{instance}";
        var own = await _h.PhoneAsync(staff.User, Ct);
        var mine = await own.GetAsync(page);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        Assert.DoesNotContain(Amount, mine.Body, StringComparison.Ordinal);
        await _h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, own.Session, _h.Clock.UtcNow);
        Assert.Contains(Amount, (await own.GetAsync(page)).Body, StringComparison.Ordinal);
        Assert.Contains(Amount, (await _h.GetAsync(staff.User, page, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(Amount, (await _h.GetAsync(staff.ManagerUser, task, Ct)).Body, StringComparison.Ordinal);
    }
}
