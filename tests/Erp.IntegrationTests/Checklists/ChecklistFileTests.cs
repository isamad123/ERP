using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Checklists;

/// <summary>
/// Evidence on a checklist item (slice S1.70b; FR-HRM-ONB-15 "with evidence"; owner type <c>hrm.checklist_items</c>): the person who may complete an item adds a photograph or a
/// document while it is open and reads it back; somebody else's item refuses the file; HR reads it within its scope; a closed item takes no more files; a photograph loses its camera
/// metadata at upload and every file is sensitive (its reads are in the access log). Through the real API, the hire consumer and a real PostgreSQL.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ChecklistFileTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Templates = "/api/hrm/checklist-setup/templates";
    private const string Tasks = "/api/hrm/checklist-tasks";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly object[] NoObjects = [];

    private static object Item(string title, string kind, int offset) =>
        new { id = (Guid?)null, title = new { en = title }, ownerKind = kind, ownerRoleId = (Guid?)null, dueOffsetDays = offset, isClearance = false };

    private async Task<(HttpStatusCode Status, Guid? Id, string Body)> UploadAsync(Guid user, Guid item, byte[] content, string fileName, string contentType)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent
        {
            { new StringContent("hrm.checklist_items"), "OwnerType" }, { new StringContent(item.ToString()), "OwnerId" }, { new StringContent("false"), "IsSensitive" },
        };
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "File", fileName);
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Guid? id = response.StatusCode == HttpStatusCode.Created ? JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid() : null;
        return (response.StatusCode, id, text);
    }

    private static byte[] GpsPhoto() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Erp.UnitTests", "Tasks", "Files", "gps-photo.jpg"));

    [Trait("Requirement", "FR-HRM-ONB-15")]
    [Trait("Requirement", "FR-HRM-TFA-64")]
    [Fact]
    public async Task FR_HRM_ONB_15_the_owner_of_an_open_checklist_item_adds_evidence_others_cannot_HR_reads_it_and_a_closed_item_takes_no_more()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var created = await _h.PostAsync(o.Hr, Templates, new
        {
            companyId = o.Company, code = "T" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), kind = "onboarding", name = new { en = "Handover" },
            appliesRule = new { conditions = NoObjects }, seq = 1, items = new[] { Item("Hand in the access card", "employee", 0), Item("Welcome the colleague", "manager", 1) },
        }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var (managerEmployment, managerUser) = await o.HireAsync("line_manager");
        var (employment, user) = await o.HireAsync("employee", managerEmployment);
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
            for (var pass = 0; pass < 50 && (await dispatcher.DispatchOnceAsync(_h.Code, Ct)).Count > 0; pass++)
            {
            }
        }

        var mine = (await _h.GetAsync(user, $"{Tasks}?employmentId={employment}", Ct)).Json.GetProperty("items").EnumerateArray().Single();
        var item = mine.GetProperty("id").GetGuid();
        var managers = (await _h.GetAsync(managerUser, $"{Tasks}?employmentId={employment}", Ct)).Json.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid();

        // The employee adds a photograph to their own open item; it is stored without its camera metadata (the position is never kept in a file) and as sensitive.
        var photo = GpsPhoto();
        Assert.True(photo.AsSpan().IndexOf("Exif"u8) >= 0 && photo.AsSpan().IndexOf("TestCam"u8) >= 0, "the test photograph carries its camera block (with the GPS position)");
        var up = await UploadAsync(user, item, photo, "card.jpg", "image/jpeg");
        Assert.True(up.Status == HttpStatusCode.Created, up.Body);
        var stored = await _h.ScalarAsync<bool>("select is_sensitive from doc.files where id = $1", Ct, up.Id!.Value);
        Assert.True(stored);
        using (var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user)))
        {
            var bytes = await client.GetByteArrayAsync(new Uri($"/api/doc/attachments/{up.Id!.Value}/content", UriKind.Relative), Ct);
            Assert.True(bytes.AsSpan().IndexOf("Exif"u8) < 0 && bytes.AsSpan().IndexOf("TestCam"u8) < 0, "the stored picture has no camera metadata");
        }

        // Somebody else's item (the manager's welcome) refuses the employee's file; HR reads the employee's evidence within its scope.
        Assert.NotEqual(HttpStatusCode.Created, (await UploadAsync(user, managers, photo, "x.jpg", "image/jpeg")).Status);
        var listed = await _h.GetAsync(o.Hr, $"/api/doc/attachments?ownerType=hrm.checklist_items&ownerId={item}", Ct);
        Assert.True(listed.Status == HttpStatusCode.OK, listed.Body);
        Assert.Contains(up.Id!.Value.ToString(), listed.Body, StringComparison.Ordinal);

        // Done closes the item: no further file is taken.
        var done = await _h.PostAsync(user, $"{Tasks}/{item}/done", new { note = "Card handed to security" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.NotEqual(HttpStatusCode.Created, (await UploadAsync(user, item, photo, "late.jpg", "image/jpeg")).Status);
    }
}
