using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.ImportCentre;

/// <summary>
/// G26, B114 (R-3922; FR-ADM-USR-02, FR-KRN-INT-03): the form, the interface and the file of users ask the same check of the e-mail address and the time zone, and a wrong value that is stored
/// already stands in the way of nothing but itself.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class UserValuesTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string EmailInvalid = "errors.user.email_invalid";
    private const string ZoneInvalid = "errors.user.time_zone_invalid";

    private ImportRig _rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _rig = await ImportRig.StartAsync(fx, Ct);

    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    private static string Name() => "uv" + Guid.NewGuid().ToString("N")[..10];

    private static object Body(string name, string email, string zone) => new { username = name, email, displayName = "Person " + name, language = "en", timeZone = zone };

    [Fact]
    public async Task B114_FR_KRN_INT_03_a_file_of_users_names_the_column_of_a_wrong_address_or_time_zone_and_saves_neither()
    {
        var (a, b, c) = (Name(), Name(), Name());
        var csv = $"username,email,display_name,company,language,time_zone,access_valid_to\r\n{a},nomail,Person A,,en,Asia/Karachi,\r\n{b},{b}@import.test,Person B,,en,Mars/City,\r\n{c},{c}@import.test,Person C,,en,Asia/Karachi,\r\n";
        var (id, batch) = await _rig.UploadAndValidateAsync("users", "users.csv", Encoding.UTF8.GetBytes(csv), Ct);
        Assert.Equal((1, 2), (batch.GetProperty("okRows").GetInt32(), batch.GetProperty("errorRows").GetInt32()));
        var errors = (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=10", Ct)).Text;
        Assert.Contains(EmailInvalid, errors, StringComparison.Ordinal);
        Assert.Contains(ZoneInvalid, errors, StringComparison.Ordinal);
        Assert.Contains("\"time_zone\"", errors, StringComparison.Ordinal);

        await _rig.CommitAsync(id, Ct, skipErrors: true);
        Assert.Equal(1L, await _rig.ScalarAsync<long>("select count(*) from iam.users where username = any($1)", Ct, (object)new[] { a, b, c }));
    }

    [Fact]
    public async Task B114_FR_ADM_USR_02_the_interface_refuses_what_the_file_refuses()
    {
        foreach (var (email, zone, key) in new[]
        {
            ("nomail", "Asia/Karachi", EmailInvalid), ("Ali <ali@import.test>", "Asia/Karachi", EmailInvalid), ("ali@", "Asia/Karachi", EmailInvalid), ("a@import.test, b@import.test", "Asia/Karachi", EmailInvalid),
            ("ok@import.test", "Mars/City", ZoneInvalid), ("ok@import.test", " ", ZoneInvalid),
        })
        {
            var refused = await _rig.PostJsonAsync("/api/iam/users", Body(Name(), email, zone), Ct);
            Assert.True(refused.Status == HttpStatusCode.BadRequest && refused.Text.Contains(key, StringComparison.Ordinal), $"{email} {zone}: {refused.Text}");
        }

        var name = Name();
        Assert.Equal(HttpStatusCode.Created, (await _rig.PostJsonAsync("/api/iam/users", Body(name, name + "@import.test", "Asia/Dubai"), Ct)).Status);
    }

    [Fact]
    public async Task B114_a_wrong_value_from_before_is_read_stands_in_no_other_changes_way_and_can_be_put_right()
    {
        var name = Name();
        var created = await _rig.PostJsonAsync("/api/iam/users", Body(name, name + "@import.test", "Asia/Karachi"), Ct);
        var id = created.Json.GetProperty("id").GetGuid();
        await _rig.ExecAsync("update iam.users set email = $2, time_zone = 'Mars/City' where id = $1", Ct, id, name + "-nomail");

        async Task<JsonObject> RowAsync()
        {
            var read = await _rig.GetAsync($"/api/iam/users/{id}", Ct);
            Assert.Equal(HttpStatusCode.OK, read.Status);
            return JsonNode.Parse(read.Json.GetRawText())!.AsObject();
        }

        // Another field is changed while both wrong values stand.
        var row = await RowAsync();
        Assert.Equal("Mars/City", row["timeZone"]!.GetValue<string>());
        row["displayName"] = "Renamed";
        var other = await _rig.PutJsonAsync($"/api/iam/users/{id}", row, Ct);
        Assert.True(other.Status == HttpStatusCode.OK, other.Text);

        // Another wrong value is refused, the right one is taken.
        row = await RowAsync();
        row["timeZone"] = "Venus/City";
        Assert.Contains(ZoneInvalid, (await _rig.PutJsonAsync($"/api/iam/users/{id}", row, Ct)).Text, StringComparison.Ordinal);
        row["timeZone"] = "Asia/Karachi";
        Assert.Equal(HttpStatusCode.OK, (await _rig.PutJsonAsync($"/api/iam/users/{id}", row, Ct)).Status);
        var email = await _rig.PostJsonAsync($"/api/iam/users/{id}/email", new { email = name + "@import.test", reason = "typing mistake" }, Ct);
        Assert.True(email.Status is HttpStatusCode.OK or HttpStatusCode.NoContent, email.Text);
        Assert.Equal(name + "@import.test", await _rig.ScalarAsync<string>("select email from iam.users where id = $1", Ct, id));
    }
}
