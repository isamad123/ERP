using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Documents;

/// <summary>
/// G26, B115 (R-3924; FR-KRN-DOC-02): the list behind the notice of a blocked file. What a file is called is told to whoever may read its record and to the person who sent it; an administrator learns kind, time and, for an ordinary paper, who sent it.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class BlockedFileTests(TenancyFixture fx) : IAsyncLifetime
{
    private DocumentRig _rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _rig = await DocumentRig.StartAsync(fx, Ct);

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private Task<FileAnswer> VirusAsync(Guid user, Guid record, string name, bool sensitive = false) =>
        _rig.UploadAsync(user, record, name, Encoding.ASCII.GetBytes("X5O!P%@AP EICAR test"), Ct, sensitive: sensitive);

    private async Task<JsonElement?> RowAsync(Guid user, Guid file)
    {
        var list = await _rig.GetAsync(user, "/api/doc/attachments/blocked", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Text);
        return list.Json.GetProperty("files").EnumerateArray().Where(f => f.GetProperty("fileId").GetGuid() == file).Select(f => (JsonElement?)f.Clone()).SingleOrDefault();
    }

    private static string? Text(JsonElement? row, string field) => row!.Value.GetProperty(field).GetString();

    [Fact]
    public async Task B115_FR_KRN_DOC_02_the_sender_and_readers_of_the_record_read_the_name_an_administrator_the_kind_the_time_and_the_sender()
    {
        var (sender, reader, stranger, admin) = (await _rig.UserAsync(Ct, "business_user"), await _rig.UserAsync(Ct, "business_user"), await _rig.UserAsync(Ct, "business_user"), await _rig.UserAsync(Ct, "tenant_admin"));
        var record = _rig.Records.Add(_rig.Company, [sender, reader], [sender], [sender]);
        var (plain, secret) = (await VirusAsync(sender, record, "termination of Ali.txt"), await VirusAsync(sender, record, "diagnosis of Ali.txt", sensitive: true));
        var (file, sensitive) = (plain.Json.GetProperty("id").GetGuid(), secret.Json.GetProperty("id").GetGuid());
        var name = await _rig.ScalarAsync<string>("select display_name from iam.users where id = $1", Ct, sender);

        var own = await RowAsync(sender, file);
        Assert.Equal(("termination of Ali.txt", "test.records", true), (Text(own, "fileName"), Text(own, "ownerType"), own!.Value.GetProperty("mine").GetBoolean()));
        Assert.Equal("diagnosis of Ali.txt", Text(await RowAsync(sender, sensitive), "fileName"));

        // The administrator: no name of a file; the sender of an ordinary paper only.
        var seen = await RowAsync(admin, file);
        Assert.Equal((null, "test.records", name), (Text(seen, "fileName"), Text(seen, "ownerType"), Text(seen, "sentBy")));
        var hidden = await RowAsync(admin, sensitive);
        Assert.Equal((null, "test.records", null), (Text(hidden, "fileName"), Text(hidden, "ownerType"), Text(hidden, "sentBy")));
        Assert.DoesNotContain("Ali", (await _rig.GetAsync(admin, "/api/doc/attachments/blocked", Ct)).Text, StringComparison.Ordinal);

        // Somebody who reads the record but looks after no files sees nothing here, nor does a stranger; an administrator who may read the record reads the names.
        Assert.Null(await RowAsync(reader, file));
        Assert.Null(await RowAsync(stranger, file));
        var both = await _rig.UserAsync(Ct, "tenant_admin");
        var shared = _rig.Records.Add(_rig.Company, [sender, both], [sender]);
        var third = (await VirusAsync(sender, shared, "offer.txt")).Json.GetProperty("id").GetGuid();
        Assert.Equal("offer.txt", Text(await RowAsync(both, third), "fileName"));
        WebAnswers.Same("blocked-file-hidden", hidden!.Value);
        WebAnswers.Same("blocked-file-own", own.Value);
    }

    [Fact]
    public async Task B115_FR_KRN_NTF_01_the_notice_of_a_blocked_file_names_the_virus_and_leads_to_the_list()
    {
        var sender = await _rig.UserAsync(Ct, "business_user");
        var record = _rig.Records.Add(_rig.Company, [sender], [sender]);
        var file = (await VirusAsync(sender, record, "salary of Ali.txt")).Json.GetProperty("id").GetGuid();
        var raised = await _rig.ScalarAsync<string>("select payload::text from job.outbox_messages where event_type = 'kernel.alert.raised' and payload::text like '%' || $1 || '%'", Ct, file.ToString());
        Assert.Contains("Test.EICAR", raised, StringComparison.Ordinal);
        Assert.DoesNotContain("Ali", raised, StringComparison.Ordinal);
    }
}
