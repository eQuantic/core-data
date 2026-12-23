using System.Linq.Expressions;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Linq.Expressions.Nodes;
using eQuantic.Linq.Specification;

namespace eQuantic.Core.Data.Tests;

/// <summary>
///     Recording a whole read: every stage of the options lands on one chain in the order every provider applies
///     them, a customization receives exactly what the stages before it built, and a customization that runs its
///     query while it is built is set aside to run client-side over the set it was handed.
/// </summary>
[TestFixture]
public sealed class RecordedReadTests
{
    private static readonly Expression<Func<Sample, bool>> Global = row => row.CreatedAt > DateTime.MinValue;
    private static readonly Expression<Func<Sample, bool>> Before = row => row.Total > 1m;
    private static readonly Expression<Func<Sample, bool>> Specified = row => row.IsActive;
    private static readonly Expression<Func<Sample, bool>> Filtered = row => row.TenantId == 5;
    private static readonly Expression<Func<Sample, bool>> Called = row => row.Name != "";

    [Test]
    public void Every_stage_lands_on_one_chain_in_the_fixed_order()
    {
        var options = new QueryOptions<Sample>()
            .WithBeforeCustomization(rows => rows.Where(Before))
            .Where(new DirectSpecification<Sample>(Specified))
            .Where(Filtered)
            .OrderBy(row => row.Name)
            .WithAfterCustomization(rows => rows.Take(3));

        var read = RecordedRead<Sample>.Record(options, Global, Called);

        Assert.That(Calls(read.Query.Expression),
            Is.EqualTo(new[] { "Where", "Where", "Where", "Where", "Where", "OrderBy", "Take" }));
        Assert.That(Predicates(read.Query.Expression),
            Is.EqualTo(new LambdaExpression[] { Global, Before, Specified, Filtered, Called }),
            "global filter, before-customization, specification, filter, then the call's own filter");
        Assert.That(read.UnrecordedStage, Is.Null);
        Assert.That(read.Stages, Is.EqualTo(new[]
        {
            (ReadStage.GlobalFilter, 1), (ReadStage.BeforeCustomization, 2), (ReadStage.Specification, 3),
            (ReadStage.Filter, 4), (ReadStage.CallFilter, 5), (ReadStage.Sortings, 6),
            (ReadStage.AfterCustomization, 7),
        }));
        Assert.That(read.StageAt(2), Is.EqualTo(ReadStage.BeforeCustomization));
        Assert.That(read.StageAt(7), Is.EqualTo(ReadStage.AfterCustomization));
    }

    [Test]
    public void The_after_customization_receives_what_every_stage_before_it_built()
    {
        IQueryable<Sample>? received = null;
        var options = new QueryOptions<Sample>()
            .Where(Filtered)
            .OrderBy(row => row.Name)
            .WithAfterCustomization(rows => received = rows);

        var read = RecordedRead<Sample>.Record(options, null, null);

        Assert.That(Calls(received!.Expression), Is.EqualTo(new[] { "Where", "OrderBy" }));
        Assert.That(read.Query, Is.SameAs(received), "a customization that returns its input adds nothing");
    }

    [Test]
    public void The_set_an_after_customization_tests_is_the_query_it_received()
    {
        var options = new QueryOptions<Sample>()
            .Where(Filtered)
            .WithAfterCustomization(rows => rows.Where(row =>
                !rows.Any(newer => newer.TenantId == row.TenantId && newer.CreatedAt > row.CreatedAt)));

        var read = RecordedRead<Sample>.Record(options, Global, null);

        var where = (MethodCallNode)read.ToNode();
        var predicate = (LambdaNode)((UnaryNode)where.Arguments![1]).Operand!;
        var any = (MethodCallNode)((UnaryNode)predicate.Body).Operand!;
        var tested = (IQueryable)((ConstantNode)any.Arguments![0]).Value!;

        Assert.That(read.Recorder.Owns(tested), Is.True);
        Assert.That(Predicates(tested.Expression), Is.EqualTo(new LambdaExpression[] { Global, Filtered }),
            "the tested set carries the global filter and the filter, because that is what the customization got");
    }

