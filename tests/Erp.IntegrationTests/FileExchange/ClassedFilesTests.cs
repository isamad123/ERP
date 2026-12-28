using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.FileExchange;

/// <summary>
/// R-3195, R-3196 (FR-ADM-SEC-05, FR-HRM-MSEC-09, MOB-81): the files the worker makes, an export, a scheduled report, an outgoing exchange and the copy of all data, follow the classes the customer gave to
/// fields; and what a phone saves for the worker to deliver is judged by what the file will hold, not by what the phone is shown.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ClassedFilesTests(TenancyFixture fx) : FileExchangeTestBase(fx, "fcw" + Interlocked.Increment(ref _customers))
{
    private const string Schedules = "/api/itg/scheduled-reports";
    private const string Exports = "/api/itg/exports";
    private const string StepUp = "errors.iam.step_up.required";
    private static int _customers; // each test its own customer, because a class holds for all of it
    private readonly TenancyFixture _fx = fx;

    private static readonly string[] Rights = ["itg.exports.run", "org.branches.read", "itg.report_schedules.manage", "itg.file_exchanges.manage"];

    /// <summary>A person with the rights to make files; with <paramref name="pay"/> one whose role shows the class salary.</summary>
    private async Task<Guid> MakerAsync(bool pay)
    {
        var user = await PersonAsync(null, Rights);
        if (pay)
        {
            await Rig.ExecAsync("""
                insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by)
                select $1, role_id, '*', 'class:salary', 'read_only', now(), $3, now(), $3 from iam.user_roles where user_id = $2
                """, Ct, Guid.CreateVersion7(), user, BaselineSeed.SystemUserId);
        }

        return user;
    }

    private async Task<string> BranchAsync()
    {
        var name = "Name" + Guid.NewGuid().ToString("N")[..10];
        await Rig.ExecAsync("insert into org.branches (id, company_id, code, name_i18n, is_active, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, $4::jsonb, true, now(), $5, now(), $5)",
            Ct, Guid.CreateVersion7(), Company, "B" + Guid.NewGuid().ToString("N")[..6], JsonSerializer.Serialize(new { en = name, ur = name }), BaselineSeed.SystemUserId);
        return name;
    }

    private async Task ClassAsync(string fieldClass = "salary")
    {
        var given = await Rig.PostJsonAsync("/api/cfg/field-classifications", new { resource = "org.branches", fieldKey = "name_i18n", fieldClass, reason = "TEST" }, Ct);
        Assert.True(given.Status == HttpStatusCode.Created, given.Text);
    }

    private object Schedule(params Guid[] recipients) => new
    {
        name = "S " + Guid.NewGuid().ToString("N")[..8], source = "org.branches", format = "csv", companyId = Company, recipients, frequency = "daily", runTime = "08:00", timeZone = "Asia/Karachi",
        columns = new[] { "code", "nameI18n" }, language = "en",
    };

    private object Export(string? reason = null) => new
    {
        source = "org.branches", query = new { }, format = "csv", companyId = Company, language = "en", reason, columns = new[] { new { field = "code", label = "Code" }, new { field = "nameI18n", label = "Name" } },
    };

    private async Task<string> DownloadAsync(Guid export, Guid user)
    {
        var file = await Rig.GetAsync($"{Exports}/{export}/download", Ct, user);
        Assert.True(file.Status == HttpStatusCode.OK, file.Text);
        return file.Text;
    }

    [Fact]
    public async Task FR_ADM_SEC_05_R3195_files_asked_for_before_a_class_are_made_without_the_field_for_whoever_may_not_read_it()
    {
        var name = await BranchAsync();
        var plain = await MakerAsync(pay: false);
        var paid = await MakerAsync(pay: true);

        // Asked for while the field had no class: an export that waits, a daily report for both, a file exchange.
        var export = await Rig.PostJsonAsync(Exports, Export(), Ct, plain);
        Assert.True(export.Status == HttpStatusCode.Accepted, export.Text);
        var schedule = await Rig.PostJsonAsync(Schedules, Schedule(plain, paid), Ct, plain);
        Assert.True(schedule.Status == HttpStatusCode.Created, schedule.Text);
        var exchange = await CreateAsync(Outbound(), plain);
        await RunAsync(exchange, by: plain);
        var before = Assert.Single(Directory.GetFiles(Path.Combine(Own, "out")));
        Assert.Contains(name, await File.ReadAllTextAsync(before, Ct), StringComparison.Ordinal);
        File.Delete(before);
        var earlier = await Rig.PostJsonAsync(Exports, Export(), Ct, plain);
        Assert.True(earlier.Status == HttpStatusCode.Accepted, earlier.Text);

        await ClassAsync();
        var id = schedule.Json.GetProperty("id").GetGuid();
        await Rig.ExecAsync("update itg.report_schedules set next_run_at = $2 where id = $1", Ct, id, Rig.Docs.Clock.UtcNow.AddHours(-1));
        await Rig.Jobs.QueueAsync("kernel.report_delivery", ct: Ct);
        await Rig.RunJobsAsync(Ct);

        var waited = await DownloadAsync(earlier.Json.GetProperty("id").GetGuid(), plain);
        Assert.True(waited.Contains("Code", StringComparison.Ordinal) && !waited.Contains(name, StringComparison.Ordinal), waited);
        var delivered = await Rig.ScalarAsync<Guid>("select export_id from itg.report_schedule_runs where schedule_id = $1 and recipient_user_id = $2 and export_id is not null", Ct, id, plain);
        var report = await DownloadAsync(delivered, plain);
        Assert.True(report.Contains("Code", StringComparison.OrdinalIgnoreCase) && !report.Contains(name, StringComparison.Ordinal), report);

        // Whoever may read it needs a reason from now on, which a schedule cannot give: it fails and says so.
        Assert.Equal("errors.report_schedule.needs_reason", await Rig.ScalarAsync<string>("select error_key from itg.report_schedule_runs where schedule_id = $1 and recipient_user_id = $2", Ct, id, paid));

        await RunAsync(exchange, by: plain);
        foreach (var file in Directory.GetFiles(Path.Combine(Own, "out")))
        {
            Assert.DoesNotContain(name, await File.ReadAllTextAsync(file, Ct), StringComparison.Ordinal);
        }

        Assert.NotEmpty(Directory.GetFiles(Path.Combine(Own, "out")));
    }

    [Fact]
    public async Task FR_ADM_DAT_09_FR_ADM_SEC_05_R3195_the_copy_of_all_data_leaves_a_classed_field_out_and_names_it()
    {
        var name = await BranchAsync();
        await ClassAsync();
        const string Copies = "/api/itg/portable-exports";
        var checker = await PersonAsync(null, "itg.portable_exports.manage");
        var asked = await Rig.PostJsonAsync(Copies, new { reason = "leaving" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Text);
        var approved = await Rig.PostJsonAsync($"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct, checker);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Text);
        var id = (await Rig.GetAsync(Copies, Ct)).Json.EnumerateArray().Single().GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await Rig.PostJsonAsync($"{Copies}/{id}/start", null, Ct)).Status);
        await Rig.RunJobsAsync(Ct);

        var row = (await Rig.GetAsync(Copies, Ct)).Json.EnumerateArray().Single();
        Assert.Equal("done", row.GetProperty("status").GetString());
        var (branches, manifest) = (string.Empty, string.Empty);
        foreach (var part in row.GetProperty("parts").EnumerateArray())
        {
            var file = await Rig.GetAsync($"{Copies}/{id}/parts/{part.GetProperty("number").GetInt32()}", Ct);
            Assert.True(file.Status == HttpStatusCode.OK, file.Text);
            using var zip = new ZipArchive(new MemoryStream(file.Bytes), ZipArchiveMode.Read);
            foreach (var entry in zip.Entries.Where(e => e.FullName == "manifest.json" || e.FullName.Contains("/org.branches.", StringComparison.Ordinal)))
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                var text = await reader.ReadToEndAsync(Ct);
                (branches, manifest) = entry.FullName == "manifest.json" ? (branches, text) : (branches + text, manifest);
            }
        }

        Assert.Contains("\"code\"", branches, StringComparison.Ordinal);
        Assert.DoesNotContain(name, branches, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(manifest);
        Assert.Contains("org.branches.name_i18n", document.RootElement.GetProperty("omittedColumns").EnumerateArray().Select(c => c.GetProperty("column").GetString()));
    }

    [Fact]
    public async Task FR_HRM_MSEC_09_MOB_81_R3196_a_phone_before_the_check_saves_no_file_the_browser_would_ask_a_reason_or_a_second_person_for()
    {
        await BranchAsync();
        await Location.LocationRig.LicenseAsync(_fx, Rig.Code); // the add-on mobile.apps
        var h = AccessHarness.Over(_fx, Rig.Docs);
        var maker = await MakerAsync(pay: true);
        var phone = await h.PhoneAsync(maker, Ct);
        await ClassAsync();
        (string Path, object Body, string InBrowser)[] saved =
        [
            (Schedules, Schedule(maker), "errors.report_schedule.needs_reason"),
            (Base, Outbound(), "errors.file_exchange.needs_reason"),
            (Exports, Export(), "errors.export.reason_required"),
        ];

        async Task ExpectAllAsync(string? phoneAnswer)
        {
            foreach (var (path, body, inBrowser) in saved)
            {
                var browser = await Rig.PostJsonAsync(path, body, Ct, maker);
                Assert.True(browser.Status == HttpStatusCode.BadRequest && browser.Text.Contains(inBrowser, StringComparison.Ordinal), $"{path}: {browser.Text}");
                var there = await phone.SendAsync(HttpMethod.Post, path, body);
                Assert.True(there.Text("title") == (phoneAnswer ?? inBrowser), $"{path}: {there.Body}");
            }
        }

        await ExpectAllAsync(StepUp);
        Assert.Equal(StepUp, (await phone.SendAsync(HttpMethod.Post, Exports + "/check", Export())).Text("title"));
        Assert.Equal(0L, await Rig.ScalarAsync<long>("select (select count(*) from itg.report_schedules) + (select count(*) from itg.file_exchanges) + (select count(*) from itg.export_jobs)", Ct));

        // The password proven: the phone gets the browser's answers, and an export with its reason starts.
        await h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, phone.Session, h.Clock.UtcNow);
        await ExpectAllAsync(null);
        var check = await phone.SendAsync(HttpMethod.Post, Exports + "/check", Export());
        Assert.True(check.Json.GetProperty("reasonRequired").GetBoolean(), check.Body);
        var started = await phone.SendAsync(HttpMethod.Post, Exports, Export("audit"));
        Assert.True(started.Status == HttpStatusCode.Accepted && started.Json.GetProperty("status").GetString() == "queued", started.Body);

        // With approval switched on, a second person is needed for the same file, and a schedule cannot have one.
        await Rig.ExecAsync("insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'itg.export.requires_approval', 'tenant', null, 'true'::jsonb, now(), $1, now(), $1)",
            Ct, BaselineSeed.SystemUserId);
        var held = await phone.SendAsync(HttpMethod.Post, Exports, Export("audit"));
        Assert.True(held.Status == HttpStatusCode.Accepted && held.Json.GetProperty("status").GetString() == "awaiting_approval", held.Body);
        Assert.Equal("errors.report_schedule.needs_approval", (await phone.SendAsync(HttpMethod.Post, Schedules, Schedule(maker))).Text("title"));
    }
}
