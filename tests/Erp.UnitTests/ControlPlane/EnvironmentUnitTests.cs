using Erp.Kernel.Application.ControlPlane.Masking;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Domain.ControlPlane;

namespace Erp.UnitTests.ControlPlane;

/// <summary>
/// Pure rules of slice S1.63b: runtime codes of copies (R-751), the masking values (R-759: deterministic per copy, shape kept, valid IBANs, never the original),
/// profile checks and the console's duties of environments and support (R-756, R-760).
/// </summary>
public sealed class EnvironmentUnitTests
{
    [Theory]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    [InlineData("acme", "production", "acme")]
    [InlineData("acme", "uat", "acme-uat")]
    [InlineData("acme", "sandbox", "acme-sandbox")]
    public void FR_KRN_TEN_05_a_copy_runs_under_its_own_runtime_code_and_splits_back(string customer, string env, string runtime)
    {
        Assert.Equal(runtime, EnvironmentCodes.Of(customer, env));
        var (back, kind) = EnvironmentCodes.Split(runtime);
        Assert.Equal(customer, back);
        Assert.Equal(env == "production" ? null : env, kind);
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    public void FR_KRN_TEN_05_a_code_with_another_suffix_is_a_production_code() =>
        Assert.Equal(("acme-test", (string?)null), EnvironmentCodes.Split("acme-test"));

    [Fact]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    public void FR_KRN_TEN_05_masking_is_deterministic_inside_a_copy_and_different_between_copies()
    {
        var one = new MaskingValues(MaskingValues.NewSecret());
        var other = new MaskingValues(MaskingValues.NewSecret());
        Assert.Equal(one.Name("Ayesha Siddiqui"), one.Name("Ayesha Siddiqui"));
        Assert.Equal(one.Email("a.siddiqui@corp.example"), one.Email("a.siddiqui@corp.example"));
        Assert.NotEqual(one.Shape("35202-1234567-1"), other.Shape("35202-1234567-1"));
        Assert.DoesNotContain("siddiqui", one.Email("a.siddiqui@corp.example"), StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("@" + MaskingValues.EmailDomain, one.Email("a.siddiqui@corp.example"), StringComparison.Ordinal);
    }

    /// <summary>G31 (R-3502): which columns an entry of a profile's list of nobody's data names.</summary>
    [Theory]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    [InlineData("ref.banks.name_i18n", "ref.banks", "name_i18n", true)]
    [InlineData("ref.banks.name_i18n", "ref.banks", "name", false)]
    [InlineData("ref.banks.name_i18n", "org.banks", "name_i18n", false)]
    [InlineData("*.name_i18n", "org.org_units", "name_i18n", true)]
    [InlineData("*.code", "hrm.employment_events", "reason_code", false)]
    [InlineData("*.*_code", "hrm.employment_events", "reason_code", true)]
    [InlineData("*.*_code", "hrm.grades", "code", false)]
    public void FR_KRN_TEN_05_G31_an_entry_of_nobodys_data_names_a_column_or_a_kind_of_column(string entry, string table, string column, bool named) =>
        Assert.Equal(named, NobodyColumns.Names(entry, table, column));

    [Theory]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    [InlineData("""{"things": ["ref.banks.code"], "businesses": []}""", "say why")]
    [InlineData("""{"reason": "names of things", "things": ["banks"]}""", "is not schema.table.column")]
    [InlineData("""{"reason": "names of things", "things": ["*"]}""", "is not schema.table.column")]
    [InlineData("""{"reason": "names of things", "things": ["*.*"]}""", "is not schema.table.column")]
    [InlineData("""{"reason": "names of things", "things": ["ref.banks.code"], "businesses": ["ref.banks.code"]}""", "is in both lists")]
    [InlineData("""{"reason": "names of things", "businesses": ["*.name_i18n"]}""", "is named one by one")]
    [InlineData("""{"reason": "names of things", "things": ["ref.banks.note"]}""", "people write in it in their own words")]
    [InlineData("""{"reason": "names of things", "things": ["ref.banks.change_reason"], "reasons": {"ref.banks.change_reason": " "}}""", "people write in it in their own words")]
    [InlineData("""{"reason": "names of things", "things": ["ref.banks.body_i18n"]}""", "people write in it in their own words")]
    [InlineData("""{"reason": "names of things", "things": ["*.description_i18n"], "reasons": {"*.description_i18n": "the product's own words"}}""", "people write in it in their own words")]
    [InlineData("""{"reason": "names of things", "things": ["ref.banks.code"], "reasons": {"ref.banks.note": "the product's own words"}}""", "which is not listed")]
    public void FR_KRN_TEN_05_G31_a_profile_with_a_broken_list_of_nobodys_data_is_refused(string nobody, string problem)
    {
        var refused = Assert.Throws<FormatException>(() => MaskingProfile.Parse($$$"""{"module": "kernel", "version": 9, "nobody": {{{nobody}}}, "tables": {}}"""));
        Assert.Contains(problem, refused.Message, StringComparison.Ordinal);
    }

    /// <summary>Review G31 M1 (R-3591): a listed column people write in has a reason of its own; a rule for some rows only goes with a text, json or null rule.</summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    public void FR_KRN_TEN_05_G31_a_written_column_is_listed_with_its_own_reason_and_a_rule_for_some_rows_names_them()
    {
        var listed = MaskingProfile.Parse("""{"module": "kernel", "version": 9, "nobody": {"reason": "names of things", "things": ["ref.banks.note"], "reasons": {"ref.banks.note": "shipped with the product"}}, "tables": {}}""");
        Assert.Equal("shipped with the product", listed.Nobody.Reasons["ref.banks.note"]);
        static string Rule(string strategy, string values) => """{"module": "kernel", "version": 9, "tables": {"cfg.setting_values": {"columns": {"value": {"strategy": "STRATEGY", "when": {"column": "setting_key", "in": [VALUES]}}}}}}"""
            .Replace("STRATEGY", strategy, StringComparison.Ordinal).Replace("VALUES", values, StringComparison.Ordinal);
        Assert.Equal("a.b", Assert.Single(MaskingProfile.Parse(Rule("json_text", "\"a.b\"")).Tables.Single().Columns.Single().When!.In));
        Assert.Contains("when names at least one value", Assert.Throws<FormatException>(() => MaskingProfile.Parse(Rule("json_text", string.Empty))).Message, StringComparison.Ordinal);
        Assert.Contains("goes with a text, json or null rule only", Assert.Throws<FormatException>(() => MaskingProfile.Parse(Rule("email", "\"a.b\""))).Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Review G31 M1: the settings are codes and numbers the product reads, and a few texts an administrator writes in their own words. A new setting of type text is one or the other: it is masked in a test
    /// copy (<c>when</c> of <c>cfg.setting_values</c> and of its history), or it stands here because nobody can be named in it.
    /// </summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    public void FR_KRN_TEN_05_G31_every_setting_of_free_text_is_masked_in_a_copy_or_reviewed()
    {
        string[] nobody =
        [
            "cfg.branding.accent_colour", "cfg.branding.accent_text_colour", "cfg.branding.logo_file_id", "cfg.branding.product_name", "cfg.map.tile_attribution", "cfg.map.tile_url", "doc.scan.mode",
            "hrm.idcard.verify_base_url", "hrm.loan.benchmark_table", "hrm.pay.minimum_wage_component_flag", "hrm.pay.minimum_wage_table", "hrm.rec.privacy_notice_version", "hrm.trail.legal_review_on",
            "itg.mobile.current_version.android", "itg.mobile.min_version.android", "org.time_zone",
            "ntf.email.reply_to", // an e-mail address: the search for addresses covers it, whoever's it is
        ];
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        string[] access = [Path.Combine(dir!.FullName, "src/Platform/Erp.Kernel.Infrastructure/Access"), Path.Combine(dir.FullName, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access")];
        var texts = access.SelectMany(a =>
        {
            using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(a, "settings.g.json")));
            return manifest.RootElement.GetProperty("settings").EnumerateArray().Where(s => s.GetProperty("type").GetString() == "text").Select(s => s.GetProperty("key").GetString()!).ToArray();
        }).ToHashSet(StringComparer.Ordinal);
        var tables = MaskingProfile.Parse(File.ReadAllText(Path.Combine(access[0], "masking-profile.json"))).Tables;
        var rules = tables.Where(t => t.Table is "cfg.setting_values" or "cfg.setting_value_history").SelectMany(t => t.Columns).Where(c => c.Column.EndsWith("value", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, rules.Length);
        Assert.All(rules, rule => Assert.Equal(texts.Except(nobody, StringComparer.Ordinal).Order(StringComparer.Ordinal), rule.When!.In.Order(StringComparer.Ordinal)));
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    public void FR_KRN_TEN_05_G31_a_name_whose_words_are_not_searched_together_says_why()
    {
        var refused = Assert.Throws<FormatException>(() => MaskingProfile.Parse("""{"module": "kernel", "version": 9, "tables": {"iam.users": {"columns": {"display_name": {"strategy": "name", "pairs": false}}}}}"""));
        Assert.Contains("says why it is off", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    [InlineData("35202-1234567-1")]
    [InlineData("+92 300 1234567")]
    [InlineData("AB12cd")]
    [InlineData("7")]
    public void FR_KRN_TEN_05_a_shaped_fake_keeps_the_layout_and_is_never_the_original(string original)
    {
        var fake = new MaskingValues(MaskingValues.NewSecret()).Shape(original);
        Assert.Equal(original.Length, fake.Length);
        Assert.NotEqual(original, fake);
        for (var i = 0; i < original.Length; i++)
        {
            Assert.True(char.IsAsciiDigit(original[i]) == char.IsAsciiDigit(fake[i]) && char.IsAsciiLetterUpper(original[i]) == char.IsAsciiLetterUpper(fake[i])
                && (char.IsAsciiLetterOrDigit(original[i]) || original[i] == fake[i]), $"position {i} of {original} -> {fake}");
        }
    }

    [Theory]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    [InlineData("PK36SCBL0000001123456702")]
    [InlineData("GB82 WEST 1234 5698 7654 32")]
    public void FR_KRN_TEN_05_a_masked_iban_keeps_country_and_bank_and_has_valid_check_digits(string original)
    {
        Assert.True(MaskingValues.IsValidIban(original));
        var fake = new MaskingValues(MaskingValues.NewSecret()).Iban(original);
        var compact = MaskingValues.Alnum(original);
        Assert.True(MaskingValues.IsValidIban(fake), fake);
        Assert.Equal(compact[..2], fake[..2]);
        Assert.Equal(compact[4..8], fake[4..8]);
        Assert.NotEqual(compact, fake);
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    public void FR_KRN_TEN_05_index_templates_are_filled_from_the_fake_and_the_row()
    {
        var bank = Guid.Parse("01938a00-0000-7000-8000-00000000000a");
        var row = new Dictionary<string, object?> { ["bank_id"] = bank, ["scheme"] = "eobi", ["empty"] = null };
        Assert.Equal("01938a0000007000800000000000000a:AB12", MaskingValues.Fill("{bank_id:N}:{value_alnum}", "ab-12", row));
        Assert.Equal("eobi:0300123", MaskingValues.Fill("{scheme}:{value_digits}", "0300-123", row));
        Assert.Equal("x@y.example", MaskingValues.Fill("{value_lower}", " X@Y.example ", row));
        Assert.Equal("1234", MaskingValues.Last4("35202-12-34"));
        Assert.Throws<FormatException>(() => MaskingValues.Fill("{value", "x", row));
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    public void FR_KRN_TEN_05_a_profile_refuses_unknown_strategies_and_clears_without_a_reason()
    {
        Assert.Throws<FormatException>(() => MaskingProfile.Parse("""{"module":"kernel","version":1,"tables":{"iam.users":{"columns":{"email":{"strategy":"scramble"}}}}}"""));
        Assert.Throws<FormatException>(() => MaskingProfile.Parse("""{"module":"kernel","version":1,"tables":{"iam.sessions":{"action":"clear"}}}"""));
        Assert.Throws<FormatException>(() => MaskingProfile.Parse("""{"module":"hrm","version":1,"tables":{"hrm.pay_runs":{"columns":{"stage_log":{"strategy":"json_keys"}}}}}""")); // S1.82a: it names its keys
        var ok = MaskingProfile.Parse("""{"module":"kernel","version":2,"tables":{"iam.sessions":{"action":"clear","reason":"sign-in sessions of production"}}}""");
        Assert.True(ok.Tables.Single().Clears);
        Assert.Equal(64, ok.Checksum.Length);
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-PLT-10")]
    public void FR_ADM_PLT_10_only_provisioning_makes_copies_and_only_support_asks_for_access()
    {
        Assert.Equal([PlatformRoles.Provisioning], PlatformRoles.All.Where(r => PlatformRoles.Allows(r, PlatformPermissions.EnvironmentsManage)));
        Assert.Equal([PlatformRoles.Support], PlatformRoles.All.Where(r => PlatformRoles.Allows(r, PlatformPermissions.SupportRequest)));
        Assert.False(PlatformRoles.Allows(PlatformRoles.ReadOnly, PlatformPermissions.SupportRead));
        Assert.False(PlatformRoles.Allows(PlatformRoles.Licensing, PlatformPermissions.EnvironmentsRead));
    }
}
