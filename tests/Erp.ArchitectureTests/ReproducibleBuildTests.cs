using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// The release is byte for byte reproducible (slice S1.53b, ruling Q7; CR-196, R-1880). The .NET logging source generator writes the classes that use
/// <c>[LoggerMessage]</c> in an order that changes from one compilation to the next, so a project with two of them gives a different library each time.
/// A project therefore keeps the attribute in one class at most; any other class uses <c>LoggerMessage.Define</c>, which is what the generator writes.
/// </summary>
public sealed partial class ReproducibleBuildTests
{
    [Fact]
    public void R_1880_each_project_uses_the_logging_generator_in_one_class_at_most()
    {
        var offenders = new List<string>();
        foreach (var project in ProductAssemblies.Product)
        {
            var classes = Sources(project)
                .SelectMany(ClassesUsingTheGenerator)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            if (classes.Count > 1)
            {
                offenders.Add($"{project.Name}: {string.Join(", ", classes)}");
            }
        }

        Assert.True(offenders.Count == 0, "[LoggerMessage] in more than one class of a project (use LoggerMessage.Define): " + string.Join("; ", offenders));
    }

    [Fact]
    public void R_1880_the_check_sees_each_class_that_uses_the_generator()
    {
        const string Source = """
            public sealed partial class First
            {
                [LoggerMessage(Level = LogLevel.Warning, Message = "a")]
                private static partial void A(ILogger logger);
            }

            internal static partial class Second
            {
                [Microsoft.Extensions.Logging.LoggerMessage(EventId = 1, Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "b")]
                private static partial void B(ILogger logger);
            }

            public sealed class Third
            {
                private static readonly Action<ILogger, Exception?> C = LoggerMessage.Define(LogLevel.Error, 1, "c");
            }
            """;

        Assert.Equal(["First", "Second"], ClassesUsingTheGenerator(Source));
    }

    private static IEnumerable<string> Sources(ProjectInfo project)
    {
        var file = Directory.EnumerateFiles(RepositoryLayout.Root, project.Name + ".csproj", SearchOption.AllDirectories).Single();
        var folder = Path.GetDirectoryName(file)!;
        var separator = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separator}obj{separator}", StringComparison.Ordinal) && !f.Contains($"{separator}bin{separator}", StringComparison.Ordinal))
            .Select(File.ReadAllText);
    }

    private static IEnumerable<string> ClassesUsingTheGenerator(string source)
    {
        var current = string.Empty;
        var found = new List<string>();
        foreach (Match match in ClassOrAttribute().Matches(source))
        {
            if (match.Groups["name"].Success)
            {
                current = match.Groups["name"].Value;
            }
            else if (!found.Contains(current))
            {
                found.Add(current);
            }
        }

        return found;
    }

    [GeneratedRegex(@"^[ \t]*(?:(?:public|internal|private|protected|sealed|static|abstract|partial|file)[ \t]+)*class[ \t]+(?<name>\w+)|^[ \t]*\[(?:[\w.]+\.)?LoggerMessage(?:Attribute)?\(", RegexOptions.Multiline)]
    private static partial Regex ClassOrAttribute();
}
