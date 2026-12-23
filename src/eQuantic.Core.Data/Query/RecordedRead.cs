using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Linq.Expressions.Nodes;
using eQuantic.Linq.Web;

namespace eQuantic.Core.Data.Query;

/// <summary>The stages of a read, in the order every provider applies them.</summary>
internal enum ReadStage
{
    /// <summary>The global query filter, applied to the table itself.</summary>
    GlobalFilter,

    /// <summary>The before-customization.</summary>
    BeforeCustomization,

    /// <summary>The options' <c>Specification</c>.</summary>
    Specification,

    /// <summary>The options' <c>Filter</c>.</summary>
    Filter,

    /// <summary>The call's own filter: an id, the predicate of <c>GetFilteredAsync</c>, a specification argument.</summary>
    CallFilter,

    /// <summary>The options' sortings.</summary>
    Sortings,

    /// <summary>The after-customization.</summary>
    AfterCustomization,
}

/// <summary>
///     One read, recorded: every stage of the options applied in their fixed order to a recording of the table —
///     global query filter, before-customization, <c>Specification</c>, <c>Filter</c>, the call's own filter,
///     sortings, after-customization — so a repository that translates reads itself translates them as one
///     query, and a customization receives exactly what every stage before it built.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
internal sealed class RecordedRead<TEntity>
    where TEntity : class
{
    private RecordedRead(RecordedQuery<TEntity> root, IQueryable<TEntity> query,
        IReadOnlyList<(ReadStage Stage, int Depth)> stages, ReadStage? unrecorded, string? unrecordedReason,
        Func<IQueryable<TEntity>, IQueryable<TEntity>>? remainder)
    {
        Root = root;
        Query = query;
        Stages = stages;
        UnrecordedStage = unrecorded;
        UnrecordedReason = unrecordedReason;
        Remainder = remainder;
    }

    /// <summary>The recording's root, standing for every row of the table.</summary>
    public RecordedQuery<TEntity> Root { get; }

    /// <summary>The recording the read belongs to.</summary>
    public QueryRecorder Recorder => Root.Recorder;

    /// <summary>
    ///     The recorded read — or, when a customization could not be recorded, the read up to that customization,
    ///     which is the set it has to be run on.
    /// </summary>
    public IQueryable<TEntity> Query { get; }

    /// <summary>
    ///     Where each stage that added calls ends on the read's spine — the chain of sources from the read back to
    ///     the root — so a translator can say which stage each call came from.
    /// </summary>
    public IReadOnlyList<(ReadStage Stage, int Depth)> Stages { get; }

    /// <summary>The first stage that could not be recorded, or null when the whole read was.</summary>
    public ReadStage? UnrecordedStage { get; }

    /// <summary>Why <see cref="UnrecordedStage" /> could not be recorded.</summary>
    public string? UnrecordedReason { get; }

    /// <summary>
    ///     The stages from <see cref="UnrecordedStage" /> on, to run over the rows of <see cref="Query" /> — only
    ///     ever client-side, behind the opt-in. Null when the whole read was recorded.
    /// </summary>
    public Func<IQueryable<TEntity>, IQueryable<TEntity>>? Remainder { get; }

    /// <summary>The recorded read in the engine's node model — closures folded, the recording kept as constants.</summary>
    public ExpressionNode ToNode() => NodeEvaluation.Serializer.ToNode(Query.Expression);

    /// <summary>The stage the call at the given spine depth (1 is the call right over the root) came from.</summary>
    public ReadStage StageAt(int depth)
    {
        foreach (var (stage, end) in Stages)
        {
            if (depth <= end)
            {
                return stage;
            }
        }

        return ReadStage.AfterCustomization;
    }

    /// <summary>Records a read of the given options.</summary>
    /// <param name="options">The query options, or null.</param>
    /// <param name="globalFilter">The global query filter, or null when none applies.</param>
    /// <param name="callFilter">The call's own filter, or null.</param>
    public static RecordedRead<TEntity> Record(QueryOptions<TEntity>? options,
        Expression<Func<TEntity, bool>>? globalFilter, Expression<Func<TEntity, bool>>? callFilter)
    {
        var root = QueryRecorder.Start<TEntity>();
        var steps = Steps(options, globalFilter, callFilter);
        var stages = new List<(ReadStage Stage, int Depth)>();
        IQueryable<TEntity> query = root;

        for (var index = 0; index < steps.Count; index++)
        {
            var (stage, step) = steps[index];
            var (next, refusal) = TryRecord(root.Recorder, query, step, stage);
            if (refusal is not null)
            {
                var remainder = steps.Skip(index).Select(pending => pending.Step).ToList();
                return new RecordedRead<TEntity>(root, query, stages, stage, refusal,
                    rows => remainder.Aggregate(rows, (current, pending) => pending(current)));
            }

            query = next!;
            var depth = Depth(query.Expression);
            if (stages.Count == 0 || depth > stages[^1].Depth)
            {
                stages.Add((stage, depth));
            }
        }

        return new RecordedRead<TEntity>(root, query, stages, null, null, null);
    }

    /// <summary>The number of calls on an expression's spine: from the read back to the recording's root.</summary>
    public static int Depth(Expression expression)
    {
        var depth = 0;
        while (expression is MethodCallExpression { Method.IsStatic: true, Arguments.Count: > 0 } call)
        {
            depth++;
            expression = call.Arguments[0];
        }

        return depth;
    }

    private static List<(ReadStage Stage, Func<IQueryable<TEntity>, IQueryable<TEntity>> Step)> Steps(
        QueryOptions<TEntity>? options, Expression<Func<TEntity, bool>>? globalFilter,
        Expression<Func<TEntity, bool>>? callFilter)
    {
        var steps = new List<(ReadStage, Func<IQueryable<TEntity>, IQueryable<TEntity>>)>();
        if (globalFilter is not null)
        {
            steps.Add((ReadStage.GlobalFilter, query => query.Where(globalFilter)));
        }

        if (options?.BeforeCustomization is { } before)
        {
            steps.Add((ReadStage.BeforeCustomization, before));
        }

        if (options?.Specification is { } specification)
        {
            steps.Add((ReadStage.Specification, query => query.Where(specification.SatisfiedBy())));
        }

        if (options?.Filter is { } filter)
        {
            steps.Add((ReadStage.Filter, query => query.Where(filter)));
        }

        if (callFilter is not null)
        {
            steps.Add((ReadStage.CallFilter, query => query.Where(callFilter)));
        }

        if (options is { Sortings.Count: > 0 })
        {
            steps.Add((ReadStage.Sortings, query => Sorted(query, options)));
        }

        if (options?.AfterCustomization is { } after)
        {
            steps.Add((ReadStage.AfterCustomization, after));
        }

        return steps;
    }

    /// <summary>Applies the sortings the way every provider does: the first replaces, the rest extend.</summary>
    private static IQueryable<TEntity> Sorted(IQueryable<TEntity> query, QueryOptions<TEntity> options)
    {
        var first = true;
        foreach (var sort in options.Sortings.Where(sort => sort is not null))
        {
            var method = (first, sort.Direction) switch
            {
                (true, SortDirection.Descending) => nameof(Queryable.OrderByDescending),
                (true, _) => nameof(Queryable.OrderBy),
                (false, SortDirection.Descending) => nameof(Queryable.ThenByDescending),
                _ => nameof(Queryable.ThenBy),
            };

            var key = PlacedKey.Selector(sort.KeySelector, options.NullsOrderOf(sort), sort.Direction == SortDirection.Descending);
            query = query.Provider.CreateQuery<TEntity>(Expression.Call(typeof(Queryable), method,
                [typeof(TEntity), key.ReturnType], query.Expression, Expression.Quote(key)));
            first = false;
        }

        return query;
    }

    private static (IQueryable<TEntity>? Query, string? Refusal) TryRecord(QueryRecorder recorder,
        IQueryable<TEntity> input, Func<IQueryable<TEntity>, IQueryable<TEntity>> step, ReadStage stage)
    {
        IQueryable<TEntity> output;
        try
        {
            output = step(input);
        }
        catch (RecordingRefusedException)
        {
            return (null, $"the {Name(stage)} runs the query it is handed while it is being built");
        }

        if (output is null)
        {
            throw new InvalidOperationException($"The {Name(stage)} returned null instead of a query.");
        }

        if (!recorder.Owns(output) || !Reaches(output.Expression, input.Expression))
        {
            return (null, $"the {Name(stage)} returns a query that was not built on the one it was handed");
        }

        return (output, null);
    }

    /// <summary>Whether the output's spine passes through the input — whether the stage built on what it got.</summary>
    private static bool Reaches(Expression output, Expression input)
    {
        var current = output;
        while (true)
        {
            if (ReferenceEquals(current, input))
            {
                return true;
            }

            if (current is not MethodCallExpression { Method.IsStatic: true, Arguments.Count: > 0 } call)
            {
                return false;
            }

            current = call.Arguments[0];
        }
    }

    /// <summary>How a stage reads in a message.</summary>
    public static string Name(ReadStage stage) => stage switch
    {
        ReadStage.GlobalFilter => "global query filter",
        ReadStage.BeforeCustomization => "before-customization",
        ReadStage.Specification => "specification",
        ReadStage.Filter => "filter",
        ReadStage.CallFilter => "call's own filter",
        ReadStage.Sortings => "sortings",
        _ => "after-customization",
    };
}
