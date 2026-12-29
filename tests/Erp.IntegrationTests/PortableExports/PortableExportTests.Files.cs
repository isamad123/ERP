using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Documents;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents;

namespace Erp.IntegrationTests.PortableExports;

/// <summary>The attached files and filled-in forms of the copy of all data (slice G19, R-3370, R-3371; FR-ADM-DAT-09).</summary>
public sealed partial class PortableExportTests
{
    /// <summary>A stored file whose record does not exist (or is made by the caller): content sealed with the customer's file key, as an upload leaves it.</summary>
    private async Task<Guid> StoredFileAsync(string ownerType, Guid owner, string name, byte[] content, string status = "clean", string? checksum = null, bool stored = true, bool sensitive = false)
    {
        var id = Guid.CreateVersion7();
        var key = $"{TenantFileKeys.Prefix(_rig.Code)}/{id:N}";
        if (stored)
        {
            await _rig.Docs.Store.PutAsync(key, await new FileEncryption(new FixedTenant(_rig.Code), fx.Secrets).EncryptAsync(id, content, Ct), Ct);
        }

        await SeedAsync("""
            insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, legal_hold, key_version, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, 'application/pdf', $6, $7, $8, 1, $9, $10, false, 1, now(), $11, now(), $11)
            """, id, _rig.Docs.Company, ownerType, owner, name, (long)content.Length, checksum ?? Convert.ToHexStringLower(SHA256.HashData(content)), key, sensitive, status, BaselineSeed.SystemUserId);
        return id;
    }

