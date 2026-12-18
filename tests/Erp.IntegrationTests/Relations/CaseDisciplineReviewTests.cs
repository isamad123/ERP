using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Relations;

/// <summary>
/// The findings of the fresh review of S1.72b (`docs/reviews/S1.72-review.md` part b, dispositions R-1309) through the real API, workflow engine, template service and
/// PostgreSQL: on a two-step type neither decider of the first decision decides the appeal (H1) and an appealed case is not withdrawn (L6); a refused decision never
/// prints as a decided outcome (M1); a case document leaves no row in the kernel's document list and its print is logged only under the restricted case entity (M2).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class CaseDisciplineReviewTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "csr");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private async Task<Guid> NoteOfKindAsync(Guid caseId, string kind) =>
        await _h.ScalarAsync<Guid>("select id from hrm.case_notes where case_id = $1 and kind = $2 order by seq desc limit 1", Ct, caseId, kind);

    /// <summary>The owner proposes the outcome to two deciders, and each approves their own step.</summary>
    private async Task DecideTwoStepsAsync(CaseRig r, Guid caseId, string outcome, Guid first, Guid second)
    {
        var proposed = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{caseId}/decision",
            new { outcome, reasons = "The evidence supports " + outcome + ".", deciderUserId = first, secondDeciderUserId = second }, Ct);
        Assert.True(proposed.Status == HttpStatusCode.OK, proposed.Body);
        var (step1, _) = await r.DecisionTaskAsync(caseId);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(first, $"/api/wf/tasks/{step1}/approve", new { comment = "Agreed" }, Ct)).Status);
        var (step2, _) = await r.DecisionTaskAsync(caseId);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/wf/tasks/{step2}/approve", new { comment = "Agreed" }, Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-ERL-02")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task FR_HRM_ERL_02_FR_XM_32_review_H1_neither_decider_of_a_two_step_decision_decides_its_appeal_and_an_appealed_case_is_not_withdrawn()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.DisciplinaryTypeAsync(secondStep: true));
        (_, var third) = await r.Org.HireAsync("employee");
        (_, var fourth) = await r.Org.HireAsync("employee");
        foreach (var decider in new[] { r.Decider, r.SecondDecider, third, fourth })
        {
            await r.MemberAsync(id, decider, "decider");
        }

        await DecideTwoStepsAsync(r, id, "dismissal", r.Decider, r.SecondDecider);
        Assert.Equal("decided", await _h.ScalarAsync<string>("select status from hrm.cases where id = $1", Ct, id));
        var appeal = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/appeal", new { text = "The penalty is disproportionate." }, Ct);
        Assert.True(appeal.Status == HttpStatusCode.OK, appeal.Body);

        // Review L6: a case under appeal is decided again, never withdrawn with the first decision's outcome.
        Assert.Contains("errors.hrm.case.appealed_no_withdraw", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/withdraw", new { reason = "Drop it." }, Ct)).Body, StringComparison.Ordinal);

        // The first step's decider, as first or second decider of the appeal, is refused; so is the second step's.
        foreach (var (first, second) in new[] { (r.Decider, third), (third, r.Decider), (r.SecondDecider, third), (third, r.SecondDecider) })
        {
            var refused = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision",
                new { outcome = "warning", reasons = "Reduced on appeal.", deciderUserId = first, secondDeciderUserId = second }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.Contains("errors.hrm.case.", refused.Body, StringComparison.Ordinal);
            Assert.True(refused.Body.Contains("appeal_decider_invalid", StringComparison.Ordinal) || refused.Body.Contains("second_decider_invalid", StringComparison.Ordinal), refused.Body);
        }

        // Two people who did not decide before decide the appeal.
        await DecideTwoStepsAsync(r, id, "warning", third, fourth);
        Assert.Equal("warning", await _h.ScalarAsync<string>("select outcome from hrm.cases where id = $1", Ct, id));
    }

    [Trait("Requirement", "FR-HRM-ERL-02")]
    [Trait("Requirement", "BR-14")]
    [Fact]
    public async Task FR_HRM_ERL_02_BR_14_review_M1_M2_a_refused_decision_never_prints_and_a_case_document_is_listed_to_nobody_off_the_team()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.DisciplinaryTypeAsync());
        await r.MemberAsync(id, r.Decider, "decider");
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/stage", new { }, Ct)).Status); // allegation -> show cause
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/stage", new { }, Ct)).Status); // show cause -> decision

        // M1: the decider rejects the proposed dismissal; that decision note cannot be printed as an outcome letter.
        var proposed = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision", new { outcome = "dismissal", reasons = "Serious misconduct.", deciderUserId = r.Decider }, Ct);
        Assert.True(proposed.Status == HttpStatusCode.OK, proposed.Body);
        var (task, _) = await r.DecisionTaskAsync(id);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Decider, $"/api/wf/tasks/{task}/reject", new { comment = "Not proven" }, Ct)).Status);
        var rejected = await NoteOfKindAsync(id, "decision");
        var refused = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/notes/{rejected}/documents", new { template = "case_outcome_letter", language = "en" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Contains("errors.hrm.case.note_not_documentable", refused.Body, StringComparison.Ordinal);

        // An approved decision prints (the control).
        await r.DecideAsync(id, "warning", r.Decider);
        var approved = await NoteOfKindAsync(id, "decision");
        var letter = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/notes/{approved}/documents", new { template = "case_outcome_letter", language = "en" }, Ct);
        Assert.True(letter.Status == HttpStatusCode.Created, letter.Body);
        var file = letter.Json.GetProperty("fileId").GetGuid();

        // M2: no row in the kernel's document list, a neutral file name, and the print logged under the restricted case entity only.
        Assert.Equal(0L, await CountAsync("select count(*) from doc.generated_documents where owner_type = 'hrm.case_notes'"));
        Assert.Equal(1L, await CountAsync("select count(*) from doc.files where id = $1 and file_name like 'document-%' and owner_type = 'hrm.case_notes'", file));
        Assert.Equal(0L, await CountAsync("select count(*) from aud.access_log where entity_type = 'doc.generated_documents' and fields::text like '%respondent.name%'"));
        Assert.True(await CountAsync("select count(*) from aud.access_log where entity_type = 'hrm.case_notes' and entity_id = $1", approved) >= 1);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        foreach (var outsider in new[] { admin, auditor })
        {
            var documents = await _h.GetAsync(outsider, "/api/doc/generated-documents", Ct);
            Assert.True(documents.Status == HttpStatusCode.OK, documents.Body);
            Assert.DoesNotContain(approved.ToString(), documents.Body, StringComparison.OrdinalIgnoreCase);
            var log = await _h.GetAsync(outsider, "/api/aud/access-log", Ct);
            Assert.DoesNotContain(approved.ToString(), log.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("respondent.name", log.Body, StringComparison.Ordinal);
        }
    }
}
