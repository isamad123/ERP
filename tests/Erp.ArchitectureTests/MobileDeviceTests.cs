using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// Slice S1.61a (D-10): the device registry and the session binding are the kernel's. A business module asks the kernel's contract
/// (<c>IDeviceSessionGate</c>) and never reads or writes <c>iam.devices</c> or <c>iam.sessions</c> itself, in code or in its migrations.
/// </summary>
[Trait("Requirement", "FR-KRN-SYN-01")]
[Trait("Requirement", "FR-KRN-IAM-19")]
[Trait("Requirement", "FR-KRN-SYN-03")]
[Trait("Requirement", "FR-KRN-NTF-08")]
public sealed class MobileDeviceTests
{
    /// <summary>S1.61b adds the receipts, uploads and push tokens: a module records a receipt through <c>IClientActions</c> and offers data through <c>IMobileSyncSource</c>.</summary>
    private static readonly string[] KernelOnly = ["iam.devices", "iam.sessions", "itg.client_actions", "itg.upload_sessions", "ntf.push_tokens"];

    [Fact]
    public void S161a_D10_the_hr_module_never_names_the_device_registry_or_the_session_tables()
    {
        var hr = Path.Combine(RepositoryLayout.Root, "src", "Modules", "Hrm");
        var found = Directory.EnumerateFiles(hr, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".sql", StringComparison.Ordinal) || f.EndsWith(".json", StringComparison.Ordinal))
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f => KernelOnly.Where(t => Code(f).Contains(t, StringComparison.Ordinal)).Select(t => $"{Path.GetRelativePath(RepositoryLayout.Root, f)} names {t}"))
            .ToList();
        Assert.True(found.Count == 0, "HR must use the kernel's device contracts (D-10): " + string.Join(", ", found));
    }

    /// <summary>The file without SQL comment lines (the generated append-only function's comment names a kernel table as an example).</summary>
    private static string Code(string file) =>
        file.EndsWith(".sql", StringComparison.Ordinal)
            ? string.Join('\n', File.ReadLines(file).Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal)))
            : file.EndsWith("baseline-roles.json", StringComparison.Ordinal)
                ? File.ReadAllText(file).Replace("\"iam.devices.read\"", "\"\"", StringComparison.Ordinal) // HR Admin opens the kernel's page of phones (G1 line B119): the name of a right, not a use of the table
                : File.ReadAllText(file);

    [Fact]
    public void S161a_the_hr_functions_behind_the_device_gate_use_the_kernel_contract()
    {
        var gate = File.ReadAllText(Path.Combine(RepositoryLayout.Root, "src", "Modules", "Hrm", "Erp.Hrm.Api", "DeviceGate.cs"));
        Assert.Contains("IDeviceSessionGate", gate, StringComparison.Ordinal);
        Assert.Contains("using Erp.Kernel.Contracts.Identity;", gate, StringComparison.Ordinal);
    }
}
