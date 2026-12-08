using Erp.BuildingBlocks.Application.Security;
using Erp.CodeGen;
using Erp.CodeGen.Design;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.Generated;

namespace Erp.UnitTests.Privacy;

/// <summary>
/// R-533 (product owner's ruling of 2026-12-08; GHR-02, GHR-05, spec 03 R-21): the names of a person and of a relative are classed personal, marked as names in
/// the field catalogue, and the access log's name rule (R-600) records a list that shows only names once per user, table and day, everything else every time.
/// </summary>
public sealed class NameClassificationUnitTests
{
    private static readonly string Root = RepositoryRoot.Find(AppContext.BaseDirectory);

    private static readonly ResourceCatalog Resources = new([.. KernelResourceCatalog.All, .. HrmResourceCatalog.All]);

    [Fact]
    public void R_533_GHR_02_the_names_of_persons_and_relatives_are_personal_names_in_the_field_catalogue_and_the_change_log_catalogue()
    {
        foreach (var name in new[] { "first_name", "middle_name", "last_name", "name_local", "father_or_spouse_name" })
        {
            var field = PersonAccess.Fields.Find(name);
            Assert.NotNull(field);
            Assert.Equal("personal", field.FieldClass);
            Assert.True(field.IsName, name);
        }

        var relative = PersonRelationAccess.Fields.Find("full_name");
        Assert.NotNull(relative);
        Assert.Equal("personal", relative.FieldClass);
        Assert.True(relative.IsName);
        Assert.False(PersonAccess.Fields.Find("date_of_birth")!.IsName); // personal, but not a name: logged every time

        // The change log finds the person of each row, so the values are kept under the person's key (spec 03 R-21).
        var persons = HrmAuditCatalog.All.Single(a => a.Table == "hrm.persons");
        Assert.Equal("personal", persons.FieldClasses!["first_name"]);
        Assert.NotNull(persons.PersonColumn);
        var relations = HrmAuditCatalog.All.Single(a => a.Table == "hrm.person_relations");
        Assert.Equal("personal", relations.FieldClasses!["full_name"]);
        Assert.NotNull(relations.PersonColumn);
    }

    [Fact]
    public void R_600_GHR_02_a_list_viewed_on_screen_that_shows_only_names_is_the_once_a_day_case()
    {
        Assert.True(SensitiveAccessLog.IsNameList(Resources, "hrm.persons", null, ["first_name", "last_name"], "view"));
        Assert.True(SensitiveAccessLog.IsNameList(Resources, "hrm.person_relations", null, ["full_name"], "view"));
    }

    [Theory]
    [InlineData("hrm.persons", true, "first_name", "view")] // one record: every time
    [InlineData("hrm.persons", false, "first_name,date_of_birth", "view")] // another classed field shown: every time
    [InlineData("hrm.persons", false, "first_name", "export")] // an export: every time
    [InlineData("hrm.persons", false, "first_name", "print")] // a print: every time
    [InlineData("hrm.pay_results", false, "gross", "view")] // not a name
    [InlineData("hrm.unknown_table", false, "first_name", "view")] // a table the host does not know: every time
    public void R_600_GHR_02_a_record_an_export_a_print_and_any_other_classed_field_are_recorded_every_time(string resource, bool oneRecord, string fields, string action)
    {
        Assert.False(SensitiveAccessLog.IsNameList(Resources, resource, oneRecord ? Guid.CreateVersion7() : null, fields.Split(','), action));
        Assert.False(SensitiveAccessLog.IsNameList(null, "hrm.persons", null, ["first_name"], "view")); // a host without the catalogue records every time
    }

    [Fact]
    public void R_600_the_generator_refuses_names_on_a_column_that_is_not_classed_personal()
    {
        var folder = Directory.CreateTempSubdirectory("erp-r533-design-").FullName;
        try
        {
            foreach (var file in Directory.GetFiles(Path.Combine(Root, "docs", "data-design"), "*.yaml"))
            {
                File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            }

            var people = Path.Combine(folder, "hrm-people.yaml");
            var text = File.ReadAllText(people);
            Assert.Contains("names: [full_name]", text, StringComparison.Ordinal);
            File.WriteAllText(people, text.Replace("names: [full_name]", "names: [full_name, relation]", StringComparison.Ordinal));
            var error = Assert.Throws<DesignException>(() => DesignLoader.Load(folder, Path.Combine(Root, "tools", "Erp.CodeGen")));
            Assert.Contains("not classed personal", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
