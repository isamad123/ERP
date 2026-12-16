using System.Text.Json.Nodes;
using Erp.Kernel.Infrastructure.Packs;

namespace Erp.UnitTests.Packs;

/// <summary>
/// Slice S1.74a (FR-ADM-ROL-12, R-1263), review S1.74a1 M3: a pack upgrade never widens a role people hold. More permissions, any change of a data scope, a field rule
/// removed or opened, or a new field rule that is not hidden all count as widening (the installer then refuses while the role is held); narrowing does not.
/// </summary>
public sealed class RolePackUnitTests
{
    private static JsonObject Role(string[] permissions, (string Resource, string Scope)[] scopes, (string Resource, string Field, string Access)[] fields) => new()
    {
        ["permissions"] = new JsonArray([.. permissions.Select(p => (JsonNode)p)]),
        ["scopes"] = new JsonObject(scopes.Select(s => KeyValuePair.Create(s.Resource, (JsonNode?)s.Scope))),
        ["fields"] = new JsonArray([.. fields.Select(f => (JsonNode)new JsonObject { ["resource"] = f.Resource, ["field"] = f.Field, ["access"] = f.Access })]),
    };

    private static readonly JsonObject Installed = Role(["hrm.persons.read"], [("hrm.persons", "own_unit")], [("hrm.persons", "birth_date", "masked")]);

    [Fact]
    public void FR_ADM_ROL_12_review_M3_the_same_role_or_a_narrower_one_does_not_widen()
    {
        Assert.False(RoleHandler.Widens(Installed, Role(["hrm.persons.read"], [("hrm.persons", "OWN_UNIT")], [("hrm.persons", "birth_date", "masked")])));
        Assert.False(RoleHandler.Widens(Installed, Role([], [("hrm.persons", "own_unit")], [("hrm.persons", "birth_date", "hidden")])));
        Assert.False(RoleHandler.Widens(Installed, Role(["hrm.persons.read"], [("hrm.persons", "own_unit")], [("hrm.persons", "birth_date", "masked"), ("hrm.persons", "cnic", "hidden")])));
    }

    [Theory]
    [InlineData("permission")]
    [InlineData("scope_changed")]
    [InlineData("scope_added")]
    [InlineData("scope_removed")]
    [InlineData("field_opened")]
    [InlineData("field_removed")]
    [InlineData("field_added_open")]
    public void FR_ADM_ROL_12_review_M3_every_way_of_giving_more_is_widening(string how)
    {
        var wanted = how switch
        {
            "permission" => Role(["hrm.persons.read", "hrm.persons.update"], [("hrm.persons", "own_unit")], [("hrm.persons", "birth_date", "masked")]),
            "scope_changed" => Role(["hrm.persons.read"], [("hrm.persons", "all")], [("hrm.persons", "birth_date", "masked")]),
            "scope_added" => Role(["hrm.persons.read"], [("hrm.persons", "own_unit"), ("hrm.employments", "all")], [("hrm.persons", "birth_date", "masked")]),
            "scope_removed" => Role(["hrm.persons.read"], [], [("hrm.persons", "birth_date", "masked")]),
            "field_opened" => Role(["hrm.persons.read"], [("hrm.persons", "own_unit")], [("hrm.persons", "birth_date", "read_only")]),
            "field_removed" => Role(["hrm.persons.read"], [("hrm.persons", "own_unit")], []),
            _ => Role(["hrm.persons.read"], [("hrm.persons", "own_unit")], [("hrm.persons", "birth_date", "masked"), ("hrm.compensation_assignments", "class:salary", "masked")]),
        };
        Assert.True(RoleHandler.Widens(Installed, wanted), how);
    }
}