    [Test]
    public void An_after_customization_that_runs_its_query_while_built_is_set_aside()
    {
        var options = new QueryOptions<Sample>()
            .Where(Filtered)
            .WithAfterCustomization(rows => rows.OrderBy(row => row.Total).Take(rows.Count() / 2));

        var read = RecordedRead<Sample>.Record(options, null, null);

        Assert.That(read.UnrecordedStage, Is.EqualTo(ReadStage.AfterCustomization));
        Assert.That(read.UnrecordedReason, Does.Contain("runs the query it is handed"));
        Assert.That(Calls(read.Query.Expression), Is.EqualTo(new[] { "Where" }),
            "what was recorded is the set the customization has to be run on");

        var rows = Enumerable.Range(1, 10).Select(index => new Sample { TenantId = 5, Total = index }).ToList();
        var result = read.Remainder!(rows.AsQueryable()).ToList();
        Assert.That(result.Select(row => row.Total), Is.EqualTo(new[] { 1m, 2m, 3m, 4m, 5m }));
    }

    [Test]
    public void A_before_customization_that_cannot_be_recorded_takes_every_later_stage_with_it()
    {
        var options = new QueryOptions<Sample>()
            .WithBeforeCustomization(rows => rows.Take(rows.Count() - 1))
            .Where(Filtered)
            .OrderByDescending(row => row.Total)
            .WithAfterCustomization(rows => rows.Take(2));

        var read = RecordedRead<Sample>.Record(options, Global, null);

        Assert.That(read.UnrecordedStage, Is.EqualTo(ReadStage.BeforeCustomization));
        Assert.That(Predicates(read.Query.Expression), Is.EqualTo(new LambdaExpression[] { Global }));

        var rows = new List<Sample>
        {
            new() { TenantId = 5, Total = 1 }, new() { TenantId = 6, Total = 9 },
            new() { TenantId = 5, Total = 3 }, new() { TenantId = 5, Total = 2 },
            new() { TenantId = 5, Total = 7 },
        };
        var result = read.Remainder!(rows.AsQueryable()).ToList();
        Assert.That(result.Select(row => row.Total), Is.EqualTo(new[] { 3m, 2m }),
            "the before-customization drops the last row, then the filter, the sorting and the after-customization run");
    }

    [Test]
    public void A_customization_that_returns_a_query_of_its_own_is_set_aside()
    {
        var options = new QueryOptions<Sample>().WithAfterCustomization(_ => new List<Sample>().AsQueryable());

        var read = RecordedRead<Sample>.Record(options, null, null);

        Assert.That(read.UnrecordedStage, Is.EqualTo(ReadStage.AfterCustomization));
        Assert.That(read.UnrecordedReason, Does.Contain("not built on the one it was handed"));
    }

    [Test]
    public void A_customization_that_returns_null_is_a_mistake_said_out_loud()
    {
        var options = new QueryOptions<Sample>().WithAfterCustomization(_ => null!);

        Assert.Throws<InvalidOperationException>(() => RecordedRead<Sample>.Record(options, null, null));
    }

    [Test]
    public void A_read_without_options_is_the_root_itself()
    {
        var read = RecordedRead<Sample>.Record(null, null, null);

        Assert.That(read.Query, Is.SameAs(read.Root));
        Assert.That(read.Stages, Is.Empty);
    }

    private static IReadOnlyList<string> Calls(Expression expression)
    {
        var calls = new List<string>();
        while (expression is MethodCallExpression call)
        {
            calls.Add(call.Method.Name);
            expression = call.Arguments[0];
        }

        calls.Reverse();
        return calls;
    }

    private static IReadOnlyList<LambdaExpression> Predicates(Expression expression)
    {
        var predicates = new List<LambdaExpression>();
        while (expression is MethodCallExpression call)
        {
            if (call.Method.Name == nameof(Queryable.Where))
            {
                predicates.Add((LambdaExpression)((UnaryExpression)call.Arguments[1]).Operand);
            }

            expression = call.Arguments[0];
        }

        predicates.Reverse();
        return predicates;
    }
}
