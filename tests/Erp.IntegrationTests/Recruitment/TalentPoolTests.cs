#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Npgsql;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// Talent pools and the candidate's own consents through the real API and PostgreSQL (slice S1.66c Build item 19 and the part b leftover R-942; FR-HRM-REC-12, REC-09, BR-12): a
/// candidate joins a pool only on a talent-pool consent in force (the database says so too), a search by skill, past role and place shows the name and typed profile only, reads
/// follow a merge, a withdrawal on the careers page removes the membership at once, and the candidate agrees to reference checks on the careers page before a recruiter can start one.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-REC-12")]
public sealed class TalentPoolTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> PoolAsync(PartBRig rig, string? code = null)
    {
        var made = await _h.PostAsync(rig.Recruiter, Staff + "/talent-pools", new { companyId = rig.Company, code = code ?? "pool" + Guid.NewGuid().ToString("N")[..6], name = "Finance bench" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task GiveConsentAsync(Guid candidate, int months = 12, string action = "given")
    {
        await _h.ExecAsync("insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, given_at, expires_at, channel, created_at, created_by) values (gen_random_uuid(), $1, 'talent_pool', $2, 'v1', $3, $4, 'careers_page', now(), $5)",
            Ct, candidate, action, _h.Clock.UtcNow, action == "given" ? _h.Clock.UtcNow.AddMonths(months) : DBNull.Value, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        _h.Clock.Advance(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task FR_HRM_REC_12_a_candidate_joins_a_pool_only_on_a_consent_in_force_and_is_found_by_skill_role_and_place()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, candidate, _) = await rig.ApplyAsync();
        await _h.ExecAsync("update hrm.candidates set city = 'Lahore', profile = '{\"skills\":[\"Excel\",\"Tally\"],\"experience\":[\"Senior auditor\"]}'::jsonb where id = $1", Ct, candidate);
        var pool = await PoolAsync(rig);

        var without = await _h.PostAsync(rig.Recruiter, $"{Staff}/talent-pools/{pool}/members", new { candidateId = candidate }, Ct);
        Assert.Equal("errors.hrm.pool.no_consent", without.Json.GetProperty("title").GetString());
        await using (var o = await OwnerAsync(_h)) // and the database refuses a member without a consent as well
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(o, "insert into hrm.talent_pool_members (id, pool_id, candidate_id, consent_id, added_by, created_at, created_by, updated_at, updated_by, row_version) values (gen_random_uuid(), $1, $2, gen_random_uuid(), $3, now(), $3, now(), $3, 1)", Ct, pool, candidate, rig.Recruiter));
            Assert.True(ex.ConstraintName is "ck_talent_pool_members_rules" or "fk_talent_pool_members_consent_id", ex.Message);
        }

        await GiveConsentAsync(candidate);
        var added = await _h.PostAsync(rig.Recruiter, $"{Staff}/talent-pools/{pool}/members", new { candidateId = candidate, reviewAt = "2027-06-01", note = "Strong on audits" }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Recruiter, $"{Staff}/talent-pools/{pool}/members", new { candidateId = candidate }, Ct)).Status);

        foreach (var query in new[] { "skill=tally", "role=auditor", "location=lahore", "skill=excel&role=senior&location=lah" })
        {
            var found = await _h.GetAsync(rig.Recruiter, $"{Staff}/talent-search?{query}", Ct);
            Assert.True(found.Status == HttpStatusCode.OK, found.Body);
            Assert.Contains(candidate.ToString(), found.Body, StringComparison.Ordinal);
        }

        var none = await _h.GetAsync(rig.Recruiter, $"{Staff}/talent-search?skill=welding", Ct);
        Assert.DoesNotContain(candidate.ToString(), none.Body, StringComparison.Ordinal);
        var members = await _h.GetAsync(rig.Recruiter, $"{Staff}/talent-pools/{pool}/members", Ct);
        Assert.Equal(1, members.Json.GetProperty("total").GetInt32());
        var item = members.Json.GetProperty("items")[0];
        Assert.Equal("Ayesha Khan", item.GetProperty("name").GetString());
        Assert.DoesNotContain("email", members.Body, StringComparison.OrdinalIgnoreCase); // no contact value, no identifier
        Assert.DoesNotContain("phone", members.Body, StringComparison.OrdinalIgnoreCase);

        // Somebody without the candidate and pool permissions sees nothing, and an application elsewhere makes no difference.
        var plain = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, $"{Staff}/talent-search", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, $"{Staff}/talent-pools", new { companyId = rig.Company, code = "x", name = "x" }, Ct)).Status);
        Assert.NotEqual(Guid.Empty, application);
    }

    /// <summary>Who applied for a posting neither puts its other applicants into a pool, takes them out, nor reads them there (R-3959).</summary>
    [Fact]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_HRM_REC_12_FR_XM_32_X4_R3959_who_applied_for_a_posting_does_nothing_with_its_applicants_in_a_pool()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (_, member, _) = await rig.ApplyAsync();
        var (_, waiting, _) = await rig.ApplyAsync();
        var pool = await PoolAsync(rig);
        await GiveConsentAsync(member);
        await GiveConsentAsync(waiting);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Recruiter, $"{Staff}/talent-pools/{pool}/members", new { candidateId = member }, Ct)).Status);
        var applicant = await _h.UserAsync(Ct, null, "hr_admin");
        var lists = new[] { $"{Staff}/talent-pools/{pool}/members", $"{Staff}/talent-search?pageSize=100" };
        foreach (var list in lists)
        {
            Assert.Contains(member.ToString(), (await _h.GetAsync(applicant, list, Ct)).Body, StringComparison.Ordinal); // nobody's application yet
        }

        var (_, own, _) = await rig.ApplyAsync();
        var employment = (Guid)(await _h.RowAsync("hrm.employments", rig.Company, new Dictionary<string, object?> { ["user_ref"] = applicant, ["status"] = "active" }, Ct))["id"]!;
        await _h.ExecAsync("update hrm.candidates set employment_id = $2, row_version = row_version + 1 where id = $1", Ct, own, employment);
        foreach (var answer in new[]
        {
            await _h.PostAsync(applicant, $"{Staff}/talent-pools/{pool}/members", new { candidateId = waiting }, Ct),
            await _h.PostAsync(applicant, $"{Staff}/talent-pools/{pool}/members/{member}/remove", new { reason = "TEST" }, Ct),
        })
        {
            Assert.True(answer.Status == HttpStatusCode.Forbidden, answer.Body);
            Assert.Contains("errors.hrm.recruitment.own_posting", answer.Body, StringComparison.Ordinal);
        }

        foreach (var list in lists)
        {
            var seen = await _h.GetAsync(applicant, list, Ct);
            Assert.True(seen.Status == HttpStatusCode.OK, seen.Body);
            Assert.DoesNotContain(member.ToString(), seen.Body, StringComparison.Ordinal);
            Assert.Contains(member.ToString(), (await _h.GetAsync(rig.Admin, list, Ct)).Body, StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Admin, $"{Staff}/talent-pools/{pool}/members", new { candidateId = waiting }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_12_reads_follow_the_merge_and_a_withdrawal_on_the_careers_page_removes_the_member_at_once()
    {
        var rig = await PartBRig.CreateAsync(_h);
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.EnableAsync(o, Ct);
        }

        var (_, kept, keptEmail) = await rig.ApplyAsync();
        var (_, merged, _) = await rig.ApplyAsync();
        await _h.ExecAsync("update hrm.candidates set first_name = 'Zainab', profile = '{\"skills\":[\"Payroll\"]}'::jsonb where id = $1", Ct, kept);
        await _h.ExecAsync("update hrm.candidates set first_name = 'Zainab-old', profile = '{\"skills\":[\"Payroll\"]}'::jsonb where id = $1", Ct, merged);
        var pool = await PoolAsync(rig);
        await GiveConsentAsync(merged); // the consent was given by the row that was later merged away
        var added = await _h.PostAsync(rig.Recruiter, $"{Staff}/talent-pools/{pool}/members", new { candidateId = merged }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);

        // The merge (as an approved duplicate merge writes it): the merged row points at the kept one.
        await _h.ExecAsync("update hrm.candidates set merged_into_id = $1, merged_at = now() where id = $2", Ct, kept, merged);
        var read = await _h.GetAsync(rig.Recruiter, $"{Staff}/talent-search?skill=payroll", Ct);
        Assert.True(read.Status == HttpStatusCode.OK, read.Body);
        Assert.Contains(kept.ToString(), read.Body, StringComparison.Ordinal); // the kept candidate is shown, once
        Assert.DoesNotContain("Zainab-old", read.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(merged.ToString(), read.Body, StringComparison.Ordinal);

        // The candidate signs in as the kept row and withdraws the pool consent: the membership ends in the same save.
        await MakeSignableAsync(_h, fx, kept, keptEmail);
        var session = await SessionAsync(_h, fx, keptEmail);
        var withdrawn = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/me/talent-pool", new { action = "withdraw", noticeVersion = CareersSupport.NoticeVersion }, session: session);
        Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.talent_pool_members where pool_id = $1 and removed_at is null", Ct, pool));
        Assert.Equal("consent_withdrawn", await _h.ScalarAsync<string>("select removed_reason from hrm.talent_pool_members where pool_id = $1", Ct, pool));
        Assert.DoesNotContain(kept.ToString(), (await _h.GetAsync(rig.Recruiter, $"{Staff}/talent-search?skill=payroll", Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_REC_09_the_candidate_agrees_to_reference_checks_on_the_careers_page_and_a_withdrawal_stops_new_checks()
    {
        var rig = await PartBRig.CreateAsync(_h);
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.EnableAsync(o, Ct);
        }

        var (application, candidate, email) = await rig.ApplyAsync();
        await MakeSignableAsync(_h, fx, candidate, email);
        var session = await SessionAsync(_h, fx, email);
        var contact = new { name = "Mr Referee", relationship = "Former manager", email = "referee@example.test", phone = "+92 300 7654321" };

        var me = await PublicAsync(_h, HttpMethod.Get, $"{Pub}/me", session: session);
        Assert.False(me.Json.GetProperty("referenceCheck").GetProperty("given").GetBoolean());
        Assert.Equal("errors.hrm.check.consent_missing", (await _h.PostAsync(rig.Recruiter, $"{Staff}/applications/{application}/reference-checks", new { kind = "reference", contact }, Ct)).Json.GetProperty("title").GetString());

        Assert.Equal("errors.hrm.careers.notice_changed", (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/me/reference-consent", new { action = "give", noticeVersion = "old" }, session: session)).Title);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/me/reference-consent", new { action = "give", noticeVersion = CareersSupport.NoticeVersion })).Status);
        var given = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/me/reference-consent", new { action = "give", noticeVersion = CareersSupport.NoticeVersion }, session: session);
        Assert.True(given.Status == HttpStatusCode.OK, given.Body);
        Assert.True(given.Json.GetProperty("given").GetBoolean());
        Assert.Equal("careers_page", await _h.ScalarAsync<string>("select channel from hrm.candidate_consents where candidate_id = $1 and kind = 'reference_check' order by given_at desc limit 1", Ct, candidate));

        var made = await _h.PostAsync(rig.Recruiter, $"{Staff}/applications/{application}/reference-checks", new { kind = "reference", contact }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);

        _h.Clock.Advance(TimeSpan.FromSeconds(2));
        var withdrawn = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/me/reference-consent", new { action = "withdraw", noticeVersion = CareersSupport.NoticeVersion }, session: session);
        Assert.False(withdrawn.Json.GetProperty("given").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Recruiter, $"{Staff}/applications/{application}/reference-checks", new { kind = "background", contact }, Ct)).Status);
    }

    [Fact]
    public async Task S1100_R_3162_FR_HRM_REC_09_the_careers_page_tells_and_ends_the_consent_of_the_merged_rows_too()
    {
        var rig = await PartBRig.CreateAsync(_h);
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.EnableAsync(o, Ct);
        }

        var (application, candidate, email) = await rig.ApplyAsync();
        var (_, merged, _) = await rig.ApplyAsync();
        await MakeSignableAsync(_h, fx, candidate, email);
        var session = await SessionAsync(_h, fx, email);
        await _h.ExecAsync("update hrm.candidates set merged_into_id = $2 where id = $1", Ct, merged, candidate);
        // Given on the merged row, a little after now: the withdrawal below still comes after it.
        await _h.ExecAsync("insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, given_at, channel, created_at, created_by) select gen_random_uuid(), $1, 'reference_check', 'given', 'v1', $2, 'recruiter', now(), created_by from hrm.candidates where id = $1",
            Ct, merged, _h.Clock.UtcNow.AddMinutes(1));

        async Task<bool> GivenAsync() => (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/me", session: session)).Json.GetProperty("referenceCheck").GetProperty("given").GetBoolean();
        Assert.True(await GivenAsync());
        var withdrawn = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/me/reference-consent", new { action = "withdraw", noticeVersion = CareersSupport.NoticeVersion }, session: session);
        Assert.False(withdrawn.Json.GetProperty("given").GetBoolean());
        Assert.False(await GivenAsync());
        var contact = new { name = "Mr Referee", relationship = "Former manager", email = "referee@example.test", phone = "+92 300 7654321" };
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Recruiter, $"{Staff}/applications/{application}/reference-checks", new { kind = "reference", contact }, Ct)).Status);
    }
}
