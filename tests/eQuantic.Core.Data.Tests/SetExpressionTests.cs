using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Linq.Expressions.Nodes;

namespace eQuantic.Core.Data.Tests;

/// <summary>
///     Recognising a predicate that tests the set a customization received — the shape of eQuantic/core-data#9.
///     The set must reach the model whole, as the chain it was written as, never evaluated; references to the row
///     being tested must come through as correlation, not as values.
/// </summary>
[TestFixture]
public sealed class SetExpressionTests
{
    [Test]
    public void The_issue_predicate_becomes_a_negated_existence_test_with_its_correlation()
    {
        var predicate = AfterPredicate(rows => rows.Where(row =>
            !rows.Any(newer => newer.TenantId == row.TenantId && newer.CreatedAt > row.CreatedAt)));

        var filter = (LogicalFilter)FilterInterpreter.Interpret(predicate);
        var exists = (SetFilter)filter.Operands.Single();

        Assert.That(filter.Operator, Is.EqualTo(LogicalOperator.Not));
        Assert.That(exists.Test, Is.EqualTo(SetTest.Any));
        Assert.That(((ConstantNode)exists.Set).Value, Is.InstanceOf<IRecordedQuery>());

        var inner = (LogicalFilter)FilterInterpreter.Interpret(exists.Predicate!);
        var row = predicate.Parameters[0].Id;
        var sameTenant = (ComparisonFilter)inner.Operands[0];
        var newer = (ComparisonFilter)inner.Operands[1];
        Assert.That(sameTenant.Member, Is.EqualTo("TenantId"));
        Assert.That(sameTenant.Value, Is.EqualTo(new ParameterMember(row, "TenantId")),
            "the tested row's member is a correlation, not a value to evaluate");
        Assert.That(newer.Operator, Is.EqualTo(ComparisonOperator.GreaterThan));
        Assert.That(newer.Value, Is.EqualTo(new ParameterMember(row, "CreatedAt")));
    }

    [Test]
    public void A_set_reached_through_a_captured_local_is_still_the_recording()
    {
        var predicate = AfterPredicate(rows =>
        {
            var everything = rows;
            return rows.Where(row => everything.Count(other => other.TenantId == row.TenantId) > 1);
        });

        var filter = (SetComparisonFilter)FilterInterpreter.Interpret(predicate);

        Assert.That(filter.Scalar.Kind, Is.EqualTo(SetScalarKind.Count));
        Assert.That(filter.Operator, Is.EqualTo(ComparisonOperator.GreaterThan));
        Assert.That(filter.Value, Is.EqualTo(1));
        Assert.That(((ConstantNode)filter.Scalar.Set).Value, Is.InstanceOf<IRecordedQuery>());
    }

    [Test]
    public void A_set_narrowed_ordered_and_paged_inside_the_predicate_is_kept_as_its_chain()
    {
        var predicate = AfterPredicate(rows => rows.Where(row => rows
            .Where(other => other.TenantId == row.TenantId)
            .OrderByDescending(other => other.CreatedAt)
            .Take(3)
            .Any(other => other.Total > 10)));

        var filter = (SetFilter)FilterInterpreter.Interpret(predicate);

        Assert.That(SetExpressions.IsSet(filter.Set), Is.True);
        Assert.That(((MethodCallNode)filter.Set).Method.Name, Is.EqualTo("Take"));
        Assert.That(filter.Predicate, Is.Not.Null);
    }

    [Test]
    public void A_scalar_compared_from_either_side_keeps_the_scalar_on_the_left()
    {
        var newest = (SetComparisonFilter)FilterInterpreter.Interpret(AfterPredicate(rows => rows.Where(row =>
            row.CreatedAt == rows.Where(other => other.TenantId == row.TenantId).Max(other => other.CreatedAt))));
        var several = (SetComparisonFilter)FilterInterpreter.Interpret(AfterPredicate(rows => rows.Where(row =>
            1 < rows.Count(other => other.TenantId == row.TenantId))));

        Assert.That(newest.Scalar.Kind, Is.EqualTo(SetScalarKind.Max));
        Assert.That(newest.Operator, Is.EqualTo(ComparisonOperator.Equal));
        Assert.That(newest.Value, Is.EqualTo(new RowMember("CreatedAt")));
        Assert.That(several.Operator, Is.EqualTo(ComparisonOperator.GreaterThan), "1 < count reads as count > 1");
        Assert.That(several.Value, Is.EqualTo(1));
    }

