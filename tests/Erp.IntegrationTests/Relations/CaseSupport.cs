#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Npgsql;

namespace Erp.IntegrationTests.Relations;

/// <summary>
/// A company for employee-relations cases (slice S1.72a): the S1.30b company rig, an intake officer holding only the case set-up and intake permissions, an investigator,
/// two deciders and a designated auditor (each with a current employment, so they can sit on a team), a complainant and a respondent under a line manager, and an HR
/// administrator of the baseline role (who holds no case permission and is on no team).
/// </summary>
internal sealed class CaseRig
{
    public const string Cases = "/api/hrm/cases";

    private readonly AccessHarness _h;

    private CaseRig(AccessHarness h, ReportOrg org) => (_h, Org) = (h, org);

    public ReportOrg Org { get; }

    public Guid Intake { get; private set; }

    public Guid Investigator { get; private set; }

    public Guid Decider { get; private set; }

    public Guid SecondDecider { get; private set; }

    public Guid Auditor { get; private set; }

    public Guid Manager { get; private set; }

    public Guid ManagerUser { get; private set; }

    public Guid Complainant { get; private set; }

    public Guid ComplainantUser { get; private set; }

    public Guid Respondent { get; private set; }

    public Guid RespondentUser { get; private set; }

    /// <summary>A user of the baseline role hr_admin, on no case team.</summary>
    public Guid HrAdmin => Org.Approver;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<CaseRig> CreateAsync(AccessHarness h)
    {
        ArgumentNullException.ThrowIfNull(h);
        ReportOrg.AvoidMidnight(h);
        var rig = new CaseRig(h, await ReportOrg.CreateAsync(h, withPolicy: false));
        var intakeRole = await h.RoleAsync(Ct, ["hrm.case_types.manage", "hrm.cases.create"], [("*", "all")]);
        var auditRole = await h.RoleAsync(Ct, ["hrm.cases.audit"], [("*", "all")]);
        (_, rig.Intake) = await rig.Org.HireAsync("employee");
        await h.AssignAsync(rig.Intake, intakeRole, null, h.Today.AddDays(-1), null, Ct);
        (_, rig.Investigator) = await rig.Org.HireAsync("employee");
        (_, rig.Decider) = await rig.Org.HireAsync("employee");
        (_, rig.SecondDecider) = await rig.Org.HireAsync("employee");
        (_, rig.Auditor) = await rig.Org.HireAsync("employee");
        await h.AssignAsync(rig.Auditor, auditRole, null, h.Today.AddDays(-1), null, Ct);
        (rig.Manager, rig.ManagerUser) = await rig.Org.HireAsync("line_manager");
        (rig.Complainant, rig.ComplainantUser) = await rig.Org.HireAsync("employee", rig.Manager);
        (rig.Respondent, rig.RespondentUser) = await rig.Org.HireAsync("employee", rig.Manager);
        return rig;
    }

