#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.SelfService;

/// <summary>
/// The phone's profile (slice S1.68c, CR-157, R-1110 to R-1115; FR-HRM-MOB-60, -61, -63, FR-XM-32, GHR-02) through the real API, the real attachment service with the profile photo's
/// owner, the real approval engine and a real PostgreSQL: the profile summary of one's own employment, a profile photo sent as a file and then as a change request, and one's own
/// payment accounts shown masked and revealed only with the access log.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class MyProfileTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Me = "/api/hrm/me";
    private const string Attachments = "/api/doc/attachments";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Rig(ReportOrg Org, Guid Hr, Guid Approver, Guid Employment, Guid User, Guid Person);

    private async Task<Rig> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (employment, user) = await o.HireAsync("employee");
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
        return new Rig(o, hr, approver, employment, user, person);
    }

    /// <summary>A small valid PNG (the signature and a header are what the file checks read).</summary>
    internal static byte[] Png() => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private async Task<(HttpStatusCode Status, JsonElement Body)> UploadAsync(Guid user, Guid owner, byte[] bytes, string contentType, string name)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent("hrm.person_photos"), "OwnerType" }, { new StringContent(owner.ToString()), "OwnerId" } };
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "File", name);
        using var response = await client.PostAsync(new Uri(Attachments, UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.Length > 0 && text[0] is '{' or '[' ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    /// <summary>A valid Pakistani IBAN of its own (24 characters, check digits computed), so tests never share an account.</summary>
    private static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var check = 98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }

    private async Task<Guid> TaskOfAsync(Guid instance) =>
        await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, instance);

    [Fact]
    [Trait("Requirement", "FR-HRM-EMP-14")]
    public async Task G3_B11_FR_HRM_EMP_14_HR_adds_the_photo_of_a_person_and_only_a_photo_of_that_person_is_taken()
    {
        var r = await SetUpAsync();
        var up = await UploadAsync(r.Hr, r.Person, Png(), "image/png", "id.png");
        Assert.True(up.Status == HttpStatusCode.Created, up.Body.ToString());
        var fileId = up.Body.GetProperty("id").GetGuid();
        var version = await _h.ScalarAsync<long>("select row_version from hrm.persons where id = $1", Ct, r.Person);
        var saved = await _h.PutAsync(r.Hr, $"/api/hrm/persons/{r.Person}", new { rowVersion = version, photoFileId = fileId }, Ct);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        Assert.Equal(fileId, await _h.ScalarAsync<Guid>("select photo_file_id from hrm.persons where id = $1", Ct, r.Person));

        // Another person's photo, or an id nobody uploaded to this person, is refused.
        var (_, otherUser) = await r.Org.HireAsync("employee");
        var other = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where user_ref = $1", Ct, otherUser);
        var theirs = await UploadAsync(otherUser, other, Png(), "image/png", "theirs.png");
        foreach (var wrong in new[] { theirs.Body.GetProperty("id").GetGuid(), Guid.NewGuid() })
        {
            var refused = await _h.PutAsync(r.Hr, $"/api/hrm/persons/{r.Person}", new { rowVersion = version + 1, photoFileId = wrong }, Ct);
            Assert.True(refused.Status == HttpStatusCode.BadRequest, refused.Body);
            Assert.Equal("errors.hrm.ssp.photo_file_missing", refused.Json.GetProperty("errors").GetProperty("photoFileId")[0].GetString());
        }

        var removed = await _h.PutAsync(r.Hr, $"/api/hrm/persons/{r.Person}", new { rowVersion = version + 1, clear = new[] { "photoFileId" } }, Ct);
        Assert.True(removed.Status == HttpStatusCode.OK, removed.Body);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-60")]
    public async Task S168c_FR_HRM_MOB_60_the_profile_summary_gives_the_job_the_qualifications_and_the_phone_settings_of_the_callers_own_employment_only()
    {
        var r = await SetUpAsync();
        await _h.RowAsync("hrm.person_qualifications", r.Org.Company, new Dictionary<string, object?> { ["person_id"] = r.Person, ["kind"] = "education", ["title"] = "BSc Computer Science", ["institution"] = "Test University" }, Ct);
        var got = await _h.GetAsync(r.User, $"{Me}/profile/summary", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        Assert.Equal(r.Employment, got.Json.GetProperty("employmentId").GetGuid());
        var job = got.Json.GetProperty("job");
        Assert.Equal("Officer", job.GetProperty("title").GetString());
        Assert.True(job.GetProperty("orgUnit").GetProperty("name").ValueKind == JsonValueKind.Object);
        Assert.Contains(got.Json.GetProperty("qualifications").EnumerateArray(), q => q.GetProperty("title").GetString() == "BSc Computer Science");
        Assert.Equal("approval", got.Json.GetProperty("photo").GetProperty("mode").GetString());
        var mobile = got.Json.GetProperty("mobile");
        Assert.False(mobile.GetProperty("documentsCacheAllowed").GetBoolean());
        Assert.Equal(0, mobile.GetProperty("downloadAllowedTypes").GetArrayLength());
        Assert.Equal(15, mobile.GetProperty("bankRevealSeconds").GetInt32());
        Assert.DoesNotContain("salary", got.Body, StringComparison.OrdinalIgnoreCase);

        // Another person's employment id is not theirs, and a user with no employment has no profile.
        var (other, _) = await r.Org.HireAsync("employee");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.User, $"{Me}/profile/summary?employmentId={other}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(await _h.UserAsync(Ct, null, "employee"), $"{Me}/profile/summary", Ct)).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-63")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task S168c_FR_HRM_MOB_63_a_profile_photo_is_a_file_of_the_persons_own_record_and_a_change_request_that_waits_for_HR()
    {
        var r = await SetUpAsync();
        var up = await UploadAsync(r.User, r.Person, Png(), "image/png", "me.png");
        Assert.True(up.Status is HttpStatusCode.Created or HttpStatusCode.OK, up.Body.ToString());
        var fileId = up.Body.GetProperty("id").GetGuid();

        var asked = await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "photo", proposed = new { fileId } }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        var summary = (await _h.GetAsync(r.User, $"{Me}/profile/summary", Ct)).Json.GetProperty("photo");
        Assert.True(summary.GetProperty("waiting").GetBoolean());
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("fileId").ValueKind);

        // The person cannot approve their own request (FR-XM-32); HR can, and then the photo is theirs.
        var task = await TaskOfAsync(asked.Json.GetProperty("instanceId").GetGuid());
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct)).Status);
        var after = (await _h.GetAsync(r.User, $"{Me}/profile/summary", Ct)).Json.GetProperty("photo");
        Assert.Equal(fileId, after.GetProperty("fileId").GetGuid());
        Assert.False(after.GetProperty("waiting").GetBoolean());
        var listed = (await _h.GetAsync(r.User, $"{Me}/change-requests", Ct)).Json.GetProperty("items")[0];
        Assert.Equal("photo", listed.GetProperty("summary").GetString()); // never the id of the file
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-63")]
    public async Task S168c_FR_HRM_MOB_63_a_stranger_cannot_add_a_photo_to_a_record_a_file_that_is_not_an_image_or_not_uploaded_is_refused_and_switching_approval_off_applies_at_once()
    {
        var r = await SetUpAsync();
        var (_, stranger) = await r.Org.HireAsync("employee");
        Assert.NotEqual(HttpStatusCode.Created, (await UploadAsync(stranger, r.Person, Png(), "image/png", "x.png")).Status);

        // A PDF is not a photo, and neither is an id nobody uploaded.
        var pdf = await UploadAsync(r.User, r.Person, System.Text.Encoding.UTF8.GetBytes("%PDF-1.7\nnot a photo\n"), "application/pdf", "doc.pdf");
        if (pdf.Status is HttpStatusCode.Created or HttpStatusCode.OK)
        {
            var refused = await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "photo", proposed = new { fileId = pdf.Body.GetProperty("id").GetGuid() } }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.Equal("errors.hrm.ssp.photo_not_image", refused.Json.GetProperty("errors").GetProperty("fileId")[0].GetString());
        }

        var missing = await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "photo", proposed = new { fileId = Guid.NewGuid() } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, missing.Status);
        Assert.Equal("errors.hrm.ssp.photo_file_missing", missing.Json.GetProperty("errors").GetProperty("fileId")[0].GetString());

        // With the setting off a good photo applies at once.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var off = await _h.PutAsync(admin, "/api/cfg/settings/hrm.ssp.photo_requires_approval", new { layer = "company", scopeId = r.Org.Company, value = false, reason = "test" }, Ct);
        Assert.True(off.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, off.Body);
        var up = await UploadAsync(r.User, r.Person, Png(), "image/png", "me.png");
        var fileId = up.Body.GetProperty("id").GetGuid();
        var direct = await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "photo", proposed = new { fileId } }, Ct);
        Assert.Equal(HttpStatusCode.Created, direct.Status);
        Assert.Equal(fileId, await _h.ScalarAsync<Guid>("select photo_file_id from hrm.persons where id = $1", Ct, r.Person));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-61")]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    public async Task S168c_FR_HRM_MOB_61_a_person_sees_their_own_payment_accounts_masked_and_reveals_them_in_full_only_with_an_access_log_entry_never_another_persons()
    {
        var r = await SetUpAsync();
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var second = await _h.UserAsync(Ct, null, "tenant_admin");
        var off = await _h.PutAsync(admin, "/api/cfg/settings/hrm.bank_accounts.requires_approval", new { layer = "company", scopeId = r.Org.Company, value = false, reason = "test" }, Ct);
        Assert.True(off.Status == HttpStatusCode.Accepted, off.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{off.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
        await using var owner = await _h.OwnerAsync(null, Ct);
        await AccessHarness.ExecAsync(owner, """
            insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
            values ($1, 'MYPROF', '{"en":"My Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
            """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        var bank = await AccessHarness.ScalarAsync<Guid>(owner, "select id from ref.banks where code = 'MYPROF'", Ct);
        var number = NewIban();
        var add = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Employment}/bank-accounts", new
        {
            changes = new[] { new { action = "add", paymentMode = "bank_transfer", bankId = bank, accountTitle = "Ayesha Khan", iban = number, splitKind = "remainder", validFrom = ReportOrg.Iso(r.Org.Today.AddDays(-30)) } },
            reason = "new salary account",
        }, Ct);
        Assert.True(add.Status is HttpStatusCode.OK or HttpStatusCode.Created, add.Body);

        var list = await _h.GetAsync(r.User, $"{Me}/bank-accounts", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        Assert.Equal(15, list.Json.GetProperty("revealSeconds").GetInt32()); // S1.100 (R-3141): the setting's default, for the phone and the web alike
        var row = list.Json.GetProperty("items").EnumerateArray().Single();
        var shown = row.GetProperty("iban").GetString()!;
        Assert.DoesNotContain(number, list.Body, StringComparison.Ordinal);
        Assert.EndsWith(number[^4..], shown, StringComparison.Ordinal);
        var id = row.GetProperty("id").GetGuid();

        var before = await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_id = $1 and actor_user_id = $2 and action = 'view'", Ct, id, r.User);
        var full = await _h.GetAsync(r.User, $"{Me}/bank-accounts/{id}/reveal", Ct);
        Assert.True(full.Status == HttpStatusCode.OK, full.Body);
        Assert.Equal(number, full.Json.GetProperty("iban").GetString());
        Assert.Equal(before + 1, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_id = $1 and actor_user_id = $2 and action = 'view'", Ct, id, r.User));

        // Another person's account is "not found", and so is the list of a person who has no employment.
        var (_, stranger) = await r.Org.HireAsync("employee");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(stranger, $"{Me}/bank-accounts/{id}/reveal", Ct)).Status);
        Assert.Empty((await _h.GetAsync(stranger, $"{Me}/bank-accounts", Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(await _h.UserAsync(Ct, null, "employee"), $"{Me}/bank-accounts", Ct)).Status);
    }
}
