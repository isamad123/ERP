using Erp.Hrm.Application.SelfService;

namespace Erp.UnitTests.SelfService;

[Trait("Requirement", "FR-HRM-MOB-141")]
public sealed class DirectoryMatchTests
{
    [Theory]
    [InlineData("zar", "zar%")]
    [InlineData("50%_a\\", "50\\%\\_a\\\\%")]
    public void FR_HRM_MOB_141_the_pattern_is_a_prefix_with_wildcards_escaped(string term, string pattern) => Assert.Equal(pattern, DirectoryMatch.Pattern(term));

    [Theory]
    [InlineData("Zarqa Bibi Qureshi", "zar", true)]
    [InlineData("Zarqa Bibi Qureshi", "bib", true)]
    [InlineData("Zarqa Bibi Qureshi", "rqa", false)]
    [InlineData(null, "zar", false)]
    [InlineData("Zarqa", "", false)]
    public void FR_HRM_MOB_141_a_word_of_the_name_starts_with_the_term(string? name, string term, bool found) => Assert.Equal(found, DirectoryMatch.Starts(name, term));
}
