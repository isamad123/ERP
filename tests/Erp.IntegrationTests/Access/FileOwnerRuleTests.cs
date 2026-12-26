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
        var file = await FileAsync(type, owner, org.Company, sensitive: type is not ("hrm.person_photos" or "hrm.leave_requests")); // a sensitive leave file is for no mere reader at all (S1.32b), a photo is never one

        // The same rights without the masks open the file: what is refused below is refused by the field rules.
        var open = await FilesAsync(await ReaderAsync(o.Rights, ("*", "class:salary", "read_only")), type, owner);
        Assert.Equal(HttpStatusCode.OK, open.Status);
        Assert.Contains(file, open.Files);

        Assert.Equal(HttpStatusCode.NotFound, (await FilesAsync(await ReaderAsync(o.Rights, Masks), type, owner)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await FilesAsync(await _h.UserAsync(Ct, null, "auditor"), type, owner)).Status);

        // An administrator gives the files back with one rule that names them.
        var given = await FilesAsync(await ReaderAsync(o.Rights, [.. Masks, (o.Opens.Resource, o.Opens.Field, "read_only")]), type, owner);
        Assert.Equal(HttpStatusCode.OK, given.Status);
        Assert.Contains(file, given.Files);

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

    [Fact]
    public async Task R2002_FR_HRM_EXP_02_S184a_an_auditor_checks_ordinary_receipts_and_does_not_get_one_marked_sensitive()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, managerUser) = await org.HireAsync("line_manager");
        var manager = await _h.ScalarAsync<Guid>("select id from hrm.employments where user_ref = $1", Ct, managerUser);
        var (member, _) = await org.HireAsync(manager: manager);
        var claim = (Guid)(await _h.RowAsync("hrm.expense_claims", org.Company, new Dictionary<string, object?> { ["employment_id"] = member, ["status"] = "approved" }, Ct))["id"]!;
        var receipt = await FileAsync("hrm.expense_claims", claim, org.Company, sensitive: false);
        var medical = await FileAsync("hrm.expense_claims", claim, org.Company, sensitive: true);

        Assert.Equal([receipt], (await FilesAsync(await _h.UserAsync(Ct, null, "auditor"), "hrm.expense_claims", claim)).Files);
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

        // The line manager: ordinary files of the team's leave as before (a sensitive one stays with the parties, the approver and HR, S1.32b), proofs of attendance requests, goals and learning, handover evidence.
        var leave = (Guid)(await _h.RowAsync("hrm.leave_requests", org.Company, new Dictionary<string, object?> { ["employment_id"] = member, ["status"] = "approved" }, Ct))["id"]!;
        var ordinary = await FileAsync("hrm.leave_requests", leave, org.Company, sensitive: false);
        var certificate = await FileAsync("hrm.leave_requests", leave, org.Company, sensitive: true);
        Assert.Equal([ordinary], (await FilesAsync(managerUser, "hrm.leave_requests", leave)).Files);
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

        // Payroll and HR have no field rules on these: unchanged.
        var claim = (Guid)(await _h.RowAsync("hrm.benefit_claims", org.Company, null, Ct))["id"]!;
        var bill = await FileAsync("hrm.benefit_claims", claim, org.Company, sensitive: true);
        foreach (var role in new[] { "hr_admin", "payroll_officer", "payroll_manager" })
        {
            Assert.Equal([bill], (await FilesAsync(await _h.UserAsync(Ct, null, role), "hrm.benefit_claims", claim)).Files);
        }
    }
}
