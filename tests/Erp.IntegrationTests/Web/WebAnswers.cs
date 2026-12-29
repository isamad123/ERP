using System.Text.Json;
using System.Text.Json.Nodes;

namespace Erp.IntegrationTests.Web;

/// <summary>
/// Real answers of the server that the web tests feed to their pages (slice G22, R-3441): <c>tests/WebAnswers/&lt;name&gt;.json</c>. An integration test compares what the server
/// answers with the file: the same fields, the same kind of value in each (an object is not a text, an id is not "none") and the same words. So a page is never tested with an
/// answer the server does not give. After a wanted change of an answer run the test with <c>ERP_WRITE_WEB_ANSWERS=1</c>, read the difference and commit the file.
/// </summary>
internal static class WebAnswers
{
    /// <summary>Compares <paramref name="answer"/> with the file. The values of the fields named in <paramref name="words"/> are words of a closed list and must be the same; of every other value only the kind counts.</summary>
    public static void Same(string name, JsonElement answer, params string[] words)
    {
        var path = Path.Combine(Root(), "tests", "WebAnswers", name + ".json");
        if (Environment.GetEnvironmentVariable("ERP_WRITE_WEB_ANSWERS") == "1")
        {
            File.WriteAllText(path, JsonNode.Parse(answer.GetRawText())!.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
        }

        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var differences = new List<string>();
        Compare(file.RootElement, answer, "$", null, words, differences);
        Assert.True(differences.Count == 0, $"The server's answer is no longer tests/WebAnswers/{name}.json, with which the page is tested:\n{string.Join('\n', differences)}");
    }

    private static void Compare(JsonElement file, JsonElement answer, string at, string? field, string[] words, List<string> differences)
    {
        if (Kind(file) != Kind(answer))
        {
            differences.Add($"{at}: {Kind(file)} in the file, {Kind(answer)} in the answer");
            return;
        }

        switch (file.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var name in file.EnumerateObject().Select(p => p.Name).Union(answer.EnumerateObject().Select(p => p.Name)))
                {
                    if (!file.TryGetProperty(name, out var was) || !answer.TryGetProperty(name, out var now))
                    {
                        differences.Add($"{at}.{name}: only in {(answer.TryGetProperty(name, out _) ? "the answer" : "the file")}");
                        continue;
                    }

                    Compare(was, now, $"{at}.{name}", name, words, differences);
                }

                break;
            case JsonValueKind.Array:
                if (file.GetArrayLength() != answer.GetArrayLength())
                {
                    differences.Add($"{at}: {file.GetArrayLength()} entries in the file, {answer.GetArrayLength()} in the answer");
                    break;
                }

                for (var i = 0; i < file.GetArrayLength(); i++)
                {
                    Compare(file[i], answer[i], $"{at}[{i}]", field, words, differences);
                }

                break;
            default:
                if (field is not null && words.Contains(field) && file.GetRawText() != answer.GetRawText())
                {
                    differences.Add($"{at}: {file.GetRawText()} in the file, {answer.GetRawText()} in the answer");
                }

                break;
        }
    }

    private static string Kind(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? "Boolean" : value.ValueKind.ToString();

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Erp.sln not found");
    }
}
