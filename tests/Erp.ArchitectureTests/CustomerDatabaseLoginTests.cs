using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// Whatever works in a customer's database works there with a login of the customer (slice X2, review point R-3771): the login of the server makes, names and drops databases and logins, nothing else.
/// </summary>
public sealed partial class CustomerDatabaseLoginTests
{
    [Fact]
    public void X2_R3771_the_credential_of_a_server_is_read_in_one_place_and_opens_the_server_only()
    {
        var root = Path.Combine(RepositoryLayout.Root, "src");
        var readers = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".g.cs", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f) is var text && (text.Contains(".AdminSecretRef", StringComparison.Ordinal) || text.Contains(".CredentialAsync(cluster", StringComparison.Ordinal)))
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["ClusterAdministrator.cs", "ClusterCredentials.cs"], readers);

        var administrator = File.ReadAllText(Path.Combine(root, "Platform", "Erp.Kernel.Infrastructure", "ControlPlane", "Provisioning", "ClusterAdministrator.cs"));
        Assert.Equal(["OpenAsync(cluster, \"postgres\", credential", "OpenAsync(cluster, database, await OwnerAsync("], Opens().Matches(administrator).Select(m => m.Value));
    }

    /// <summary>The scripts of one machine do the same with a login made for the run, which has the rights of the database's owner.</summary>
    [Theory]
    [InlineData("server/backup.sh")]
    [InlineData("server/restore.sh")]
    [InlineData("put-in-service.sh")]
    [InlineData("instances.sh")]
    public void X2_R3771_the_operator_scripts_work_in_a_customers_database_with_its_owners_rights(string script)
    {
        var lines = File.ReadAllLines(Path.Combine([RepositoryLayout.Root, "build", "release", .. script.Split('/')]));
        var inside = lines.Where(l => !l.TrimStart().StartsWith('#') && !l.StartsWith("server() {", StringComparison.Ordinal) && !l.StartsWith("control() {", StringComparison.Ordinal) && Inside().IsMatch(l)).ToList();
        Assert.NotEmpty(inside);
        Assert.All(inside, l => Assert.True(l.Contains("as_guest ", StringComparison.Ordinal) || l.Contains("-U \"$GUEST\"", StringComparison.Ordinal), l));
    }

    [GeneratedRegex("OpenAsync\\(cluster, (?:\"postgres\", credential|database, await OwnerAsync\\()")]
    private static partial Regex Opens();

    /// <summary>psql, pg_dump or pg_restore on a database other than the server's own.</summary>
    [GeneratedRegex("(?:(?:psql|pg_dump|pg_restore)\\b.*-d \"\\$|\\bserver \"\\$)")]
    private static partial Regex Inside();
}
