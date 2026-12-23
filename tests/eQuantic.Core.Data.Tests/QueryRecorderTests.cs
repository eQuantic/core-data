using System.Linq.Expressions;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions.Nodes;

namespace eQuantic.Core.Data.Tests;

/// <summary>
///     The recording a read is built on: it must record every call made on it, in order, and refuse to run — a
///     customization that tests its own set must never be answered by an empty stand-in.
/// </summary>
[TestFixture]
public sealed class QueryRecorderTests
{
    [Test]
    public void A_customization_applied_to_the_recording_yields_its_calls_in_order()
    {
        var root = QueryRecorder.Start<Sample>();
        Func<IQueryable<Sample>, IQueryable<Sample>> customization =
            rows => rows.Where(row => row.Total > 100).OrderBy(row => row.Name).Take(5);

        var recorded = customization(root);

        Assert.That(Calls(recorded.Expression), Is.EqualTo(new[] { "Where", "OrderBy", "Take" }));
        Assert.That(Source(recorded.Expression), Is.SameAs(root));
    }

    [Test]
    public void Enumerating_the_recording_is_refused()
    {
        var root = QueryRecorder.Start<Sample>();

        Assert.Catch<NotSupportedException>(() => root.ToList());
        Assert.Catch<NotSupportedException>(() => root.Where(row => row.IsActive).ToList(),
            "a query built on the recording is still the recording");
    }

    [Test]
    public void Running_an_aggregate_on_the_recording_is_refused()
    {
        var root = QueryRecorder.Start<Sample>();

        Assert.Catch<NotSupportedException>(() => root.Count());
        Assert.Catch<NotSupportedException>(() => root.Any(row => row.IsActive),
            "an empty stand-in would answer false, and a filter built on that answer would pass every row");
        Assert.Catch<NotSupportedException>(() => root.Max(row => row.Total));
    }

    [Test]
    public void A_customization_can_extend_the_ordering_it_was_handed()
    {
        var root = QueryRecorder.Start<Sample>();
        var sorted = root.OrderBy(row => row.TenantId);

        var extended = ((IOrderedQueryable<Sample>)sorted).ThenByDescending(row => row.CreatedAt);

        Assert.That(Calls(extended.Expression), Is.EqualTo(new[] { "OrderBy", "ThenByDescending" }));
        Assert.That(((IOrderedQueryable<Sample>)root).ThenBy(row => row.Name), Is.Not.Null,
            "the root itself is ordered too, so a cast to IOrderedQueryable never fails");
    }

    [Test]
    public void A_query_built_on_the_recording_belongs_to_it_and_to_no_other()
    {
        var root = QueryRecorder.Start<Sample>();
        var other = QueryRecorder.Start<Sample>();

        Assert.That(root.Recorder.Owns(root.Where(row => row.IsActive)), Is.True);
        Assert.That(root.Recorder.Owns(other), Is.False);
        Assert.That(root.IsRoot, Is.True);
        Assert.That(((IRecordedQuery)root.Where(row => row.IsActive)).IsRoot, Is.False);
    }

    [Test]
    public void The_set_a_customization_tests_reaches_the_translator_as_the_recording_itself()
    {
        // The translator depends on this shape: converting to nodes folds the captured `rows` into a constant
        // holding the recording, and keeps the Queryable call over it structural instead of running it.
        var root = QueryRecorder.Start<Sample>();
        Func<IQueryable<Sample>, IQueryable<Sample>> newest = rows => rows.Where(row =>
            !rows.Any(newer => newer.TenantId == row.TenantId && newer.CreatedAt > row.CreatedAt));

        var node = (MethodCallNode)NodeEvaluation.Serializer.ToNode(newest(root).Expression);

        Assert.That(node.Method.Name, Is.EqualTo("Where"));
        Assert.That(((ConstantNode)node.Arguments![0]).Value, Is.SameAs(root));

        var predicate = (LambdaNode)((UnaryNode)node.Arguments[1]).Operand!;
        var any = (MethodCallNode)((UnaryNode)predicate.Body).Operand!;
        Assert.That(any.Method.Name, Is.EqualTo("Any"));
        Assert.That(((ConstantNode)any.Arguments![0]).Value, Is.SameAs(root),
            "the tested set is the very recording the customization was handed");
    }

    [Test]
    public void A_recorded_read_survives_the_round_trip_through_nodes()
    {
        var root = QueryRecorder.Start<Sample>();
        var recorded = root.Where(row => row.Total > 100).OrderByDescending(row => row.CreatedAt).Skip(2).Take(3);

        var rebuilt = NodeEvaluation.Serializer.ToExpression(NodeEvaluation.Serializer.ToNode(recorded.Expression));

        Assert.That(Calls(rebuilt), Is.EqualTo(new[] { "Where", "OrderByDescending", "Skip", "Take" }));
        Assert.That(Source(rebuilt), Is.SameAs(root));
    }

    [Test]
    public void The_root_reads_as_its_entity_in_a_plan()
    {
        var root = QueryRecorder.Start<Sample>();

        Assert.That(root.ToString(), Is.EqualTo("Sample"));
        Assert.That(root.Where(row => row.IsActive).ToString(), Does.StartWith("Sample.Where("));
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

    private static object? Source(Expression expression)
    {
        while (expression is MethodCallExpression call)
        {
            expression = call.Arguments[0];
        }

        return ((ConstantExpression)expression).Value;
    }
}
