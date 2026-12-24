#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;

namespace Erp.IntegrationTests.Separations;

/// <summary>A person with a line manager in a company whose offboarding checklist asks for an exit form, an exit interview and a handover (slice S1.71c).</summary>
internal sealed record ExitPerson(ReportOrg Org, Guid Manager, Guid Employment, Guid User);

/// <summary>The same person after the manager and HR accepted the resignation.</summary>
internal sealed record ExitLeaver(ReportOrg Org, Guid Manager, Guid Employment, Guid User, Guid Separation);

/// <summary>Sets up leavers for the tests of slice S1.71c. <b>Every name, day and text here is FICTIONAL and for tests only.</b></summary>
internal sealed class ExitRig(AccessHarness h)
{
    private readonly AccessHarness _h = h;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public async Task<string> FormAsync(ReportOrg o)
    {
        var form = await _h.PostAsync(o.Hr, "/api/hrm/forms", new { companyId = o.Company, code = Code("EX"), nameI18n = new { en = "Exit form", ur = "رخصتی فارم" }, purpose = "custom" }, Ct);
        Assert.True(form.Status == HttpStatusCode.Created, form.Body);
        var id = form.Json.GetProperty("id").GetGuid();
        var draft = (await _h.GetAsync(o.Hr, $"/api/hrm/forms/{id}/detail", Ct)).Json.GetProperty("versions").EnumerateArray().Single();
        var version = draft.GetProperty("id").GetGuid();
        var schema = new
        {
            blocks = new object[]
            {
                // Open to every role on purpose: the exit context, not only the form's own sections, keeps the manager out.
                new { id = "s_all", kind = "section", label = new { en = "Leaving", ur = "رخصتی" }, access = new[] { "employee", "manager", "hr" } },
                new { id = "why", kind = "long_text", label = new { en = "Why are you leaving?", ur = "آپ کیوں جا رہے ہیں؟" }, mandatory = true },
            },
        };
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(o.Hr, $"/api/hrm/form-versions/{version}/schema", new { schema, rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Hr, $"/api/hrm/form-versions/{version}/publish", null, Ct)).Status);
        return await _h.ScalarAsync<string>("select code from hrm.form_definitions where id = $1", Ct, id);
    }

    public async Task<ExitPerson> PersonAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var form = await FormAsync(o);
        var template = await _h.PostAsync(o.Hr, "/api/hrm/checklist-setup/templates", new
        {
            companyId = o.Company, code = Code("OF"), kind = "offboarding", name = new { en = "Offboarding", ur = "آف بورڈنگ" }, appliesRule = new { conditions = Array.Empty<object>() }, seq = 1,
            items = new object[]
            {
                new { title = new { en = "Exit form", ur = "رخصتی فارم" }, ownerKind = "employee", dueOffsetDays = -2, isClearance = false, actionKind = "form", actionRef = form },
                new { title = new { en = "Exit interview", ur = "رخصتی انٹرویو" }, ownerKind = "employee", dueOffsetDays = -1, isClearance = false, actionKind = "check_in" },
                new { title = new { en = "Hand over the files" }, ownerKind = "employee", dueOffsetDays = 0, isClearance = true },
            },
        }, Ct);
        Assert.True(template.Status == HttpStatusCode.Created, template.Body);
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (employment, user) = await o.HireAsync("employee", managerEmployment);
        return new ExitPerson(o, manager, employment, user);
    }

    /// <summary>A person who resigned, accepted by their manager and HR.</summary>
    public async Task<ExitLeaver> LeaverAsync()
    {
        var person = await PersonAsync();
        var o = person.Org;
        var sent = await _h.PostAsync(person.User, "/api/hrm/separations", new { requestedLastDay = Iso(o.Today.AddDays(20)), exitReasonCode = "relocation" }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var separation = sent.Json.GetProperty("id").GetGuid();
        await ApproveAsync(person, separation);
        return new ExitLeaver(o, person.Manager, person.Employment, person.User, separation);
    }

    /// <summary>The manager and then HR accept the resignation.</summary>
    public async Task ApproveAsync(ExitPerson person, Guid separation)
    {
        foreach (var approver in new[] { person.Manager, person.Org.Approver })
        {
            var task = await _h.ScalarAsync<Guid>("""
                select t.id from wf.workflow_tasks t join hrm.separations s on s.workflow_instance_id = t.instance_id
                where s.id = $1 and t.status = 'pending' order by t.created_at desc limit 1
                """, Ct, separation);
            var done = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
            Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        }
    }
}
