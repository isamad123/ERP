using System.Linq.Expressions;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Entities;

namespace Erp.UnitTests.Access;

/// <summary>
/// S1.52b (CR-130 b, R-525; FR-HRM-GHR-06, FR-KRN-IAM-13): the salary-class rule as a predicate the database applies gives, for every kind of plan, exactly the rows that
/// resolving each row's access (<see cref="FieldAccessPlans.ResolveAsync{T}"/>) opens to the asked level.
/// </summary>
public sealed class FieldAccessRowsWhereTests
{
    private sealed class Row : IEntity
    {
        public Guid Id { get; set; }

        public int Unit { get; init; }
    }

    private sealed class Source(IReadOnlyList<Row> rows) : IScopeQuerySource
    {
        public IQueryable<T> Rows<T>()
            where T : class => (IQueryable<T>)rows.AsQueryable();

        public Task<bool> AnyAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) => Task.FromResult(query.Any());

        public Task<List<Guid>> IdsAsync<T>(IQueryable<T> query, CancellationToken cancellationToken)
            where T : class, IEntity => Task.FromResult(query.Select(r => r.Id).ToList());
    }

    private static readonly IReadOnlyList<Row> Rows = [.. Enumerable.Range(0, 12).Select(i => new Row { Id = Guid.CreateVersion7(), Unit = i % 4 })];

    private static FieldAccessMap Net(FieldAccessLevel level) => new(new Dictionary<string, FieldAccessLevel> { ["net"] = level });

    private static Expression<Func<Row, bool>> InUnits(params int[] units) => r => units.Contains(r.Unit);

    public static TheoryData<string> Plans => ["uniform open", "uniform hidden", "one part covering all, open", "own unit open, all hidden", "two units open, one hidden, rest uncovered", "none opens", "masked is below read"];

    private static FieldAccessPlan<Row> PlanOf(string name) => name switch
    {
        "uniform open" => FieldAccessPlans.Same<Row>(Net(FieldAccessLevel.Editable)),
        "uniform hidden" => FieldAccessPlans.Same<Row>(Net(FieldAccessLevel.Hidden)),
        "one part covering all, open" => new(null, [new(null, Net(FieldAccessLevel.ReadOnly)), new(InUnits(1), Net(FieldAccessLevel.Hidden))]),
        "own unit open, all hidden" => new(null, [new(null, Net(FieldAccessLevel.Hidden)), new(InUnits(2), Net(FieldAccessLevel.Editable))]),
        "two units open, one hidden, rest uncovered" => new(null, [new(InUnits(0, 1), Net(FieldAccessLevel.ReadOnly)), new(InUnits(2), Net(FieldAccessLevel.Hidden))]),
        "none opens" => new(null, [new(InUnits(0), Net(FieldAccessLevel.Masked)), new(null, Net(FieldAccessLevel.Hidden))]),
        _ => new(null, [new(InUnits(3), Net(FieldAccessLevel.Masked)), new(InUnits(0, 3), Net(FieldAccessLevel.ReadOnly))]),
    };

    [Theory]
    [MemberData(nameof(Plans))]
    public async Task S152b_R_525_GHR_06_the_database_predicate_of_a_plan_opens_exactly_the_rows_that_resolving_each_row_opens(string plan)
    {
        var p = PlanOf(plan);
        var resolved = await p.ResolveAsync(Rows, new Source(Rows), CancellationToken.None);
        var expected = Rows.Where((_, i) => resolved[i].Of("net") >= FieldAccessLevel.ReadOnly).Select(r => r.Id).ToHashSet();
        var actual = Rows.AsQueryable().Where(p.RowsWhere("net", FieldAccessLevel.ReadOnly)).Select(r => r.Id).ToHashSet();
        Assert.Equal(expected.OrderBy(x => x), actual.OrderBy(x => x));
    }
}