    /// <summary>An employee with an identity paper in two versions, uploaded by the employee through the product and scanned.</summary>
    private async Task<(Guid Entry, List<(Guid Id, byte[] Content)> Versions)> PaperAsync()
    {
        var h = AccessHarness.Over(fx, _rig.Docs);
        ReportOrg.AvoidMidnight(h);
        var org = await ReportOrg.CreateAsync(h, withPolicy: false);
        var (employment, user) = await org.HireAsync("employee");
        var asked = await h.PostAsync(org.Hr, "/api/hrm/document-requests", new { employmentIds = new[] { employment }, documentType = "national_id", dueDate = ReportOrg.Iso(org.Today.AddDays(7)), note = "please" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var entry = asked.Json.GetProperty("created")[0].GetGuid();
        var versions = new List<(Guid, byte[])>();
        foreach (var text in new[] { "first", "second" })
        {
            var content = DocumentRig.PdfBytes("MARK-IDENTITY-PAPER " + text);
            var up = await _rig.Docs.UploadAsync(user, entry, "شناختی کارڈ: copy/of it.pdf".Replace("/", "-", StringComparison.Ordinal), content, Ct, "hrm.employee_documents", sensitive: true, replaces: versions.Count > 0 ? versions[^1].Item1 : null);
            Assert.True(up.Status == HttpStatusCode.Created, up.Text);
            versions.Add((up.Json.GetProperty("id").GetGuid(), content));
        }

        return (entry, versions);
    }

    [Fact]
    public async Task G19_R_3370_FR_ADM_DAT_09_the_copy_holds_the_papers_the_requester_may_read_byte_for_byte_with_an_index_and_names_what_is_lost()
    {
        await GiveAsync("hr_admin");
        var (entry, versions) = await PaperAsync();
        var none = Guid.NewGuid();
        var caseFile = await StoredFileAsync("hrm.cases", none, "MARK-CASE-FILE.pdf", DocumentRig.PdfBytes("MARK-CASE"));
        var odd = await StoredFileAsync(TestRecordBook.OwnerType, _rig.Docs.Records.Add(_rig.Docs.Company, [_rig.Admin], [], [_rig.Admin]), "MARK-ODD.pdf", DocumentRig.PdfBytes("MARK-ODD"));
        var gone = await StoredFileAsync("hrm.employee_documents", entry, "gone.pdf", DocumentRig.PdfBytes("gone"), stored: false);
        var damaged = await StoredFileAsync("hrm.employee_documents", entry, "damaged.pdf", DocumentRig.PdfBytes("MARK-DAMAGED"), checksum: new string('0', 64));
        var infected = await StoredFileAsync("hrm.employee_documents", entry, "infected.pdf", DocumentRig.PdfBytes("MARK-INFECTED"), status: "infected");
        foreach (var type in PortableExportRules.FileOwnersIn)
        {
            // The record of every kind is asked in the worker as it runs in production: none may be unknown there or fail for want of a service.
            await StoredFileAsync(type, none, "MARK-NOBODYS.pdf", DocumentRig.PdfBytes("MARK-NOBODYS"));
        }

        var (request, checker) = await AskAsync();
        var files = await RunAndReadAsync(request, checker);
        var manifest = JsonDocument.Parse(files["manifest.json"]).RootElement;
        Assert.Equal("erp.portable-export/2", manifest.GetProperty("format").GetString());
        foreach (var (id, content) in versions)
        {
            var path = Assert.Single(files.Keys, k => k.StartsWith($"files/hrm.employee_documents/{entry:D}/{id:N}-", StringComparison.Ordinal));
            Assert.Equal(content, files[path]);
            Assert.EndsWith(".pdf", path, StringComparison.Ordinal);
            Assert.DoesNotContain(':', path);
        }

        var index = Encoding.UTF8.GetString(files["files/index.0001.csv"]);
        Assert.Equal(1 + 2 + 3, index.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length); // the heading, both versions and the three that cannot be given
        Assert.Contains("شناختی کارڈ", index, StringComparison.Ordinal);
        Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(versions[1].Content)), index, StringComparison.Ordinal);
        var all = All(files);
        foreach (var marker in new[] { "MARK-CASE", "MARK-ODD", "MARK-DAMAGED", "MARK-INFECTED", "MARK-NOBODYS", caseFile.ToString("D"), odd.ToString("D") })
        {
            Assert.DoesNotContain(marker, all, StringComparison.Ordinal);
        }

        var attached = manifest.GetProperty("attachments");
        Assert.Equal(2, attached.GetProperty("files").GetInt32());
        Assert.Equal(versions.Sum(v => (long)v.Content.Length), attached.GetProperty("bytes").GetInt64());
        Assert.Equal([(gone, "missing"), (damaged, "damaged")], attached.GetProperty("lost").EnumerateArray().Select(l => (l.GetProperty("id").GetGuid(), l.GetProperty("reason").GetString()!)).OrderByDescending(l => l.Item2, StringComparer.Ordinal));
        Assert.Contains(infected.ToString("D"), index, StringComparison.Ordinal);
        var omitted = attached.GetProperty("omitted").EnumerateArray().ToLookup(o => o.GetProperty("ownerType").GetString()!, o => o.GetProperty("reason").GetString()!);
        Assert.Equal(["not_reviewed"], omitted[TestRecordBook.OwnerType]);
        Assert.Equal(["confidential"], omitted["hrm.cases"]);
        Assert.Equal(["no_owner", "not_clean"], omitted["hrm.employee_documents"].Order(StringComparer.Ordinal));
        foreach (var type in PortableExportRules.FileOwnersIn.Where(t => t is not ("hrm.employee_documents" or "cfg.branding")))
        {
            // Asked and answered (a kind whose service refuses instead of saying "no such record" answers not readable): never unknown.
            Assert.True(omitted[type].SingleOrDefault() is "no_owner" or "not_readable_by_requester", type + ": " + string.Join(",", omitted[type]));
        }

        // The page of the copy says the same, and the access log knows how many sensitive files left.
        var shown = (await _rig.GetAsync(Base, Ct)).Json.EnumerateArray().Single().GetProperty("files");
        Assert.Equal((2, 2), (shown.GetProperty("count").GetInt32(), shown.GetProperty("lost").GetInt32()));
        Assert.Contains(shown.GetProperty("leftOut").EnumerateArray(), l => l.GetProperty("ownerType").GetString() == "hrm.case_notes" && l.GetProperty("whole").GetBoolean());
        Assert.Contains(shown.GetProperty("leftOut").EnumerateArray(), l => l.GetProperty("ownerType").GetString() == "hrm.employee_documents" && !l.GetProperty("whole").GetBoolean());
        Assert.Equal(2, await _rig.ScalarAsync<int>("select row_count from aud.access_log where action = 'export' and entity_type = 'doc.files' and actor_user_id = $1", Ct, _rig.Admin));
    }