    [Test]
    public void A_member_of_the_row_first_picks_is_a_scalar()
    {
        var filter = (SetComparisonFilter)FilterInterpreter.Interpret(AfterPredicate(rows => rows.Where(row =>
            row.Name == rows.Where(other => other.TenantId == row.TenantId).OrderByDescending(other => other.CreatedAt)
                .First().Name)));

        Assert.That(filter.Scalar.Kind, Is.EqualTo(SetScalarKind.First));
        Assert.That(filter.Scalar.Member, Is.EqualTo("Name"));
        Assert.That(filter.Value, Is.EqualTo(new RowMember("Name")));
    }

    [Test]
    public void Contains_over_a_projected_set_looks_for_the_row_member()
    {
        var filter = (SetFilter)FilterInterpreter.Interpret(AfterPredicate(rows => rows.Where(row =>
            rows.Where(other => other.Total > 1000).Select(other => other.TenantId).Contains(row.TenantId))));

        Assert.That(filter.Test, Is.EqualTo(SetTest.Contains));
        Assert.That(filter.Value, Is.EqualTo(new RowMember("TenantId")));
        Assert.That(((MethodCallNode)filter.Set).Method.Name, Is.EqualTo("Select"));
    }

    [Test]
    public void A_predicate_that_does_not_touch_the_set_is_interpreted_as_before()
    {
        var predicate = AfterPredicate(rows => rows.Where(row => row.Total > 5));

        var filter = (ComparisonFilter)FilterInterpreter.Interpret(predicate);

        Assert.That(filter.Member, Is.EqualTo("Total"));
        Assert.That(SetExpressions.Touches(predicate), Is.False);
    }

    [Test]
    public void A_predicate_that_touches_the_set_says_so()
    {
        var predicate = AfterPredicate(rows => rows.Where(row => row.IsActive || rows.Any()));

        Assert.That(SetExpressions.Touches(predicate), Is.True,
            "a predicate that reaches the recording can never be evaluated row by row");
    }

    [Test]
    public void A_set_operator_with_no_translation_is_refused_by_name()
    {
        var predicate = AfterPredicate(rows => rows.Where(row => rows.Single().TenantId == row.TenantId));

        var failure = Assert.Catch<NotSupportedException>(() => FilterInterpreter.Interpret(predicate));

        Assert.That(failure!.Message, Does.Contain("Single"));
    }

    [Test]
    public void A_member_of_an_enclosing_row_is_not_mistaken_for_a_column()
    {
        var predicate = AfterPredicate(rows => rows.Where(row => rows.Any(other => other.Name == row.Name)));
        var inner = ((SetFilter)FilterInterpreter.Interpret(predicate)).Predicate!;

        var filter = (ComparisonFilter)FilterInterpreter.Interpret(inner);

        Assert.That(filter.Member, Is.EqualTo("Name"), "the inner row's member is the column");
        Assert.That(filter.Value, Is.EqualTo(new ParameterMember(predicate.Parameters[0].Id, "Name")));
    }

    /// <summary>The predicate of the single Where an after-customization adds, as the translator receives it.</summary>
    private static LambdaNode AfterPredicate(Func<IQueryable<Sample>, IQueryable<Sample>> customization)
    {
        var read = RecordedRead<Sample>.Record(new QueryOptions<Sample>().WithAfterCustomization(customization), null, null);
        var where = (MethodCallNode)read.ToNode();
        return SetExpressions.Lambda(where.Arguments![1]);
    }
}
