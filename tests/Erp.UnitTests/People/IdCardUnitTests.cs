using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Contracts.Employments;

namespace Erp.UnitTests.People;

/// <summary>Slice S1.73a instalment 2 (FR-HRM-EMP-14, R-957): the pure rules of ID cards, the QR reference and the three answers of the public check.</summary>
public sealed class IdCardUnitTests
{
    private static readonly string Root = RepositoryRoot.Find(AppContext.BaseDirectory);
    private static readonly DateOnly Jan1 = new(2026, 1, 1);

    [Fact]
    public void FR_HRM_EMP_14_a_reference_is_url_safe_random_text_that_holds_no_person_value()
    {
        var bytes = Enumerable.Range(0, IdCardRules.ReferenceBytes).Select(i => (byte)(250 - i)).ToArray();
        var reference = IdCardRules.ReferenceOf(bytes);
        Assert.Equal(IdCardRules.ReferenceLength, reference.Length);
        Assert.True(IdCardRules.IsReference(reference));
        Assert.DoesNotContain('+', reference);
        Assert.DoesNotContain('/', reference);
        Assert.DoesNotContain('=', reference);
        Assert.NotEqual(IdCardRules.NewReference(), IdCardRules.NewReference());
        Assert.True(IdCardRules.IsReference(IdCardRules.NewReference()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("0123456789012345678901234567890!")] // right length, not URL safe
    [InlineData("01234567890123456789012345678901234")] // too long
    public void FR_HRM_EMP_14_a_text_that_is_not_a_reference_never_reaches_the_database(string? text) => Assert.False(IdCardRules.IsReference(text));

    [Fact]
    public void FR_HRM_EMP_14_the_qr_code_holds_the_customers_verify_address_or_only_the_reference()
    {
        const string r = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        Assert.Equal(r, IdCardRules.QrContent(null, r));
        Assert.Equal(r, IdCardRules.QrContent("", r));
        Assert.Equal(r, IdCardRules.QrContent("hr.example.com", r)); // not an absolute http address
        Assert.Equal(r, IdCardRules.QrContent("ftp://hr.example.com", r));
        Assert.Equal("https://hr.example.com/api/public/id-cards/" + r, IdCardRules.QrContent("https://hr.example.com/", r));
        Assert.Equal("https://hr.example.com:8443/api/public/id-cards/" + r, IdCardRules.QrContent(" https://hr.example.com:8443 ", r));
    }

    [Theory]
    [InlineData("https://hr.example.com", true)]
    [InlineData(" https://hr.example.com/ ", true)]
    [InlineData("http://hr.example.com", false)] // plain http is never put in a card (review S1.73a L10)
    [InlineData("http://localhost:5080", false)]
    [InlineData("https://hr.example.com/?next=x", false)]
    [InlineData("hr.example.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void S173a_L10_FR_HRM_EMP_14_only_an_https_address_can_be_the_base_of_the_qr_code(string? baseUrl, bool usable) =>
        Assert.Equal(usable, IdCardRules.IsVerifyBase(baseUrl));

    [Theory]
    [InlineData("issued", true, null, "valid")] // no end date
    [InlineData("issued", true, 0, "valid")] // the last day still counts
    [InlineData("issued", true, 5, "valid")]
    [InlineData("issued", true, -1, "expired")] // its end date was yesterday
    [InlineData("issued", false, null, "not_found")] // a card with no file is never valid
    [InlineData("replaced", true, null, "revoked")]
    [InlineData("lost", true, 5, "revoked")]
    [InlineData("revoked", true, 5, "revoked")]
    public void FR_HRM_EMP_14_the_check_answers_one_word_from_status_end_date_and_file(string status, bool hasFile, int? endOffset, string expected) =>
        Assert.Equal(expected, IdCardRules.VerifyAnswer(status, endOffset is { } n ? Jan1.AddDays(n) : null, hasFile, employmentCurrent: true, Jan1));

    [Theory]
    [InlineData("active", null, true)]
    [InlineData("on_notice", 0, true)] // the last working day still counts
    [InlineData("pre_joining", null, true)]
    [InlineData("on_notice", -1, false)] // past its separation date, before the nightly job marks it separated
    [InlineData("separated", -1, false)]
    [InlineData("cancelled", null, false)]
    public void S173a_H1_FR_HRM_EMP_14_a_card_is_valid_only_while_its_employment_is_current(string employmentStatus, int? separationOffset, bool current)
    {
        Assert.Equal(current, IdCardRules.IsCurrentEmployment(employmentStatus, separationOffset is { } n ? Jan1.AddDays(n) : null, Jan1));

        // An issued card with a file of an employment that ended answers revoked, whatever its own end date says.
        Assert.Equal(current ? "valid" : "revoked", IdCardRules.VerifyAnswer("issued", null, hasFile: true, current, Jan1));
    }

    [Fact]
    public void FR_HRM_EMP_14_the_validity_comes_from_the_customers_months_and_zero_means_no_end_date()
    {
        Assert.Null(IdCardRules.ValidToFrom(Jan1, 0));
        Assert.Equal(new DateOnly(2026, 12, 31), IdCardRules.ValidToFrom(Jan1, 12));
        Assert.Equal(new DateOnly(2027, 1, 14), IdCardRules.ValidToFrom(new DateOnly(2026, 1, 15), 12));
    }

    [Fact]
    public void FR_HRM_EMP_14_a_card_ends_as_lost_or_revoked_only_and_the_language_is_english_or_urdu()
    {
        Assert.True(IdCardRules.IsEndStatus("lost"));
        Assert.True(IdCardRules.IsEndStatus("revoked"));
        Assert.False(IdCardRules.IsEndStatus("replaced")); // only issuing a replacement replaces
        Assert.False(IdCardRules.IsEndStatus("issued"));
        Assert.False(IdCardRules.IsEndStatus(null));
        Assert.True(IdCardRules.IsLanguage("en"));
        Assert.True(IdCardRules.IsLanguage("ur"));
        Assert.False(IdCardRules.IsLanguage("fr"));
    }

    [Fact]
    public void FR_HRM_EMP_14_the_card_permissions_and_texts_exist_in_both_languages()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json")));
        var declared = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(EmploymentPermissions.IdCardsCreate, declared);
        Assert.Contains(EmploymentPermissions.IdCardsUpdate, declared);
        Assert.Contains(EmploymentPermissions.IdCardsCreate, EmploymentPermissions.HandWritten);

        var folder = Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Contracts/Employments/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "employment.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "employment.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        foreach (var key in en.Keys.Where(k => k.Contains("id_card", StringComparison.Ordinal)))
        {
            Assert.Matches(@"\p{IsArabic}", ur[key]);
        }

        Assert.Contains("errors.hrm.id_card.already_issued", en.Keys);
        Assert.Contains("permissions.hrm.id_cards.create", en.Keys);
    }
}
