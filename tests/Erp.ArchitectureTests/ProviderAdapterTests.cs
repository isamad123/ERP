using System.Reflection;

namespace Erp.ArchitectureTests;

/// <summary>FR-HRM-NTF-08: third-party providers are reached only through the kernel's adapters; no HR assembly refers to a mail, SMS or push provider library.</summary>
[Trait("Requirement", "FR-HRM-NTF-08")]
public sealed class ProviderAdapterTests
{
    private static readonly string[] ProviderLibraries = ["MailKit", "MimeKit", "Twilio", "SendGrid", "Mailgun", "FirebaseAdmin", "AWSSDK.SimpleEmail", "Azure.Communication"];

    [Fact]
    public void FR_HRM_NTF_08_no_hr_assembly_references_a_mail_sms_or_push_provider_library()
    {
        var violations = new List<string>();
        foreach (var project in ProductAssemblies.Product.Where(p => p.Name.StartsWith("Erp.Hrm.", StringComparison.Ordinal)))
        {
            var assembly = Assembly.LoadFrom(ProductAssemblies.PathOf(project));
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (ProviderLibraries.Any(p => (reference.Name ?? string.Empty).StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                {
                    violations.Add($"{project.Name} references {reference.Name}");
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void FR_HRM_NTF_08_the_guard_sees_the_kernel_adapter_that_does_use_a_provider_library()
    {
        // Positive control: the rule would fire if an HR assembly were wired like the kernel's mail adapter.
        var kernel = ProductAssemblies.Product.Single(p => p.Name == "Erp.Kernel.Infrastructure");
        var references = Assembly.LoadFrom(ProductAssemblies.PathOf(kernel)).GetReferencedAssemblies().Select(r => r.Name ?? string.Empty);

        Assert.Contains(references, r => ProviderLibraries.Any(p => r.StartsWith(p, StringComparison.OrdinalIgnoreCase)));
    }
}
