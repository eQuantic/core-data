using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading.Tasks;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     A customized read lowered to options without a customization, for a store that has no query to nest one in: its
///     filters become the filter, its orderings the sortings, its <c>Take</c> a limit. The first step that is none of those
///     and everything after it run in memory, over the rows of what was lowered.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
internal sealed class LoweredRead<TEntity>
    where TEntity : class
{
    private readonly RecordedRead<TEntity> _read;
    private readonly IQueryable<TEntity> _query;
    private readonly StoreRules _rules;
    private readonly bool _unrecorded;
    private readonly bool _ignoresFilters;
    private readonly int _lowered;
    private readonly List<MethodCallExpression> _steps;

    private LoweredRead(RecordedRead<TEntity> read, IQueryable<TEntity> query, StoreRules rules, bool unrecorded, bool ignoresFilters)
    {
        _read = read;
        _query = query;
        _rules = rules;
        _unrecorded = unrecorded;
        _ignoresFilters = ignoresFilters;
        _steps = Steps(query.Expression);

        Options = new QueryOptions<TEntity>();
        if (ignoresFilters)
        {
            Options.IgnoringQueryFilters();
        }

        Expression<Func<TEntity, bool>>? filter = null;
        var sorts = new List<(LambdaExpression Key, bool Descending, NullsOrder Nulls)>();
        foreach (var step in _steps)
        {
            if (!TryLower(step, ref filter, sorts))
            {
                break;
            }

            _lowered++;
        }

        // Said before anything is read: no opt-in would let these steps run.
        foreach (var argument in _steps.Skip(_lowered).SelectMany(step => step.Arguments.Skip(1)))
        {
            rules.RefuseRelations(argument);
        }

        if (filter is not null)
        {
            Options.Where(filter);
        }

        foreach (var (key, descending, nulls) in sorts)
        {
            Sort(descending ? nameof(QueryOptions<TEntity>.ThenByDescending) : nameof(QueryOptions<TEntity>.ThenBy), key, nulls);
        }
    }

    /// <summary>The options of the lowered part. The options' own opt-ins are the caller's to carry over.</summary>
    public QueryOptions<TEntity> Options { get; }

    /// <summary>The rows the lowered part keeps, or null for all.</summary>
    public int? Take { get; private set; }

    /// <summary>Whether steps are left to run in memory.</summary>
    public bool HasClientSteps => _unrecorded || _lowered < _steps.Count;

    /// <summary>What runs in memory, for a message, a plan and a log.</summary>
    public string ClientText => _unrecorded
        ? $"the {RecordedRead<TEntity>.Name(_read.UnrecordedStage!.Value)}, which cannot be recorded ({_read.UnrecordedReason})"
        : string.Join(", then ", _steps.Skip(_lowered).Select((step, index) =>
            $"'{Text(step)}' of the {RecordedRead<TEntity>.Name(_read.StageAt(_lowered + index + 1))}"));

    /// <summary>One note per step of a customization, saying where it runs.</summary>
    public IEnumerable<string> Notes()
    {
        for (var index = 0; index < _steps.Count; index++)
        {
            var stage = _read.StageAt(index + 1);
            if (stage is ReadStage.BeforeCustomization or ReadStage.AfterCustomization)
            {
                yield return $"The {RecordedRead<TEntity>.Name(stage)}'s {Text(_steps[index])} " +
                             (index < _lowered ? "joins the read's own filter, order or limit." : "runs client-side.");
            }
        }

        if (_unrecorded)
        {
            yield return $"Runs client-side: {ClientText}.";
        }
    }

    /// <summary>Lowers the read, or answers null when its options carry no customization.</summary>
    /// <param name="options">The options.</param>
    /// <param name="callFilter">The call's own filter, which applies before the after-customization.</param>
    /// <param name="rules">What the steps left to run in memory keep to.</param>
    public static LoweredRead<TEntity>? Of(QueryOptions<TEntity>? options, Expression<Func<TEntity, bool>>? callFilter, StoreRules rules) =>
        options is { BeforeCustomization: not null } or { AfterCustomization: not null }
            ? Lower(RecordedRead<TEntity>.Record(options, globalFilter: null, callFilter), options, rules)
            : null;

    private static LoweredRead<TEntity> Lower(RecordedRead<TEntity> read, QueryOptions<TEntity> options, StoreRules rules) =>
        new(read, read.Query, rules, read.UnrecordedStage is not null, options.IgnoreQueryFilters);

    /// <summary>Runs what is left over the rows of the lowered part, each set a step tests read whole.</summary>
    public async Task<List<TEntity>> FinishAsync(List<TEntity> rows, Func<LoweredRead<TEntity>, Task<List<TEntity>>> readAsync)
    {
        if (_unrecorded)
        {
            return _read.Remainder!(_rules.Over(rows)).ToList();
        }

        if (_lowered == _steps.Count)
        {
            return rows;
        }

        var source = _lowered == 0 ? Root(_query.Expression) : _steps[_lowered - 1];
        var handed = rows.AsQueryable();
        var sets = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
        foreach (var set in RecordedSets.In(_query.Expression, source, _read.Recorder))
        {
            if (sets.ContainsKey(set))
            {
                continue;
            }

            if (ReferenceEquals(((IQueryable)set).Expression, source))
            {
                sets[set] = handed;
                continue;
            }

            sets[set] = set is IQueryable<TEntity> query
                ? (await readAsync(new LoweredRead<TEntity>(_read, query, _rules, unrecorded: false, _ignoresFilters)).ConfigureAwait(false)).AsQueryable()
                : throw new NotSupportedException("A step that runs client-side tests a projection of the queried set; test the set itself.");
        }

        var rebound = RecordedSets.Rebind(_query.Expression, source, Expression.Constant(handed), sets);
        return _rules.Run<TEntity>(rebound);
    }

    private bool TryLower(MethodCallExpression step, ref Expression<Func<TEntity, bool>>? filter,
        List<(LambdaExpression Key, bool Descending, NullsOrder Nulls)> sorts)
    {
        var argument = step.Arguments.Count == 2 ? step.Arguments[1] : null;
        if (step.Method.Name == nameof(Queryable.Take) && argument is { } count && count.Type == typeof(int) && !count.ReadsParameter())
        {
            var kept = Math.Max((int)count.GetValue()!, 0);
            Take = Take is { } already ? Math.Min(already, kept) : kept;
            return true;
        }

        // Past a limit a filter or an order would reach rows the limit left out.
        if (Take is not null || argument is not UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression { Parameters.Count: 1 } lambda })
        {
            return false;
        }

        switch (step.Method.Name)
        {
            case nameof(Queryable.Where) when RecordedSets.In(lambda.Body, step, _read.Recorder).Count == 0:
                var predicate = (Expression<Func<TEntity, bool>>)lambda;
                filter = filter is null
                    ? predicate
                    : Expression.Lambda<Func<TEntity, bool>>(Expression.AndAlso(filter.Body, predicate.Inline(filter.Parameters[0])), filter.Parameters);
                return true;
            case nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending)
                when Placed(lambda) is var (key, nulls) && RecordedSets.In(key.Body, step, _read.Recorder).Count == 0
                     && (SortKey.Settled(key) is not { } settled || IsMember(settled)):
                if (step.Method.Name.StartsWith("Order", StringComparison.Ordinal))
                {
                    sorts.Clear();
                }

                sorts.Add((key, step.Method.Name.EndsWith("Descending", StringComparison.Ordinal), nulls));
                return true;
            default:
                return false;
        }
    }

    /// <summary>A sort's key without the wrapping that places its nulls, and where they go.</summary>
    private static (LambdaExpression Key, NullsOrder Nulls) Placed(LambdaExpression key) =>
        key.Body is MethodCallExpression { Method.Name: nameof(PlacedKey.Of) } placed && placed.Method.DeclaringType == typeof(PlacedKey)
                                                                                 && placed.Arguments[1] is ConstantExpression { Value: NullsOrder nulls }
            ? (Expression.Lambda(((UnaryExpression)placed.Arguments[0]).Operand, key.Parameters), nulls)
            : (key, NullsOrder.Default);

    private static bool IsMember(LambdaExpression key)
    {
        var body = key.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert } conversion)
        {
            body = conversion.Operand;
        }

        return body is MemberExpression;
    }

    private void Sort(string method, LambdaExpression key, NullsOrder nulls) =>
        typeof(QueryOptions<TEntity>).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Single(candidate => candidate.Name == method && candidate.IsGenericMethodDefinition && candidate.GetParameters().Length == 2)
            .MakeGenericMethod(key.ReturnType)
            .Invoke(Options, [key, nulls]);

    private static List<MethodCallExpression> Steps(Expression expression)
    {
        var steps = new List<MethodCallExpression>();
        while (expression is MethodCallExpression { Method.IsStatic: true, Arguments.Count: > 0 } call)
        {
            steps.Add(call);
            expression = call.Arguments[0];
        }

        steps.Reverse();
        return steps;
    }

    private static Expression Root(Expression expression)
    {
        while (expression is MethodCallExpression { Method.IsStatic: true, Arguments.Count: > 0 } call)
        {
            expression = call.Arguments[0];
        }

        return expression;
    }

    private static string Text(MethodCallExpression step) =>
        $"{step.Method.Name}({string.Join(", ", step.Arguments.Skip(1).Select(argument => argument is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : argument))})";
}
