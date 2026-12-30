using System.Text.Json;
using Erp.Kernel.Domain.Notifications;
using Erp.Kernel.Infrastructure.Notifications;

namespace Erp.UnitTests.Notifications;

/// <summary>Part G12: what a notice shows instead of an internal word (B62, FR-HRM-SSP-12, FR-HRM-NTF-14), and the new notices are declared as the producers raise them.</summary>
public sealed class G12NoticeTests
{
    private static readonly NotificationCatalog Catalog = new([new NotificationManifestSource(HrJson())]);

    private static string HrJson()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return File.ReadAllText(Path.Combine(dir!.FullName, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/notification-events.json"));
    }

    private static string Body(string code, string language, object payload)
    {
        var spec = Catalog.Find(code)!;
        var element = JsonSerializer.SerializeToElement(payload);
        var shown = NotificationConsumer.Shown(spec, element, NotificationConsumer.Values(spec, element));
        return NotificationText.Render(spec.Texts[language].Body, shown, language);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-12")]
    [Trait("Requirement", "FR-HRM-NTF-14")]
    public void FR_HRM_SSP_12_G12_a_changed_request_names_its_kind_and_status_in_the_readers_language()
    {
        var payload = new { request_no = "SR-1", kind = "address_proof", kind_label = new { en = "Proof of address", ur = "پتے کا ثبوت" }, status = "in_progress", company_id = Guid.NewGuid() };
        Assert.Equal("Your request SR-1 (Proof of address) is now in progress.", Body("hrm.service_request.updated", "en", payload));
        var urdu = Body("hrm.service_request.updated", "ur", payload);
        Assert.Contains("پتے کا ثبوت", urdu, StringComparison.Ordinal);
        Assert.DoesNotContain("in_progress", urdu, StringComparison.Ordinal);
        Assert.Equal("Your request to change family member was rejected.", Body("hrm.change_request.decided", "en", new { kind = "dependent", decision = "rejected" }));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-NTF-02")]
    [Trait("Requirement", "FR-HRM-NTF-06")]
    public void FR_HRM_NTF_02_G12_the_new_notices_are_declared_and_carry_no_amount_case_or_reason()
    {
        string[] codes = ["hrm.rec.new_application", "hrm.rec.offer_accepted", "hrm.rec.offer_declined", "hrm.case.no_intake", "hrm.attendance.missing_in", "hrm.attendance.missing_out",
            "hrm.loan.to_pay", "hrm.loan.paid", "hrm.expense.to_pay", "hrm.expense.paid"];
        foreach (var code in codes)
        {
            var spec = Catalog.Find(code);
            Assert.NotNull(spec);
            Assert.All(spec.Fields, f => Assert.Equal("general", f.FieldClass));
            Assert.DoesNotContain(spec.Fields, f => f.Name.Contains("amount", StringComparison.OrdinalIgnoreCase) || f.Name.Contains("reason", StringComparison.OrdinalIgnoreCase));
        }
    }
}
