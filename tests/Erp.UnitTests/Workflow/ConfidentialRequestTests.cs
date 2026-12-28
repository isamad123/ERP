using Erp.Kernel.Application.Workflow;
using Erp.Kernel.Infrastructure.Workflow;

namespace Erp.UnitTests.Workflow;

/// <summary>The kernel's list of confidential document types and the manifests say the same (S1.99; BR-14): a new confidential type is added to both.</summary>
public sealed class ConfidentialRequestTests
{
    [Fact]
    public void BR_14_S199_every_confidential_document_type_is_on_the_kernels_list()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Erp.sln")))
        {
            root = root.Parent;
        }

        var manifests = Directory.EnumerateFiles(Path.Combine(root!.FullName, "src"), "workflow.json", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var confidential = manifests.SelectMany(f => WorkflowManifest.Parse(File.ReadAllText(f))).Where(t => t.Confidential).Select(t => t.Code).Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(confidential);
        Assert.Equal(confidential, ConfidentialRequests.Types.Order(StringComparer.Ordinal));
    }
}
