using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// G26, B117 (R-3926; FR-ADM-ROL-05): an administrator who reads no employee asks what somebody may do with one, named by the employee number. The answer is yes or no with the roles as its reason; it tells nothing of the record, not even
/// whether there is one, and for any other kind of record there is no answer.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ExplainRecordTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;
    private Guid _admin;
    private Guid _company;
    private Guid _employment;
    private string _number = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        _admin = await _h.UserAsync(Ct, null, "tenant_admin");
        _company = await _h.CompanyAsync(Ct);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var hired = await _h.PostAsync(hr, "/api/hrm/employments", EmploymentTestSupport.HireBody(_company, await _h.PlaceAsync(_company, Ct), person), Ct);
        Assert.True(hired.Status is HttpStatusCode.Created or HttpStatusCode.Accepted, hired.Body);
        _employment = await _h.ScalarAsync<Guid>("select id from hrm.employments where company_id = $1", Ct, _company);
        _number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, _employment);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<Answer> AskAsync(Guid by, Guid user, string number, string permission = "hrm.employments.read", Guid? company = null) =>
        _h.GetAsync(by, $"/api/iam/access-explain?userId={user}&permission={permission}&companyId={company ?? _company}&recordNumber={Uri.EscapeDataString(number)}", Ct);

    private async Task<Guid> ReaderAsync(string scope, Guid? company = null)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["hrm.employments.read", "hrm.persons.read"], [("*", scope)]), company, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    [Fact]
    public async Task B117_FR_ADM_ROL_05_the_answer_is_yes_or_no_with_its_reason_and_nothing_of_the_record()
    {
        var (all, own) = (await ReaderAsync("all"), await ReaderAsync("own"));
        foreach (var permission in new[] { "hrm.employments.read", "hrm.persons.read" })
        {
            var yes = await AskAsync(_admin, all, _number, permission);
            Assert.True(yes.Status == HttpStatusCode.OK, yes.Body);
            Assert.True(yes.Json.GetProperty("allowed").GetBoolean());
            Assert.True(Assert.Single(yes.Json.GetProperty("roles").EnumerateArray()).GetProperty("reachesRecord").GetBoolean());
            var no = await AskAsync(_admin, own, _number, permission);
            Assert.False(no.Json.GetProperty("allowed").GetBoolean());
            Assert.Equal("own", no.Json.GetProperty("roles")[0].GetProperty("scope").GetString());
            foreach (var answer in new[] { yes, no })
            {
                Assert.True(answer.Json.GetProperty("unread").GetBoolean());
                Assert.Equal(JsonValueKind.Null, answer.Json.GetProperty("recordId").ValueKind);
                Assert.DoesNotContain(_employment.ToString(), answer.Body, StringComparison.Ordinal);
            }
        }

        WebAnswers.Same("access-by-number", (await AskAsync(_admin, all, _number)).Json, "scope");

        // The engine says the same as the page: who is told "yes" reads the employee, who is told "no" does not.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(all, $"/api/hrm/employments/{_employment}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(own, $"/api/hrm/employments/{_employment}", Ct)).Status);

        // The question is written down, once per question.
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.employments' and entity_id = $2 and 'reach' = any(fields)", Ct, _admin, _employment));

        // Whoever may read the employee gets the record in the answer, as before.
        var both = await _h.UserAsync(Ct, null, "tenant_admin", "hr_admin");
        Assert.Equal(_employment, (await AskAsync(both, all, _number)).Json.GetProperty("recordId").GetGuid());
    }

    [Fact]
    public async Task B117_a_number_that_does_not_exist_is_answered_like_one_that_nobody_reaches()
    {
        var own = await ReaderAsync("own");
        string Shape(Answer a) => a.Body.Replace(_number, "#", StringComparison.Ordinal).Replace("NO-SUCH-1", "#", StringComparison.Ordinal);
        var (known, unknown) = (await AskAsync(_admin, own, _number), await AskAsync(_admin, own, "NO-SUCH-1"));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (known.Status, unknown.Status));
        Assert.Equal(Shape(known), Shape(unknown));
    }

    [Fact]
    public async Task B117_BR_14_no_other_kind_of_record_is_answered_about_and_the_company_must_be_the_askers()
    {
        var all = await ReaderAsync("all");
        foreach (var permission in new[] { "hrm.cases.read", "hrm.separations.read", "hrm.pay_results.read", "hrm.leave_requests.read", "iam.users.read", "wf.workflow_instances.read" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(_admin, all, _number, permission)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(_admin, all, "NO-SUCH-1", permission)).Status);
        }

        // By its id a record still needs to be readable by who asks.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(_admin, $"/api/iam/access-explain?userId={all}&permission=hrm.employments.read&recordId={_employment}", Ct)).Status);

        // An administrator of another company, and somebody without the right to ask.
        var elsewhere = await _h.CompanyAsync(Ct);
        var local = await _h.UserAsync(Ct);
        await _h.AssignAsync(local, await _h.RoleIdAsync("tenant_admin", Ct), elsewhere, _h.Today, null, Ct);
        var theirs = await ReaderAsync("all", elsewhere);
        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(local, theirs, _number)).Status);
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(local, theirs, _number, company: elsewhere)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await AskAsync(all, all, _number)).Status);

        // Half a question.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(_admin, $"/api/iam/access-explain?userId={all}&permission=hrm.employments.read&recordNumber={_number}", Ct)).Status);
    }
}
