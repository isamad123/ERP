using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// The files of a record follow the field rules of the role that opens them (slice S1.84a, R-2280; R-2002; FR-KRN-DOC-01, FR-KRN-IAM-13, GHR-02): a role that masks personal and hides restricted
/// fields got the whole file (a medical bill, a certificate, an ID card) through a reading right. Every owner the architecture test <c>AttachmentOwnerTests</c> puts under the field rules is tried
/// here through the real file API, the real access engine and a real PostgreSQL, with the shipped auditor, with an auditor who is also an employee and with a customer's own roles.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class FileOwnerRuleTests(TenancyFixture fx) : IAsyncLifetime
{
    /// <summary>One kind of record with files: its table, the column whose value is the owner id, the rights a reader needs, the field an exception names and the column that makes it a person's own.</summary>
    private sealed record Owner(string Type, string Table, string[] Rights, (string Resource, string Field) Opens, string? OwnColumn = "employment_id", string OwnerColumn = "id", Dictionary<string, object?>? Values = null);

    private static readonly Owner[] Owners =
    [
        new("hrm.benefit_claims", "hrm.benefit_claims", ["hrm.benefit_claims.read", "hrm.benefit_enrollments.read"], ("hrm.benefit_claims", "file_ids"), null),
        new("hrm.leave_requests", "hrm.leave_requests", ["hrm.leave_requests.read"], ("hrm.leave_requests", "file_ids")),
        new("hrm.attendance_exceptions", "hrm.attendance_exceptions", ["hrm.attendance_exceptions.read"], ("hrm.attendance_exceptions", "file_ids"), Values: new() { ["event_id"] = Guid.CreateVersion7(), ["event_date"] = new DateOnly(2026, 1, 15), ["kind"] = "outside_fence" }),
        new("hrm.regularization_requests", "hrm.regularization_requests", ["hrm.regularization_requests.read"], ("hrm.regularization_requests", "file_ids")),
        new("hrm.duty_requests", "hrm.duty_requests", ["hrm.duty_requests.read"], ("hrm.duty_requests", "file_ids")),
        new("hrm.tax_declarations", "hrm.tax_declarations", ["hrm.tax_declarations.read"], ("hrm.tax_declarations", "class:personal")),
        new("hrm.tax_elections", "hrm.tax_elections", ["hrm.tax_elections.read"], ("hrm.tax_elections", "file_ids"), null, "employment_id"),
        new("hrm.previous_employer_income", "hrm.previous_employer_income", ["hrm.previous_employer_income.read"], ("hrm.previous_employer_income", "file_id"), null, "employment_id"),
        new("hrm.statutory_returns", "hrm.statutory_returns", ["hrm.statutory_returns.read"], ("hrm.statutory_returns", "file_id"), null, Values: new() { ["employment_id"] = null }),
        new("hrm.checklist_items", "hrm.checklist_items", ["hrm.checklists.read"], ("hrm.checklists", "class:personal"), null),
        new("hrm.goals", "hrm.goals", ["hrm.goals.read"], ("hrm.goals", "class:personal"), "owner_employment_id"),
        new("hrm.learning_uploads", "hrm.learning_records", ["hrm.learning_records.read"], ("hrm.learning_records", "certificate_file_id"), "employment_id", "employment_id"),
        new("hrm.id_cards", "hrm.id_cards", ["hrm.id_cards.read"], ("hrm.id_cards", "file_id"), null),
        new("hrm.person_photos", "hrm.persons", ["hrm.persons.read"], ("hrm.persons", "photo_file_id"), null),
        new("hrm.applications", "hrm.applications", ["hrm.applications.read", "hrm.candidates.read"], ("hrm.applications", "class:personal"), null),
        new("hrm.assessments", "hrm.assessments", ["hrm.assessments.read", "hrm.applications.read"], ("hrm.assessments", "class:personal"), null),
        new("hrm.reference_checks", "hrm.reference_checks", ["hrm.reference_checks.read_result", "hrm.applications.manage"], ("hrm.reference_checks", "class:restricted"), null),
        new("hrm.parallel_runs", "hrm.parallel_runs", ["hrm.parallel_runs.read"], ("hrm.parallel_runs", "file_id"), null),
    ];

    private static readonly (string, string, string)[] Masks = [("*", "class:salary", "read_only"), ("*", "class:personal", "masked"), ("*", "class:restricted", "hidden")];

    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> OwnerTypes => [.. Owners.Select(o => o.Type)];

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> ReaderAsync(string[] rights, params (string, string, string)[] rules)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, rights, [("*", "all")], rules), null, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    /// <summary>A clean stored file of the record (only its row: the list is asked, never the content).</summary>
    private async Task<Guid> FileAsync(string type, Guid owner, Guid company, bool sensitive) =>
        (Guid)(await _h.RowAsync("doc.files", company, new Dictionary<string, object?>
        {
            ["owner_type"] = type, ["owner_id"] = owner, ["status"] = "clean", ["is_sensitive"] = sensitive, ["previous_file_id"] = null, ["archived_at"] = null, ["legal_hold"] = false, ["legal_hold_reason"] = null,
        }, Ct))["id"]!;

    private async Task<(HttpStatusCode Status, List<Guid> Files)> FilesAsync(Guid user, string type, Guid owner)
    {
        var answer = await _h.GetAsync(user, $"/api/doc/attachments?ownerType={type}&ownerId={owner}", Ct);
        var items = answer.Status != HttpStatusCode.OK ? [] : (answer.Json.ValueKind == JsonValueKind.Array ? answer.Json : answer.Json.GetProperty("items")).EnumerateArray().Select(f => f.GetProperty("id").GetGuid()).ToList();
        return (answer.Status, items);
    }

    [Theory]
    [MemberData(nameof(OwnerTypes))]
    public async Task R2002_FR_KRN_DOC_01_IAM_13_S184a_a_role_that_masks_personal_and_hides_restricted_fields_opens_no_file_through_a_reading_right(string type)
    {
        var o = Owners.Single(x => x.Type == type);
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (someone, _) = await org.HireAsync();
        var values = new Dictionary<string, object?>(o.Values ?? []);
        if (o.OwnColumn is { } column || o.OwnerColumn == "employment_id")
        {
            values[o.OwnColumn ?? o.OwnerColumn] = someone;
        }

        var row = await _h.RowAsync(o.Table, org.Company, values, Ct);
        var owner = (Guid)row[o.OwnerColumn]!;
        var file = await FileAsync(type, owner, org.Company, sensitive: type is not "hrm.person_photos"); // a photo is never one

        var opened = type == "hrm.leave_requests" ? [] : new[] { file }; // a paper of a leave request is for no mere reader at all (S1.32b; every one is sensitive since S1.84b, R-2295)

        // The same rights without the masks open the file: what is refused below is refused by the field rules.
        var open = await FilesAsync(await ReaderAsync(o.Rights, ("*", "class:salary", "read_only")), type, owner);
        Assert.Equal(HttpStatusCode.OK, open.Status);
        Assert.Equal(opened, open.Files);

        Assert.Equal(HttpStatusCode.NotFound, (await FilesAsync(await ReaderAsync(o.Rights, Masks), type, owner)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await FilesAsync(await _h.UserAsync(Ct, null, "auditor"), type, owner)).Status);

        // An administrator gives the files back with one rule that names them.
        var given = await FilesAsync(await ReaderAsync(o.Rights, [.. Masks, (o.Opens.Resource, o.Opens.Field, "read_only")]), type, owner);
        Assert.Equal(HttpStatusCode.OK, given.Status);
        Assert.Equal(opened, given.Files);

        // An auditor who is also an employee: each role is judged by itself, so the employee role, which has no such rule but covers one's own records only, opens nobody else's file.
        var (auditor, auditorUser) = await org.HireAsync("auditor");
        await _h.AssignAsync(auditorUser, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await FilesAsync(auditorUser, type, owner)).Status);
        if (o.OwnColumn is { } own)
        {
            var mine = await _h.RowAsync(o.Table, org.Company, new Dictionary<string, object?>(values) { [own] = auditor }, Ct);
            Assert.Equal(HttpStatusCode.OK, (await FilesAsync(auditorUser, type, (Guid)mine[o.OwnerColumn]!)).Status);
        }
    }

    /// <summary>The requests one person may make for another: their files, the right to make one and the column that names the employment (a benefit claim names it through its enrolment).</summary>
    public static TheoryData<string, string> Requested => new()
    {
        { "hrm.regularization_requests", "hrm.regularization_requests.create" }, { "hrm.duty_requests", "hrm.duty_requests.create" }, { "hrm.leave_requests", "hrm.leave_requests.create" },
        { "hrm.benefit_claims", "hrm.benefit_claims.create" }, { "hrm.expense_claims", "hrm.expense_claims.create" },
    };

    [Theory]
    [MemberData(nameof(Requested))]
    public async Task X3_FR_KRN_DOC_01_the_files_of_a_request_made_for_somebody_else_are_the_maker_s_while_it_waits_and_they_could_still_make_it(string type, string right)
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var elsewhere = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (first, person) = await org.HireAsync();
        var (second, _) = await elsewhere.HireAsync(); // the same person's second employment, in another company and without a sign-in of its own
        await _h.ExecAsync("update hrm.employments set is_primary = false, user_ref = null, person_id = (select person_id from hrm.employments where id = $1) where id = $2", Ct, first, second);
        string[] reads = type switch { "hrm.leave_requests" => ["hrm.leave_requests.read"], "hrm.benefit_claims" => ["hrm.benefit_enrollments.read", "hrm.benefit_claims.read"], _ => [] };
        var maker = await ReaderAsync([right, .. reads], Masks); // may make such a request for everybody; reading opens no file to them
        var former = await ReaderAsync(["hrm.employments.read"]); // made one while they could

        async Task<(Guid Row, Guid File)> RequestAsync(Guid creator, string status)
        {
            var values = new Dictionary<string, object?> { ["created_by"] = creator, ["status"] = status };
            if (type == "hrm.benefit_claims")
            {
                values["enrollment_id"] = (await _h.RowAsync("hrm.benefit_enrollments", elsewhere.Company, new Dictionary<string, object?> { ["employment_id"] = second }, Ct))["id"];
            }
            else
            {
                values["employment_id"] = second;
            }

            if (type == "hrm.benefit_claims")
            {
                values["status"] = "submitted"; // the database takes a new claim only undecided (G8)
            }

            var row = (Guid)(await _h.RowAsync(type, elsewhere.Company, values, Ct))["id"]!;
            if (type == "hrm.benefit_claims" && status != "submitted")
            {
                await _h.ExecAsync("update hrm.benefit_claims set status = $2, decided_by = $3, decided_at = now(), decision_reason = 'TEST' where id = $1", Ct, row, status, org.Approver);
            }

            var file = await FileAsync(type, row, elsewhere.Company, sensitive: true);
            await _h.ExecAsync("update doc.files set created_by = $2 where id = $1", Ct, file, creator);
            return (row, file);
        }

        var waiting = await RequestAsync(maker, "submitted");
        Assert.Equal([waiting.File], (await FilesAsync(maker, type, waiting.Row)).Files);
        Assert.Equal([waiting.File], (await FilesAsync(person, type, waiting.Row)).Files); // theirs, whichever employment it is for
        var decided = await RequestAsync(maker, "rejected");
        Assert.Equal(HttpStatusCode.NotFound, (await FilesAsync(maker, type, decided.Row)).Status);
        Assert.Equal([decided.File], (await FilesAsync(person, type, decided.Row)).Files);
        var left = await RequestAsync(former, "submitted");
        Assert.Equal(HttpStatusCode.NotFound, (await FilesAsync(former, type, left.Row)).Status);

        // A paper is taken away by the person who added it and by nobody else.
        foreach (var (user, file) in new[] { (person, waiting.File), (former, left.File), (maker, decided.File) })
        {
            Assert.NotEqual(HttpStatusCode.NoContent, (await _h.DeleteAsync(user, $"/api/doc/attachments/{file}", Ct)).Status);
            Assert.Equal("clean", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, file));
        }
    }

    [Fact]
    public async Task R2295_FR_HRM_EXP_02_GHR_06_a_receipt_counts_as_sensitive_whoever_uploaded_it_and_whenever()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, managerUser) = await org.HireAsync("line_manager");
        var manager = await _h.ScalarAsync<Guid>("select id from hrm.employments where user_ref = $1", Ct, managerUser);
        var (member, _) = await org.HireAsync(manager: manager);
        var claim = (Guid)(await _h.RowAsync("hrm.expense_claims", org.Company, new Dictionary<string, object?> { ["employment_id"] = member, ["status"] = "approved" }, Ct))["id"]!;
        var receipt = await FileAsync("hrm.expense_claims", claim, org.Company, sensitive: false); // as the browser stored it: nobody marked it
        var medical = await FileAsync("hrm.expense_claims", claim, org.Company, sensitive: true);

        Assert.Empty((await FilesAsync(await _h.UserAsync(Ct, null, "auditor"), "hrm.expense_claims", claim)).Files);
        Assert.Equal(2, (await FilesAsync(await ReaderAsync(["hrm.expense_claims.read"], [.. Masks, ("hrm.expense_claims", "class:personal", "read_only")]), "hrm.expense_claims", claim)).Files.Count); // one rule gives them back
        foreach (var user in new[] { managerUser, org.Hr, await _h.UserAsync(Ct, null, "payroll_officer") })
        {
            Assert.Equal(new[] { receipt, medical }.Order(), (await FilesAsync(user, "hrm.expense_claims", claim)).Files.Order());
        }
    }

    [Fact]
    public async Task R2002_FR_HRM_ROL_02_S184a_line_manager_hr_and_payroll_keep_the_files_their_work_needs()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (manager, managerUser) = await org.HireAsync("line_manager");
        var (member, _) = await org.HireAsync(manager: manager);

        // The line manager: leave papers while deciding only (they stay with the parties, the approver and HR, S1.32b, R-2295), proofs of attendance requests, goals and learning, handover evidence.
        var leave = (Guid)(await _h.RowAsync("hrm.leave_requests", org.Company, new Dictionary<string, object?> { ["employment_id"] = member, ["status"] = "approved" }, Ct))["id"]!;
        var ordinary = await FileAsync("hrm.leave_requests", leave, org.Company, sensitive: false);
        var certificate = await FileAsync("hrm.leave_requests", leave, org.Company, sensitive: true);
        Assert.Empty((await FilesAsync(managerUser, "hrm.leave_requests", leave)).Files);
        Assert.Equal(new[] { ordinary, certificate }.Order(), (await FilesAsync(org.Hr, "hrm.leave_requests", leave)).Files.Order());
        foreach (var (type, table, column, ownerColumn) in new[]
                 {
                     ("hrm.regularization_requests", "hrm.regularization_requests", "employment_id", "id"), ("hrm.duty_requests", "hrm.duty_requests", "employment_id", "id"),
                     ("hrm.goals", "hrm.goals", "owner_employment_id", "id"), ("hrm.learning_uploads", "hrm.learning_records", "employment_id", "employment_id"),
                 })
        {
            var id = (Guid)(await _h.RowAsync(table, org.Company, new Dictionary<string, object?> { [column] = member }, Ct))[ownerColumn]!;
            var file = await FileAsync(type, id, org.Company, sensitive: true);
            Assert.Equal([file], (await FilesAsync(managerUser, type, id)).Files);
            Assert.Equal([file], (await FilesAsync(org.Hr, type, id)).Files);
        }

        var checklist = (Guid)(await _h.RowAsync("hrm.checklists", org.Company, new Dictionary<string, object?> { ["employment_id"] = member }, Ct))["id"]!;
        var item = (Guid)(await _h.RowAsync("hrm.checklist_items", org.Company, new Dictionary<string, object?> { ["checklist_id"] = checklist }, Ct))["id"]!;
        var evidence = await FileAsync("hrm.checklist_items", item, org.Company, sensitive: true);
        Assert.Equal([evidence], (await FilesAsync(managerUser, "hrm.checklist_items", item)).Files);

        // Who decides keeps the file although their role masks: the right to decide claims, to verify declarations, to sign off a comparison.
        foreach (var (type, rights) in new[]
                 {
                     ("hrm.benefit_claims", new[] { "hrm.benefit_claims.read", "hrm.benefit_enrollments.read", "hrm.benefit_claims.decide" }), ("hrm.tax_declarations", ["hrm.tax_declarations.read", "hrm.pay.tax.verify"]),
                     ("hrm.parallel_runs", ["hrm.parallel_runs.read", "hrm.parallel_runs.signoff"]), ("hrm.attendance_exceptions", ["hrm.attendance_exceptions.read", "hrm.attendance_exceptions.decide"]),
                 })
        {
            var o = Owners.Single(x => x.Type == type);
            var id = (Guid)(await _h.RowAsync(o.Table, org.Company, o.Values, Ct))["id"]!;
            var file = await FileAsync(type, id, org.Company, sensitive: true);
            Assert.Equal([file], (await FilesAsync(await ReaderAsync(rights, Masks), type, id)).Files);
        }

        // HR decides claims and opens the bills. Payroll pays what HR approved and needs none of them (G8, R-3315).
        var claim = (Guid)(await _h.RowAsync("hrm.benefit_claims", org.Company, null, Ct))["id"]!;
        var bill = await FileAsync("hrm.benefit_claims", claim, org.Company, sensitive: true);
        Assert.Equal([bill], (await FilesAsync(await _h.UserAsync(Ct, null, "hr_admin"), "hrm.benefit_claims", claim)).Files);
        foreach (var role in new[] { "payroll_officer", "payroll_manager" })
        {
            Assert.DoesNotContain(bill, (await FilesAsync(await _h.UserAsync(Ct, null, role), "hrm.benefit_claims", claim)).Files);
        }
    }

    [Theory]
    [InlineData("hr_admin", "hrm.attendance_exceptions")]
    [InlineData("hr_admin", "hrm.benefit_claims")]
    [InlineData("payroll_officer", "hrm.tax_declarations")]
    [InlineData("payroll_manager", "hrm.tax_elections")]
    [InlineData("payroll_officer", "hrm.previous_employer_income")]
    [InlineData("payroll_manager", "hrm.previous_employer_income")]
    [InlineData("payroll_approver", "hrm.parallel_runs")]
    public async Task Review_S184_M1_FR_KRN_IAM_12_a_right_to_decide_or_record_in_one_company_opens_no_file_of_another(string role, string type)
    {
        var o = Owners.Single(x => x.Type == type);
        var (mine, other) = (await ReportOrg.CreateAsync(_h, withPolicy: false), await ReportOrg.CreateAsync(_h, withPolicy: false));
        var user = await _h.UserAsync(Ct, null, "auditor");
        await _h.AssignAsync(user, await _h.RoleIdAsync(role, Ct), mine.Company, _h.Today.AddDays(-1), null, Ct);
        foreach (var (org, opens) in new[] { (mine, true), (other, false) })
        {
            var values = new Dictionary<string, object?>(o.Values ?? []);
            if (o.OwnerColumn == "employment_id")
            {
                values["employment_id"] = (await org.HireAsync()).Employment;
            }

            var owner = (Guid)(await _h.RowAsync(o.Table, org.Company, values, Ct))[o.OwnerColumn]!;
            var file = await FileAsync(type, owner, org.Company, sensitive: true);
            var answer = await FilesAsync(user, type, owner);
            Assert.Equal(opens ? HttpStatusCode.OK : HttpStatusCode.NotFound, answer.Status);
            Assert.Equal(opens ? [file] : [], answer.Files);
        }
    }

    [Fact]
    public async Task Review_S184_O1_FR_KRN_IAM_12_nobody_decides_or_pays_a_benefit_claim_of_a_company_where_they_hold_no_such_right()
    {
        var (mine, other) = (await _h.CompanyAsync(Ct), await _h.CompanyAsync(Ct));
        var user = await _h.UserAsync(Ct, null, "auditor");
        await _h.AssignAsync(user, await _h.RoleIdAsync("hr_admin", Ct), mine, _h.Today.AddDays(-1), null, Ct);
        async Task<Guid> ClaimAsync(Guid company, string status)
        {
            // A claim starts as submitted and is decided afterwards, as the database demands (G8, R-3546).
            var id = (Guid)(await _h.RowAsync("hrm.benefit_claims", company, new Dictionary<string, object?> { ["status"] = "submitted", ["amount_claimed"] = 1m, ["amount_approved"] = null }, Ct))["id"]!;
            return status == "submitted" ? id : await _h.ScalarAsync<Guid>("update hrm.benefit_claims set status = $2, amount_approved = 1 where id = $1 returning id", Ct, id, status);
        }

        var (theirs, approved, own) = (await ClaimAsync(other, "submitted"), await ClaimAsync(other, "approved"), await ClaimAsync(mine, "submitted"));

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, $"/api/hrm/comp/benefit-claims/{theirs}/decide", new { decision = "reject", reason = "TEST" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, $"/api/hrm/comp/benefit-claims/{approved}/paid", new { }, Ct)).Status);
        Assert.Equal("submitted", await _h.ScalarAsync<string>("select status from hrm.benefit_claims where id = $1", Ct, theirs));
        Assert.Equal("approved", await _h.ScalarAsync<string>("select status from hrm.benefit_claims where id = $1", Ct, approved));
        var decided = await _h.PostAsync(user, $"/api/hrm/comp/benefit-claims/{own}/decide", new { decision = "reject", reason = "TEST" }, Ct);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
    }

    [Fact]
    public async Task Review_S184_M2_FR_ADM_ROL_03_nobody_opens_the_files_of_a_record_for_others_when_they_are_closed_to_them()
    {
        string[] rights = ["hrm.benefit_claims.read", "hrm.tax_declarations.read", "hrm.persons.read"];
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await _h.AssignAsync(admin, await _h.RoleAsync(Ct, rights, [("*", "all")], Masks), null, _h.Today.AddDays(-1), null, Ct);
        var role = await _h.RoleAsync(Ct, rights, [("*", "all")], Masks);
        foreach (var (resource, field) in new[]
                 {
                     ("hrm.benefit_claims", "file_ids"), ("hrm.benefit_claims", "class:restricted"), ("hrm.tax_declarations", "class:personal"), ("hrm.tax_declarations", "files"),
                     ("hrm.persons", "photo_file_id"), ("hrm.persons", "date_of_birth"),
                 })
        {
            var answer = await _h.PutAsync(admin, $"/api/iam/roles/{role}/field-policies", new { fields = new[] { new { resource, field, access = "read_only" } }, reason = "x" }, Ct);
            Assert.True(answer.Status == HttpStatusCode.Forbidden && answer.Text("title") == "errors.access.cannot_grant_unheld", $"{resource}.{field}: {(int)answer.Status} {answer.Body}");
        }

        // The console says what happens: the auditor's file fields are closed.
        var auditor = await _h.RoleIdAsync("auditor", Ct);
        foreach (var (resource, field) in new[] { ("hrm.benefit_claims", "file_ids"), ("hrm.id_cards", "file_id"), ("hrm.persons", "photo_file_id") })
        {
            var preview = await _h.GetAsync(admin, $"/api/iam/roles/{auditor}/field-preview?resource={resource}", Ct);
            Assert.Equal("hidden", preview.Json.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("field").GetString() == field).GetProperty("access").GetString());
        }
    }

    [Fact]
    public async Task Review_S184_M2_GHR_02_an_auditor_is_not_told_that_a_claim_has_a_medical_paper()
    {
        var company = await _h.CompanyAsync(Ct);
        var paper = Guid.CreateVersion7();
        var claim = (Guid)(await _h.RowAsync("hrm.benefit_claims", company, new Dictionary<string, object?> { ["file_ids"] = new[] { paper } }, Ct))["id"]!;
        foreach (var (user, told) in new[] { (await _h.UserAsync(Ct, null, "auditor"), false), (await _h.UserAsync(Ct, null, "hr_admin"), true) })
        {
            foreach (var path in new[] { $"/api/hrm/benefit-claims/{claim}", $"/api/hrm/comp/benefit-claims?companyId={company}" })
            {
                var answer = await _h.GetAsync(user, path, Ct);
                Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
                Assert.Contains(claim.ToString(), answer.Body, StringComparison.Ordinal);
                Assert.Equal(told, answer.Body.Contains(paper.ToString(), StringComparison.Ordinal));
                Assert.Equal(told, answer.Body.Contains("fileIds", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public async Task Review_S184_L5_an_auditor_checks_ordinary_filings_and_does_not_get_one_marked_sensitive()
    {
        var company = await _h.CompanyAsync(Ct);
        var task = (Guid)(await _h.RowAsync("hrm.compliance_tasks", company, null, Ct))["id"]!;
        var ordinary = await FileAsync("hrm.compliance_tasks", task, company, sensitive: false);
        var people = await FileAsync("hrm.compliance_tasks", task, company, sensitive: true);
        Assert.Equal([ordinary], (await FilesAsync(await _h.UserAsync(Ct, null, "auditor"), "hrm.compliance_tasks", task)).Files);
        foreach (var role in new[] { "payroll_officer", "payroll_manager", "hr_admin" })
        {
            Assert.Equal(new[] { ordinary, people }.Order(), (await FilesAsync(await _h.UserAsync(Ct, null, role), "hrm.compliance_tasks", task)).Files.Order());
        }
    }

    [Fact]
    public async Task Review_S184_L1_a_refused_file_of_a_return_reads_like_an_unknown_one()
    {
        var company = await _h.CompanyAsync(Ct);
        var row = Guid.CreateVersion7();
        var file = await FileAsync("hrm.statutory_returns", row, company, sensitive: true);
        await _h.RowAsync("hrm.statutory_returns", company, new Dictionary<string, object?> { ["id"] = row, ["employment_id"] = null, ["kind"] = "return", ["file_id"] = file }, Ct);
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(auditor, $"/api/hrm/compliance/returns/{row}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(auditor, $"/api/hrm/compliance/returns/{row}/file", Ct)).Status);
    }
}