    [Fact]
    public async Task G19_R_3370_FR_ADM_DAT_09_a_person_who_may_not_open_the_papers_gets_none_of_them_and_the_copy_says_so()
    {
        var (_, versions) = await PaperAsync();
        var (request, checker) = await AskAsync(); // the tenant administrator holds no right on people's papers
        var files = await RunAndReadAsync(request, checker);
        Assert.DoesNotContain("MARK-IDENTITY-PAPER", All(files), StringComparison.Ordinal);
        Assert.DoesNotContain(files.Keys, k => k.Contains(versions[0].Id.ToString("N"), StringComparison.Ordinal));
        var attached = JsonDocument.Parse(files["manifest.json"]).RootElement.GetProperty("attachments");
        var paper = Assert.Single(attached.GetProperty("omitted").EnumerateArray(), o => o.GetProperty("ownerType").GetString() == "hrm.employee_documents");
        Assert.Equal("not_readable_by_requester", paper.GetProperty("reason").GetString());
        Assert.False(paper.TryGetProperty("files", out _)); // none of them, not "some"
    }

    [Fact]
    public async Task G19_FR_ADM_DAT_09_a_copy_whose_file_store_lost_everything_fails_instead_of_passing_as_a_copy()
    {
        await GiveAsync("hr_admin");
        var (_, versions) = await PaperAsync();
        foreach (var (id, _) in versions)
        {
            await _rig.Docs.Store.DeleteAsync($"{TenantFileKeys.Prefix(_rig.Code)}/{id:N}", Ct);
        }

        var (request, checker) = await AskAsync();
        Assert.Equal(HttpStatusCode.OK, (await _rig.PostJsonAsync($"{Base}/approvals/{request}/approve", new { reason = "agreed" }, Ct, checker)).Status);
        var waiting = (await _rig.GetAsync(Base, Ct)).Json.EnumerateArray().Single().GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await _rig.PostJsonAsync($"{Base}/{waiting}/start", null, Ct)).Status);
        await _rig.RunJobsAsync(Ct);
        Assert.Equal("failed", await _rig.ScalarAsync<string>("select status from itg.portable_exports", Ct));
    }

    [Fact]
    public async Task G19_R_3371_FR_ADM_DAT_09_filled_in_forms_leave_with_the_right_to_design_forms_but_never_a_review_or_an_exit_interview()
    {
        const string Std = "id, company_id, created_at, created_by, updated_at, updated_by";
        foreach (var (context, marker) in new[] { ("probation", "MARK-FORM-PROBATION"), ("review", "MARK-FORM-REVIEW"), ("exit", "MARK-FORM-EXIT") })
        {
            await SeedAsync($$"""
                insert into hrm.form_responses ({{Std}}, form_version_id, subject_employment_id, context_type, context_id, answers, status) values (gen_random_uuid(), $1, now(), $2, now(), $2, gen_random_uuid(), gen_random_uuid(), '{{context}}', gen_random_uuid(), '{"q":"{{marker}}"}', 'submitted')
                """, _rig.Docs.Company, BaselineSeed.SystemUserId);
        }

        await GiveAsync("hr_admin");
        var (_, tables, all) = await ExportAsync();
        Assert.DoesNotContain("hrm.form_responses", tables);
        Assert.Contains("MARK-FORM-PROBATION", all, StringComparison.Ordinal);
        Assert.DoesNotContain("MARK-FORM-REVIEW", all, StringComparison.Ordinal);
        Assert.DoesNotContain("MARK-FORM-EXIT", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task G19_R_3371_FR_ADM_DAT_09_without_the_right_to_design_forms_no_filled_in_form_leaves()
    {
        await GiveAsync("hr_admin");
        await TakeAwayAsync("hrm.form_definitions.design");
        var (_, tables, _) = await ExportAsync();
        Assert.Contains("hrm.form_responses", tables);
    }
}
