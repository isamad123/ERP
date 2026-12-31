using System.Text.RegularExpressions;

namespace Erp.IntegrationTests.Web;

/// <summary>
/// An answer without its record numbers and moments: a test that looks for an amount that must not be shown would else find its digits by chance inside an id, as "12000" in "...-5712000a3ed4".
/// </summary>
internal static partial class Answers
{
    public static string WithoutIds(string body) => IdOrMoment().Replace(body, "*");

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?")]
    private static partial Regex IdOrMoment();
}
