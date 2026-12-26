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

    /// <summary>
    /// S1.84a (R-2280, R-2285; R-614 N2): a reader that shows something on the strength of a field rule alone closes a row no role covers. One role with the right that covers its holder's own unit gives a
    /// uniform plan: without <c>coveredOnly</c> it answers for every row, which is what opened other people's dates of birth.
    /// </summary>
    [Fact]
    public void R614_N2_S184a_a_row_no_part_covers_is_closed_when_only_covered_rows_count()
    {
        FieldAccessPlan<Row>[] plans =
        [
            new(Net(FieldAccessLevel.Editable), [new(InUnits(2), Net(FieldAccessLevel.Editable))]), // one role, own unit: uniform, but not every row is covered
            .. Plans.Select(name => PlanOf(name.Data)),
        ];
        foreach (var plan in plans)
        {
            var actual = Rows.AsQueryable().Where(plan.RowsWhere("net", FieldAccessLevel.ReadOnly, coveredOnly: true)).Select(r => r.Id).ToHashSet();
            foreach (var row in Rows)
            {
                var covering = plan.Parts.Where(p => p.Covers is null || p.Covers.Compile()(row)).ToList();
                var expected = plan is { Uniform: { } uniform, CoversEveryRow: true } ? uniform.Of("net") : covering.Count == 0 ? FieldAccessLevel.Hidden : covering.Max(p => p.Map.Of("net"));
                Assert.Equal(expected, plan.OfCovered(row).Of("net"));
                Assert.Equal(expected >= FieldAccessLevel.ReadOnly, actual.Contains(row.Id));
            }
        }

        Assert.Equal(12, Rows.AsQueryable().Count(plans[0].RowsWhere("net", FieldAccessLevel.ReadOnly)));
        Assert.Equal(3, Rows.AsQueryable().Count(plans[0].RowsWhere("net", FieldAccessLevel.ReadOnly, coveredOnly: true)));
        Assert.Equal(FieldAccessLevel.Hidden, new FieldAccessPlan<Row>(Net(FieldAccessLevel.Editable), []).OfCovered(Rows[0]).Of("net")); // the caller's scopes open no row at all
    }
}
