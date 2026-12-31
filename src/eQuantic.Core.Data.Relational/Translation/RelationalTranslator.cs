using System.Linq.Expressions;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Linq.Expressions.Nodes;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>One step of the read's own chain and where it runs.</summary>
/// <param name="Depth">The step's depth on the read's spine — 1 is the call right over the table.</param>
/// <param name="Text">The step as written, e.g. <c>Where(order =&gt; (order.Total &gt; 100))</c>.</param>
/// <param name="InStore">Whether the store runs it.</param>
/// <param name="ClientPart">What of it runs client-side, when only part of it does.</param>
/// <param name="TestsSet">Whether it runs client-side and tests the queried set, which then has to be read whole.</param>
internal sealed record SqlStep(int Depth, string Text, bool InStore, string? ClientPart = null, bool TestsSet = false);

/// <summary>
///     How far the store takes a read: the level it runs, the per-row filters left over for the client, and the
///     step from which the rest of the chain has to run client-side.
/// </summary>
/// <param name="Level">The level the store runs.</param>
/// <param name="Residual">Filters the store could not express, run per row over what it returns.</param>
/// <param name="SplitDepth">The spine depth of the first step that runs client-side, or null when none does.</param>
/// <param name="SplitReason">Why that step cannot run in the store.</param>
/// <param name="Steps">Every step and where it runs.</param>
internal sealed record ReadTranslation(SqlLevel Level, IReadOnlyList<LambdaExpression> Residual, int? SplitDepth,
    string? SplitReason, IReadOnlyList<SqlStep> Steps)
{
    /// <summary>Whether the store runs the whole read.</summary>
    public bool IsNative => Residual.Count == 0 && SplitDepth is null;
}

