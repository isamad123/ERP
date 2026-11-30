using Erp.Hrm.Application.Letters;
using Erp.Kernel.Contracts.Documents;

namespace Erp.IntegrationTests.Letters;

/// <summary>
/// A test merge field of the salary class (slice S1.24b Build item 8: "tested with a test merge field of the salary class until payroll provides real ones"),
/// registered by the access harness as payroll will register its own fields.
/// </summary>
internal sealed class TestLetterSalarySource : ILetterFieldSource
{
    public const string Path = "salary.test_gross";

    public IReadOnlyList<TemplateFieldDefinition> Fields { get; } = [new(Path, "text", TemplateFieldClasses.Salary)];

    public Task<IReadOnlyDictionary<string, object?>> ValuesAsync(Guid employmentId, IReadOnlyCollection<string> paths, DateOnly asOf, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { [Path] = "PKR 100,000" });
}