    /// <summary>A case type made by the intake officer; answers its id.</summary>
    public async Task<Guid> TypeAsync(string kind = "grievance", string confidentiality = "restricted", bool employeeMayRaise = false, Guid[]? intake = null, bool lineManagerSees = false,
        bool secondStep = false, int? firstDeadlineDays = null, string basis = "calendar")
    {
        var code = "c" + Guid.NewGuid().ToString("N")[..10];
        object first = firstDeadlineDays is { } d
            ? new { code = "intake", name = new { en = "Intake", ur = "وصولی" }, deadlineDays = d, deadlineBasis = basis }
            : new { code = "intake", name = new { en = "Intake", ur = "وصولی" } };
        var made = await _h.PostAsync(Intake, "/api/hrm/case-types", new
        {
            companyId = Org.Company, code, name = new { en = "Grievance " + code, ur = "شکایت " + code }, kind, confidentiality,
            stages = new object[]
            {
                first,
                new { code = "investigation", name = new { en = "Investigation", ur = "تفتیش" } },
                new { code = "decision", name = new { en = "Decision", ur = "فیصلہ" }, decision = true },
            },
            outcomes = new object[] { new { code = "upheld", name = new { en = "Upheld", ur = "برقرار" } }, new { code = "not_upheld", name = new { en = "Not upheld", ur = "مسترد" } } },
            routing = new { intake = intake ?? [], lineManagerSees, secondStep },
            employeeMayRaise,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    /// <summary>A case opened by the intake officer, who owns it and declared no conflict; answers its id.</summary>
    public async Task<Guid> OpenAsync(Guid type, string summary = "Repeated shouting at the complainant in the store room.")
    {
        var opened = await _h.PostAsync(Intake, Cases, new
        {
            companyId = Org.Company, typeId = type, complainantEmploymentId = Complainant, respondentEmploymentId = Respondent, summary, declareNoConflict = true,
        }, Ct);
        Assert.True(opened.Status == HttpStatusCode.Created, opened.Body);
        return opened.Json.GetProperty("id").GetGuid();
    }

    /// <summary>Adds a member through the owner and lets them declare no conflict.</summary>
    public async Task MemberAsync(Guid caseId, Guid user, string role, bool declare = true)
    {
        var added = await _h.PostAsync(Intake, $"{Cases}/{caseId}/members", new { userId = user, role }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        if (declare)
        {
            var declared = await _h.PostAsync(user, $"{Cases}/{caseId}/declaration", new { noConflict = true }, Ct);
            Assert.True(declared.Status == HttpStatusCode.OK, declared.Body);
        }
    }

    public Task<Answer> GetAsync(Guid user, Guid caseId, string? purpose = null) =>
        _h.GetAsync(user, $"{Cases}/{caseId}" + (purpose is null ? string.Empty : "?purpose=" + Uri.EscapeDataString(purpose)), Ct);

    public Task<Answer> NoteAsync(Guid user, Guid caseId, string text, string kind = "note", Guid? corrects = null) =>
        _h.PostAsync(user, $"{Cases}/{caseId}/notes", new { kind, text, correctsNoteId = corrects }, Ct);

    /// <summary>
    /// A disciplinary type of S1.72b: allegation, show cause (with the show-cause and hearing templates), a decision stage (decision letter) and an appeal stage; outcomes
    /// warning (proposes a warning), dismissal (proposes a termination) and cleared (proposes nothing). Deadlines are TEST values, never a legal timeline (AS-4).
    /// </summary>
    public async Task<Guid> DisciplinaryTypeAsync(string confidentiality = "restricted", string kind = "disciplinary", Guid[]? intake = null, Guid[]? committee = null,
        bool anonymous = false, bool employeeMayRaise = false, bool secondStep = false)
    {
        var code = "d" + Guid.NewGuid().ToString("N")[..10];
        var made = await _h.PostAsync(Intake, "/api/hrm/case-types", new
        {
            companyId = Org.Company, code, name = new { en = "Discipline " + code, ur = "تادیب " + code }, kind, confidentiality,
            stages = new object[]
            {
                new { code = "allegation", name = new { en = "Allegation", ur = "الزام" } },
                new { code = "show_cause", name = new { en = "Show cause", ur = "وجہ بتاؤ" }, deadlineDays = 7, deadlineBasis = "calendar" },
                new { code = "decision", name = new { en = "Decision", ur = "فیصلہ" }, decision = true },
                new { code = "appeal", name = new { en = "Appeal", ur = "اپیل" }, appeal = true },
            },
            outcomes = new object[]
            {
                new { code = "warning", name = new { en = "Written warning", ur = "تحریری تنبیہ" }, action = "warning" },
                new { code = "dismissal", name = new { en = "Dismissal", ur = "برطرفی" }, action = "termination" },
                new { code = "cleared", name = new { en = "Cleared", ur = "بری" } },
            },
            templates = new Dictionary<string, string[]> { ["show_cause"] = ["case_show_cause", "case_hearing_notice"], ["decision"] = ["case_outcome_letter"] },
            routing = new { intake = intake ?? [], committee = committee ?? [], secondStep },
            employeeMayRaise,
            anonymousAllowed = anonymous,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    /// <summary>The owner proposes an outcome for the named decider (a declared member of role decider), who approves it through the workflow.</summary>
    public async Task DecideAsync(Guid caseId, string outcome, Guid decider)
    {
        var proposed = await _h.PostAsync(Intake, $"{Cases}/{caseId}/decision", new { outcome, reasons = "The evidence supports " + outcome + ".", deciderUserId = decider }, Ct);
        Assert.True(proposed.Status == HttpStatusCode.OK, proposed.Body);
        var (task, _) = await DecisionTaskAsync(caseId);
        var approved = await _h.PostAsync(decider, $"/api/wf/tasks/{task}/approve", new { comment = "Agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    /// <summary>The pending approval task of the case's decision and who holds it.</summary>
    public async Task<(Guid WfTask, Guid? Assignee)> DecisionTaskAsync(Guid caseId)
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        await using var command = new NpgsqlCommand("""
            select t.id, t.assignee_user_id from wf.workflow_tasks t join hrm.cases k on k.workflow_instance_id = t.instance_id
            where k.id = $1 and t.status = 'pending' order by t.created_at desc limit 1
            """, c);
        command.Parameters.Add(new NpgsqlParameter { Value = caseId });
        await using var r = await command.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct), "a pending decision");
        return (r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1));
    }
}