/// <summary>
///     Translates a recorded read — a chain of <c>Queryable</c> calls over a recording of one table — into
///     <see cref="SqlLevel" />s: every operator SQL can express runs in the store, opening a derived table where an
///     operator cannot share a <c>SELECT</c> with the one before it and a window function where it depends on the
///     order of the rows. A set a predicate tests is a chain of the same recording, so it translates the same way.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
internal sealed class RelationalTranslator<TEntity>
    where TEntity : class
{
    private readonly SqlDialect _dialect;
    private readonly RelationalEntityConfiguration _configuration;
    private readonly QueryRecorder _recorder;
    private int _helpers;
    private bool _pushed;

    public RelationalTranslator(SqlDialect dialect, RelationalEntityConfiguration configuration, QueryRecorder recorder,
        RelationalRelations relations)
    {
        _dialect = dialect;
        _configuration = configuration;
        _recorder = recorder;
        Relations = relations;
    }

    /// <summary>The model's relations, which a filter tests and a sort may read across.</summary>
    public RelationalRelations Relations { get; }

    /// <summary>
    ///     A recorded query as the translator reads it: its predicates settled, as any filter's are before it is
    ///     interpreted, and each test across a relation marked for a correlated <c>EXISTS</c>.
    /// </summary>
    public ExpressionNode Read(Expression query) =>
        NodeEvaluation.ToNode(new RelationMarker(Relations).Visit(PredicateNormalizer.Normalize(SortKey.KeepDrawn(query))));

    /// <summary>The dialect the levels render to.</summary>
    public SqlDialect Dialect => _dialect;

    /// <summary>The mapping of the table every level reads.</summary>
    public RelationalEntityConfiguration Configuration => _configuration;

    /// <summary>
    ///     Translates a whole chain — a set inside a predicate, a branch of a set operator. All or nothing: a step
    ///     the store cannot run throws <see cref="NotSupportedException" />.
    /// </summary>
    public SqlLevel Translate(ExpressionNode chain)
    {
        var (root, steps) = Spine(chain);
        var level = Root(root);
        for (var index = 0; index < steps.Count; index++)
        {
            level = Apply(level, steps[index], residual: null, inSet: true);
        }

        return level;
    }

    /// <summary>Translates the read's own chain as far as the store can take it.</summary>
    public ReadTranslation TranslateRead(ExpressionNode chain)
    {
        var (root, steps) = Spine(chain);
        return TranslateRead(root, steps, handedFrom: null, why: null);
    }

    /// <param name="root">What the chain is built on.</param>
    /// <param name="steps">The steps.</param>
    /// <param name="handedFrom">The first step known to run in memory, or null.</param>
    /// <param name="why">Why it does.</param>
    private ReadTranslation TranslateRead(ExpressionNode root, List<MethodCallNode> steps, int? handedFrom, string? why)
    {
        var level = Root(root);
        var residual = new List<LambdaExpression>();
        var described = new List<SqlStep>();

        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            var depth = index + 1;
            if (index == handedFrom)
            {
                return Split(level, residual, described, steps, index, why!);
            }

            // A filter the store could not express runs over what the store returns, so only operators that
            // commute with a filter may still run in the store after it.
            if (residual.Count > 0 && !Commutes(step))
            {
                return Split(level, residual, described, steps, index,
                    $"'{step.Method.Name}' follows a filter that runs client-side, and does not commute with it");
            }

            try
            {
                var before = residual.Count;
                _pushed = true;
                level = Apply(level, step, residual, inSet: false);

                // A filter none of whose parts the store could take runs client-side as a whole; one the store took
                // part of says which part it left.
                var leftOver = residual.Count > before
                    ? string.Join(" AND ", residual.Skip(before).Select(part => part.Body.ToString()))
                    : null;
                described.Add(new SqlStep(depth, Describe(step), _pushed, _pushed ? leftOver : null));
            }
            catch (NotSupportedException failure)
            {
                // An order is one: rows that tie by its first key are told apart by the next, which memory does only from the first.
                var first = index;
                while (first > 0 && steps[first].Method.Name is "ThenBy" or "ThenByDescending")
                {
                    first--;
                }

                return first == index
                    ? Split(level, residual, described, steps, index, failure.Message)
                    : TranslateRead(root, steps, first, $"'{Describe(step)}': {failure.Message}");
            }
        }

        return new ReadTranslation(level, residual, null, null, described);
    }

    private ReadTranslation Split(SqlLevel level, List<LambdaExpression> residual, List<SqlStep> described,
        IReadOnlyList<MethodCallNode> steps, int index, string reason)
    {
        for (var rest = index; rest < steps.Count; rest++)
        {
            var step = steps[rest];
            described.Add(new SqlStep(rest + 1, Describe(step), false,
                TestsSet: (step.Arguments ?? []).Skip(1).Any(SetExpressions.Touches)));
        }

        return new ReadTranslation(level, residual, index + 1, reason, described);
    }

    // ---------------------------------------------------------------- the chain

    private static (ExpressionNode Root, List<MethodCallNode> Steps) Spine(ExpressionNode chain)
    {
        var steps = new List<MethodCallNode>();
        var current = NodeEvaluation.Unwrap(chain);
        while (current is MethodCallNode { Object: null, Arguments: [var source, ..] } call)
        {
            steps.Add(call);
            current = NodeEvaluation.Unwrap(source);
        }

        steps.Reverse();
        return (current, steps);
    }

    private SqlLevel Root(ExpressionNode root)
    {
        if (root is not ConstantNode { Value: IRecordedQuery query } || !_recorder.Owns(query))
        {
            throw new NotSupportedException("The read is built on a query that is not the table's own.");
        }

        return query.IsRoot ? SqlLevel.Table() : Translate(Read(query.Expression));
    }

    private SqlLevel Apply(SqlLevel level, MethodCallNode step, List<LambdaExpression>? residual, bool inSet)
    {
        if (!SetExpressions.IsQueryable(step))
        {
            throw new NotSupportedException($"'{step.Method.Name}' is not a LINQ operator the store can translate.");
        }

        // The rows of a projected set stand for values: what counts, pages or compares them works on the values, and what
        // reads a member off a row has none to read.
        if (level.Projection is not null && !OverValues.Contains(step.Method.Name))
        {
            throw new NotSupportedException($"'{step.Method.Name}' over a set projected to '{level.Projection}' has no translation to SQL.");
        }

        var arguments = step.Arguments!;
        switch (step.Method.Name, arguments.Count)
        {
            case ("Where", 2):
                return Where(level, Lambda(arguments[1]), residual);
            case ("OrderBy" or "OrderByDescending", 2):
                return Order(level, Lambda(arguments[1]), step.Method.Name == "OrderByDescending", replace: true);
            case ("ThenBy" or "ThenByDescending", 2):
                return Order(level, Lambda(arguments[1]), step.Method.Name == "ThenByDescending", replace: false);
            case ("Skip", 2):
                return Skip(level, Count(arguments[1]));
            case ("Take", 2) when !IsRange(arguments[1]):
                return Take(level, Count(arguments[1]));
            case ("Distinct", 1):
                return Unique(level);
            case ("DistinctBy", 2):
                return FirstPerKey(level, Members(Lambda(arguments[1])));
            case ("Reverse", 1):
                return Reverse(level);
            case ("TakeLast", 2):
                return TakeLast(level, Count(arguments[1]));
            case ("SkipLast", 2):
                return SkipLast(level, Count(arguments[1]));
            case ("TakeWhile" or "SkipWhile", 2):
                return While(level, Lambda(arguments[1]), step.Method.Name == "TakeWhile");
            case ("Concat", 2):
                return SqlLevel.UnionAll(level, Translate(arguments[1]));
            case ("Union", 2):
                return Unique(SqlLevel.UnionAll(level, Translate(arguments[1])));
            case ("Intersect" or "Except", 2):
                return KeyIn(level, Translate(arguments[1]), negated: step.Method.Name == "Except");
            case ("AsQueryable", 1):
            case ("Cast" or "OfType", 1) when SameElement(step):
                return level;
            case ("Select", 2):
                return Select(level, Lambda(arguments[1]), inSet);
        }

        throw new NotSupportedException($"'{step.Method.Name}' has no translation to SQL.");
    }

    /// <summary>The operators that mean over a set's values what they mean over its rows.</summary>
    private static readonly HashSet<string> OverValues = new(StringComparer.Ordinal)
    {
        "Skip", "Take", "TakeLast", "SkipLast", "Reverse", "Distinct", "Concat", "Union", "Intersect", "Except", "AsQueryable", "Select",
    };

    /// <summary>Operators a per-row filter commutes with: running the filter after them changes nothing.</summary>
    private static bool Commutes(MethodCallNode step) => step.Method.Name is "Where" or "OrderBy" or "OrderByDescending"
        or "ThenBy" or "ThenByDescending" or "Reverse" or "Distinct" or "Intersect" or "Except" or "AsQueryable"
        or "Cast" or "OfType";

    // ---------------------------------------------------------------- operators

    private SqlLevel Where(SqlLevel level, LambdaNode predicate, List<LambdaExpression>? residual)
    {
        if (predicate.Parameters.Count != 1)
        {
            throw new NotSupportedException("The indexed Where has no translation to SQL.");
        }

        var target = level.Open();
        var row = Row(predicate);

        if (TryPredicate(predicate, predicate.Body, out var whole))
        {
            target.Conditions.Add(new SqlPredicate(whole, row));
            return target;
        }

        // Inside a set or a branch nothing runs client-side: the whole chain translates, or none of it does.
        if (residual is null)
        {
            throw new NotSupportedException($"'{Text(predicate)}' cannot be expressed in SQL.");
        }

        var pushed = new List<SqlCondition>();
        var leftOver = new List<ExpressionNode>();
        foreach (var conjunct in NodePredicates.Conjuncts(predicate.Body))
        {
            if (TryPredicate(predicate, conjunct, out var filter))
            {
                pushed.Add(new SqlPredicate(filter, row));
            }
            else if (RelationalSql.CrossesRelation(conjunct))
            {
                // A relation runs on the store or not at all.
                throw new NotSupportedException($"'{Text(predicate)}' tests a relation in a way that cannot be expressed in SQL.");
            }
            else if (SetExpressions.Touches(conjunct))
            {
                // A test of the queried set the store cannot run needs the set itself in memory — not something a
                // filter over this level's rows can do.
                throw new NotSupportedException(
                    $"'{Text(predicate)}' tests the queried set in a way that cannot be expressed in SQL.");
            }
            else
            {
                leftOver.Add(conjunct);
            }
        }

        target.Conditions.AddRange(pushed);
        _pushed = pushed.Count > 0;
        residual.AddRange(leftOver.Select(conjunct => (LambdaExpression)FilterInterpreter.RebuildPredicate<TEntity>(predicate, conjunct)));
        return target;
    }

    private SqlLevel Order(SqlLevel level, LambdaNode key, bool descending, bool replace)
    {
        var ordering = Ordering(key, descending);
        var target = level.Open();
        if (replace)
        {
            target.Orderings = [];
        }

        if (ordering is not null)
        {
            target.Orderings.Add(ordering);
        }

        return target;
    }

    /// <summary>What a key orders by, or null when it reads nothing of the row.</summary>
    private SqlOrdering? Ordering(LambdaNode key, bool descending)
    {
        // A sort of the options that places its nulls wraps its key to say so.
        var nulls = NullsOrder.Default;
        if (NodeEvaluation.Unwrap(key.Body) is MethodCallNode { Method.Name: nameof(PlacedKey.Of), Arguments: [var placed, var where, _] } call
            && call.Method.DeclaringType?.Name == typeof(PlacedKey).FullName
            && NodeEvaluation.TryValue(where, out var wanted) && wanted is NullsOrder order)
        {
            nulls = order;
            key = new LambdaNode { Parameters = key.Parameters, Body = placed };
        }

        if (key.Body is MemberNode && FilterInterpreter.KeyPath(key) is { } path && _configuration.ColumnFor(path) is not null)
        {
            return new SqlOrdering(path, descending, nulls);
        }

        if (SetExpressions.Touches(key.Body))
        {
            throw new NotSupportedException($"'{Text(key)}' computes its key over the queried set.");
        }

        var (body, scope) = FilterInterpreter.Rebuilt(key);
        switch (SortKey.Read(body, scope with { Relations = Relations.Values }))
        {
            case null:
                return null;
            case ColumnValue member:
                SqlSortKey.Column(_configuration, member);
                return new SqlOrdering(member.Path, descending, nulls);
            case var value:
                var ordering = new SqlOrdering(value is RelatedValue related ? related.Member.Text : Text(key), descending, nulls, value);
                new SqlLevelRenderer<TEntity>(this, [], trial: true).Check(ordering);
                return ordering;
        }
    }

    private static SqlLevel Skip(SqlLevel level, long count)
    {
        if (count <= 0)
        {
            return level;
        }

        var target = level.Window is null ? level : SqlLevel.Over(level);
        target.Offset += count;
        if (target.Limit is { } limit)
        {
            target.Limit = Math.Max(limit - count, 0);
        }

        return target;
    }

    private static SqlLevel Take(SqlLevel level, long count)
    {
        var target = level.Window is null ? level : SqlLevel.Over(level);
        var kept = Math.Max(count, 0);
        target.Limit = target.Limit is { } limit ? Math.Min(limit, kept) : kept;
        return target;
    }

    private SqlLevel Reverse(SqlLevel level)
    {
        var target = level.Open();
        target.Orderings = Inverted(target);
        return target;
    }

    private SqlLevel TakeLast(SqlLevel level, long count)
    {
        var source = level.Open();
        var original = Ordered(source);
        source.Orderings = Inverted(source);
        source.Limit = Math.Max(count, 0);

        var outer = SqlLevel.Over(source);
        outer.Orderings = original;
        return outer;
    }

    private SqlLevel SkipLast(SqlLevel level, long count)
    {
        var original = Ordered(level);
        var column = Helper();
        var window = new SqlWindow(column, SqlWindowKind.RowNumber, [], Inverted(level), null, null);
        var outer = Windowed(level, window, new SqlHelperTest(column, ">", Math.Max(count, 0)));
        outer.Orderings = original;
        return outer;
    }

    private SqlLevel While(SqlLevel level, LambdaNode predicate, bool take)
    {
        if (predicate.Parameters.Count != 1)
        {
            throw new NotSupportedException("The indexed TakeWhile and SkipWhile have no translation to SQL.");
        }

        if (!TryPredicate(predicate, predicate.Body, out var test))
        {
            throw new NotSupportedException($"'{Text(predicate)}' cannot be expressed in SQL.");
        }

        var column = Helper();
        var window = new SqlWindow(column, SqlWindowKind.RunningFailures, [], TieBroken(level.Orderings), test, Row(predicate));
        return Windowed(level, window, new SqlHelperTest(column, take ? "=" : ">", 0));
    }

    /// <summary>One row per key, or per value once the set is projected to a member.</summary>
    private SqlLevel Unique(SqlLevel level) =>
        level.MayHaveDuplicates ? FirstPerKey(level, level.Projection is { } member ? [member] : KeyMembers()) : level;

    private SqlLevel FirstPerKey(SqlLevel level, IReadOnlyList<string> members)
    {
        var column = Helper();
        var window = new SqlWindow(column, SqlWindowKind.RowNumber, members, TieBroken(level.Orderings), null, null);
        var outer = Windowed(level, window, new SqlHelperTest(column, "=", 1));
        outer.MayHaveDuplicates = false;
        return outer;
    }

    private SqlLevel KeyIn(SqlLevel level, SqlLevel other, bool negated)
    {
        var target = level.Open();
        target.Conditions.Add(new SqlKeyIn(other, negated, level.Projection));
        return Unique(target);
    }

    private SqlLevel Select(SqlLevel level, LambdaNode selector, bool inSet)
    {
        // The identity projection is a no-op; projecting to one member is how a set offers values to Contains,
        // Max and their kin. The read itself answers entities.
        if (NodeEvaluation.Unwrap(selector.Body) is ParameterNode parameter && parameter.Id == Row(selector))
        {
            return level;
        }

        if (!inSet || level.Projection is not null)
        {
            throw new NotSupportedException("A projection has no translation unless it takes one member of the rows of a set a predicate tests.");
        }

        var target = level.Pages ? SqlLevel.Over(level) : level;
        target.Projection = Mapped(selector);
        target.MayHaveDuplicates |= KeyMembers() is not [var key] || key != target.Projection;
        return target;
    }

    /// <summary>A helper column computed on the level's rows, tested by a level over it.</summary>
    private static SqlLevel Windowed(SqlLevel level, SqlWindow window, SqlCondition keep)
    {
        var inner = level.Open();
        inner.Window = window;
        var outer = SqlLevel.Over(inner);
        outer.Conditions.Add(keep);
        return outer;
    }

    // ---------------------------------------------------------------- reading arguments

    /// <summary>
    ///     Interprets a predicate (or one conjunct of it) and checks that it renders — the dialect decides
    ///     functions, and a set inside it must translate whole.
    /// </summary>
    public bool TryPredicate(LambdaNode predicate, ExpressionNode part, out QueryFilter filter)
    {
        try
        {
            filter = FilterInterpreter.Interpret(predicate, part);
            new SqlLevelRenderer<TEntity>(this, [], trial: true).Check(new SqlPredicate(filter, Row(predicate)));
            return true;
        }
        catch (NotSupportedException)
        {
            filter = null!;
            return false;
        }
    }

    private string Mapped(LambdaNode key)
    {
        RequireWhole(key);
        var path = FilterInterpreter.KeyPath(key)
                   ?? throw new NotSupportedException($"'{Text(key)}' is not a member of the row.");
        return _configuration.ColumnFor(path) is not null
            ? path
            : throw new NotSupportedException($"'{typeof(TEntity).Name}' has no mapped member '{path}'.");
    }

    /// <summary>
    ///     Refuses a key that a conversion takes something from: rows that differ in the column tie by <c>(int)order.Total</c>,
    ///     and by a <c>float</c>, which has seven digits.
    /// </summary>
    private static void RequireWhole(LambdaNode key)
    {
        if (key.Body is not UnaryNode || NodeEvaluation.ToExpression(key) is not LambdaExpression { Body: var body })
        {
            return;
        }

        for (; body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion; body = conversion.Operand)
        {
            if (ValueInterpreter.Narrows(conversion)
                || (ValueInterpreter.Converts(conversion) && (Nullable.GetUnderlyingType(conversion.Type) ?? conversion.Type) == typeof(float)))
            {
                throw new NotSupportedException($"'{Text(key)}' is not the value the column holds.");
            }
        }
    }

    private IReadOnlyList<string> Members(LambdaNode key)
    {
        // A single member, or an anonymous type of members: x => new { x.A, x.B }.
        if (NodeEvaluation.Unwrap(key.Body) is NewNode { Arguments: { Count: > 0 } arguments })
        {
            return arguments.Select(argument => Mapped(new LambdaNode { Parameters = key.Parameters, Body = argument })).ToList();
        }

        return [Mapped(key)];
    }

    private IReadOnlyList<string> KeyMembers() => _configuration.Keys.Select(key => key.Property.Name).ToList();

    /// <summary>The level's ordering, or the key when it has none — what a position means on an unordered level.</summary>
    private List<SqlOrdering> Ordered(SqlLevel level) =>
        level.Orderings.Count > 0 ? level.Orderings.ToList() : KeyMembers().Select(member => new SqlOrdering(member, false)).ToList();

    /// <summary>The level's order the other way round, down to its ties.</summary>
    private List<SqlOrdering> Inverted(SqlLevel level) => TieBroken(level.Orderings).Select(ordering => ordering.Inverted()).ToList();

    /// <summary>An ordering that ends with the key, so rows that tie are taken in the same order on every run.</summary>
    public List<SqlOrdering> TieBroken(IEnumerable<SqlOrdering> ordering)
    {
        var result = ordering.ToList();
        foreach (var key in KeyMembers())
        {
            if (!result.Any(existing => string.Equals(existing.Member, key, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(new SqlOrdering(key, false));
            }
        }

        return result;
    }

    private string Helper() => $"__eq_{++_helpers}";

    /// <summary>Marks the relation tests of every predicate a query expression hands its operators, at any depth.</summary>
    private sealed class RelationMarker(RelationalRelations relations) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var visited = (MethodCallExpression)base.VisitMethodCall(node);
            if (visited.Method.DeclaringType != typeof(Queryable) || !Predicates.Contains(visited.Method.Name))
            {
                return visited;
            }

            // Only a predicate's lambda: a sort by a related row's boolean is a value to read, not a test.
            var arguments = visited.Arguments.Select(argument =>
                argument is UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression { Parameters.Count: 1 } predicate }
                    ? Expression.Quote(RelationPredicates.Mark(predicate, relations.Navigation))
                    : argument);
            return visited.Update(visited.Object, arguments);
        }

        private static readonly HashSet<string> Predicates = new(StringComparer.Ordinal)
        {
            nameof(Queryable.Where), nameof(Queryable.TakeWhile), nameof(Queryable.SkipWhile), nameof(Queryable.Any),
            nameof(Queryable.All), nameof(Queryable.Count), nameof(Queryable.LongCount), nameof(Queryable.First),
            nameof(Queryable.FirstOrDefault), nameof(Queryable.Last), nameof(Queryable.LastOrDefault),
        };
    }

    private static long Count(ExpressionNode argument) =>
        NodeEvaluation.TryValue(argument, out var value) && value is int or long
            ? Convert.ToInt64(value)
            : throw new NotSupportedException("A Skip or Take count must be a value known when the read is built.");

    private static bool IsRange(ExpressionNode argument) =>
        NodeEvaluation.TryValue(argument, out var value) && value is Range;

    private static LambdaNode Lambda(ExpressionNode argument) => SetExpressions.Lambda(argument);

    private static int? Row(LambdaNode lambda) => lambda.Parameters is [var parameter, ..] ? parameter.Id : null;

    private static bool SameElement(MethodCallNode step) =>
        step.Method.GenericArguments is not [var element] || element.Name == typeof(TEntity).FullName;

    /// <summary>How a step reads in a plan: its name and its arguments, closures already folded.</summary>
    public static string Describe(MethodCallNode step)
    {
        var arguments = (step.Arguments ?? []).Skip(1).Select(argument => argument switch
        {
            UnaryNode { Operand: LambdaNode lambda } => Text(lambda),
            LambdaNode lambda => Text(lambda),
            ConstantNode { Value: IRecordedQuery query } => query.ToString(),
            ConstantNode constant => constant.Value?.ToString() ?? "null",
            MethodCallNode branch => Text(branch),
            _ => "…",
        });

        return $"{step.Method.Name}({string.Join(", ", arguments)})";
    }

    private static string Text(ExpressionNode node)
    {
        try
        {
            return NodeEvaluation.ToExpression(node).ToString();
        }
        catch (Exception)
        {
            return node.GetType().Name;
        }
    }
}
