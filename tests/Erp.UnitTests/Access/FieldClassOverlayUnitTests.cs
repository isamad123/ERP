using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Infrastructure.Access;

namespace Erp.UnitTests.Access;

/// <summary>
/// Slice S1.74a (FR-ADM-SEC-05, R-1266), review S1.74a1 M1: a class an administrator gives a field only tightens it. A role's field level under a raised class is the
/// stricter of its levels under the design class and the given class, so a role that masks personal data and has no rule for restricted data keeps the field masked.
/// </summary>
public sealed class FieldClassOverlayUnitTests
{
    private const string Resource = "hrm.persons";

    [Fact]
    public void FR_ADM_SEC_05_review_M1_raising_personal_to_restricted_never_opens_a_field_a_role_masks_as_personal()
    {
        var role = new RoleRules();
        role.Fields[(RoleRules.AnyResource, RoleRules.ClassPrefix + "personal")] = FieldAccessLevel.Masked;

        // Before the raise: the design class personal applies (masked).
        Assert.Equal(FieldAccessLevel.Masked, role.FieldLevel(Resource, "birth_date", "personal"));
        // After the raise to restricted: no restricted rule would mean editable, but the stricter of the two levels applies.
        Assert.Equal(FieldAccessLevel.Masked, role.FieldLevel(Resource, "birth_date", "restricted", designClass: "personal"));
    }

    [Fact]
    public void FR_ADM_SEC_05_review_M1_a_raise_tightens_when_the_given_class_is_stricter()
    {
        var role = new RoleRules();
        role.Fields[(RoleRules.AnyResource, RoleRules.ClassPrefix + "personal")] = FieldAccessLevel.ReadOnly;
        role.Fields[(RoleRules.AnyResource, RoleRules.ClassPrefix + "restricted")] = FieldAccessLevel.Hidden;
        Assert.Equal(FieldAccessLevel.Hidden, role.FieldLevel(Resource, "birth_date", "restricted", designClass: "personal"));

        // A field with no design class: the given class's level, the same rule as for a shipped class.
        Assert.Equal(FieldAccessLevel.Hidden, role.FieldLevel("org.locations", "region_code", "restricted", designClass: null));
        // A role's own rule for the exact field is a deliberate grant and stays what it was before the class was given.
        role.Fields[(Resource, "birth_date")] = FieldAccessLevel.ReadOnly;
        Assert.Equal(FieldAccessLevel.ReadOnly, role.FieldLevel(Resource, "birth_date", "restricted", designClass: "personal"));
    }

    [Fact]
    public void FR_ADM_SEC_05_review_M1_the_overlay_keeps_the_design_class_beside_the_given_one()
    {
        var catalog = new FieldCatalog(Resource, [new FieldInfo("birth_date", "BirthDate", "personal"), new FieldInfo("code", "Code", null)]);
        var overlay = new FieldClassOverlay(new Dictionary<(string Resource, string Key), string> { [(Resource, "birth_date")] = "restricted", [(Resource, "code")] = "personal" });
        var applied = overlay.Apply(catalog);
        Assert.Equal(("restricted", "personal"), (applied[0].FieldClass, applied[0].DesignClass));
        Assert.Equal(("personal", (string?)null), (applied[1].FieldClass, applied[1].DesignClass));
    }

    /// <summary>R-3202: a column that keeps a copy of a classed value has the class too; a class of its own stays, and a column that copies several fields takes the class fewest people may read.</summary>
    [Fact]
    public void FR_ADM_SEC_05_R3202_a_copy_of_a_classed_value_has_the_class_of_the_original()
    {
        var copies = new FieldCopies([new("t.job", "grade", "t.batch", "old_value"), new("t.job", "title", "t.batch", "old_value"), new("t.job", "title", "t.batch", "note"), new("t.job", "unit", "t.batch", "other")]);
        var classes = new FieldClassOverlay(new Dictionary<(string, string), string>
        {
            [("t.job", "grade")] = "personal", [("t.job", "title")] = "salary", [("t.batch", "note")] = "restricted",
        }).With(copies);

        Assert.Equal("salary", classes.ClassOf("t.batch", "old_value"));
        Assert.Equal("restricted", classes.ClassOf("t.batch", "note"));
        Assert.Null(classes.ClassOf("t.batch", "other"));
        Assert.Equal(["grade", "title"], classes.KeysOf("t.job").Order(StringComparer.Ordinal));
        var none = new FieldClassOverlay(new Dictionary<(string, string), string>());
        Assert.True(none.With(copies).IsEmpty);
    }
}
