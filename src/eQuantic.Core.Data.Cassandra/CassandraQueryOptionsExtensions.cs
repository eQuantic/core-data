using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Linq.Expressions.Nodes;
using global::Cassandra;

namespace eQuantic.Core.Data.Cassandra;

/// <summary>Cassandra-specific query-option opt-ins. Every capability beyond the native access path is explicit:
/// <see cref="AllowFiltering{TEntity}" /> acknowledges a server-side scan, <see cref="AllowClientEvaluation{TEntity}" />
/// acknowledges client-side residual filtering. The default (no opt-in) rejects both, so costs never ship silently.</summary>
public static class CassandraQueryOptionsExtensions
{
    // Opt-ins are tracked per options instance so the diagnostic Tag stays free for the caller's own use.
    private static readonly ConditionalWeakTable<object, object> FilteringOptIns = new();
    private static readonly ConditionalWeakTable<object, object> ClientEvaluationOptIns = new();
    private static readonly ConditionalWeakTable<object, object> Consistencies = new();

    /// <summary>
    ///     Opts this query into <c>ALLOW FILTERING</c>, letting it filter on non-key columns. This is a scan —
    ///     use it deliberately; the default (without this) rejects non-key filters so accidental scans do not ship.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="options">The query options.</param>
    /// <returns>The same options for chaining.</returns>
    public static QueryOptions<TEntity> AllowFiltering<TEntity>(this QueryOptions<TEntity> options)
        where TEntity : class
    {
        FilteringOptIns.GetValue(options, static _ => new object());
        return options;
    }

    /// <summary>
    ///     Opts this query into client-side evaluation of the filter clauses CQL cannot express (<c>OR</c> across
    ///     columns, <c>!=</c>, <c>NULL</c> comparisons, arbitrary predicates): the pushed-down part runs on the
    ///     cluster and the residual runs over the fetched rows. The fetch is a superset of the result — combine
    ///     with a partition-scoped filter to keep it bounded; an unscoped residual additionally requires
    ///     <see cref="AllowFiltering{TEntity}" /> because it scans the table.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="options">The query options.</param>
    /// <returns>The same options for chaining.</returns>
    public static QueryOptions<TEntity> AllowClientEvaluation<TEntity>(this QueryOptions<TEntity> options)
        where TEntity : class
    {
        ClientEvaluationOptIns.GetValue(options, static _ => new object());
        return options;
    }

    /// <summary>
    ///     Applies a consistency level to this query's reads (e.g. <c>LocalQuorum</c> for read-your-writes across
    ///     replicas), overriding the cluster default for this statement only.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="options">The query options.</param>
    /// <param name="consistency">The consistency level.</param>
    /// <returns>The same options for chaining.</returns>
    public static QueryOptions<TEntity> WithConsistency<TEntity>(this QueryOptions<TEntity> options, ConsistencyLevel consistency)
        where TEntity : class
    {
        Consistencies.AddOrUpdate(options, consistency);
        return options;
    }

    /// <summary>Gives a read lowered from another the opt-ins and the consistency of that one.</summary>
    internal static void CopyTo(object from, object to)
    {
        if (IsAllowFilteringOptedIn(from))
        {
            FilteringOptIns.GetValue(to, static _ => new object());
        }

        if (IsClientEvaluationOptedIn(from))
        {
            ClientEvaluationOptIns.GetValue(to, static _ => new object());
        }

        if (ConsistencyOf(from) is { } consistency)
        {
            Consistencies.AddOrUpdate(to, consistency);
        }
    }

    internal static bool IsAllowFilteringOptedIn(object? options) =>
        options is not null && FilteringOptIns.TryGetValue(options, out _);

    internal static bool IsClientEvaluationOptedIn(object? options) =>
        options is not null && ClientEvaluationOptIns.TryGetValue(options, out _);

    internal static ConsistencyLevel? ConsistencyOf(object? options) =>
        options is not null && Consistencies.TryGetValue(options, out var value) ? (ConsistencyLevel)value : null;
}

/// <summary>One branch of an OR-split query: its rendered <c>WHERE</c> fragment and bound values.</summary>
/// <param name="Where">The branch's <c>WHERE</c> fragment (ANDed with the plan's common conjunction).</param>
/// <param name="Values">The branch's bound values, in order.</param>
internal sealed record CassandraCqlAlternative(string Where, object?[] Values);

/// <summary>
///     The pushdown plan for one Cassandra read: the CQL <c>WHERE</c> conjunction the cluster executes, the
///     OR branches that run as parallel single-partition queries (merged and de-duplicated client-side), the
///     residual conjuncts the library evaluates client-side, and the cost facts a caller (or a plan explain)
///     needs to reason about it.
/// </summary>
/// <param name="Where">The pushed-down <c>WHERE</c> conjunction (empty when nothing pushes down).</param>
/// <param name="Values">The bound values of the pushed clauses, in order.</param>
/// <param name="RequiresAllowFiltering">Whether the pushed clauses need CQL <c>ALLOW FILTERING</c>.</param>
/// <param name="Residual">The conjuncts CQL cannot express, to be evaluated client-side over the fetched rows.</param>
/// <param name="Alternatives">The OR branches, each a native partition-pinned query (empty when there is no split).</param>
/// <param name="PartitionScoped">Whether a pushed clause (or every OR branch) pins the partition.</param>
internal sealed record CassandraCqlPlan(
    string Where,
    object?[] Values,
    bool RequiresAllowFiltering,
    IReadOnlyList<LambdaExpression> Residual,
    IReadOnlyList<CassandraCqlAlternative> Alternatives,
    bool PartitionScoped)
{
    /// <summary>Whether a customization leaves the read steps to run in memory, over the rows the cluster returns.</summary>
    public bool EndsInMemory { get; init; }

    /// <summary>Whether the cluster answers the read, in one statement.</summary>
    public bool IsOneStatement => Residual.Count == 0 && Alternatives.Count == 0 && !EndsInMemory;

    /// <summary>Human-readable description of the residual conjunction (empty when fully pushed down).</summary>
    public string ResidualText => string.Join(" AND ", Residual.Select(residual => residual.Body.ToString()));

    /// <summary>
    ///     The same read with its longest pushed <c>IN</c> split in chunks of <see cref="CassandraCqlRenderer.InChunkSize" />
    ///     keys, when it holds more than one chunk and the plan has no OR split: the common conjunction without it, and one
    ///     alternative per chunk. <c>null</c> when nothing is split.
    /// </summary>
    public CassandraCqlChunks? Chunks { get; init; }

    /// <summary>
    ///     The plan a read of rows runs: one query per chunk of its longest <c>IN</c> (as alternatives, merged and
    ///     de-duplicated by primary key), or this plan when nothing is split. A count, an aggregate, a group or a page binds
    ///     the whole list in one statement instead, as it has one answer per statement.
    /// </summary>
    public CassandraCqlPlan Chunked() => Chunks is { } chunks && Alternatives.Count == 0
        ? this with { Where = chunks.Where, Values = chunks.Values, Alternatives = chunks.Alternatives, Chunks = null }
        : this;
}

/// <summary>A plan's longest <c>IN</c> split in chunks: the common conjunction without it, and one alternative per chunk.</summary>
/// <param name="Where">The conjunction without the split <c>IN</c>.</param>
/// <param name="Values">Its bound values.</param>
/// <param name="Alternatives">One <c>IN</c> per chunk.</param>
/// <param name="Keys">How many keys the split <c>IN</c> holds.</param>
internal sealed record CassandraCqlChunks(string Where, object?[] Values, IReadOnlyList<CassandraCqlAlternative> Alternatives, int Keys);

/// <summary>Builds CQL <c>WHERE</c> fragments and pushdown plans from a <see cref="QueryOptions{TEntity}" />.</summary>
internal static class CassandraCql
{
    /// <summary>
    ///     Splits the options' filters — and an optional extra predicate (a <c>GetFiltered</c> argument or an id
    ///     lookup) — into the pushdown plan: each top-level conjunct is rendered to CQL when the dialect can express
    ///     it, and becomes client-side residual work when the strict renderer refuses it. The caller's options are
    ///     never mutated.
    /// </summary>
    public static CassandraCqlPlan Plan<TEntity>(CassandraEntityConfiguration configuration,
        QueryOptions<TEntity>? options, Expression<Func<TEntity, bool>>? extraFilter = null,
        Expression<Func<TEntity, bool>>? globalFilter = null)
        where TEntity : class =>
        Plan(configuration, Filters(options, extraFilter, globalFilter).Select(PredicateNormalizer.NormalizeWithCasts));

    /// <summary>The pushdown plan of the filters as given (each already prepared: normalized, its relations resolved).</summary>
    public static CassandraCqlPlan Plan<TEntity>(CassandraEntityConfiguration configuration, IEnumerable<Expression<Func<TEntity, bool>>> filters)
        where TEntity : class
    {
        var clauses = new List<(string Cql, object?[] Values)>();
        var chunkable = new List<(int Clause, InFilter Filter)>();
        var residual = new List<LambdaExpression>();
        var alternatives = new List<CassandraCqlAlternative>();
        var requiresFiltering = false;
        var partitionScoped = false;
        var pushed = new List<(LambdaNode Lambda, ExpressionNode Conjunct, QueryFilter Filter, string Cql)>();

        foreach (var filter in filters)
        {
            // One node-model conversion per filter (a single partial-evaluation pass); splitting, interpretation
            // and the OR analysis all walk the nodes, and only a refused conjunct is rebuilt into an expression
            // for client-side residual evaluation.
            var lambda = FilterInterpreter.ToNode(filter);
            foreach (var conjunct in NodePredicates.Conjuncts(lambda.Body))
            {
                QueryFilter interpreted;
                try
                {
                    interpreted = FilterInterpreter.Interpret(conjunct);
                }
                catch (NotSupportedException)
                {
                    // The interpreter does not model this shape (an arbitrary predicate): whole conjunct residual.
                    residual.Add(FilterInterpreter.RebuildPredicate<TEntity>(lambda, conjunct));
                    continue;
                }

                if (interpreted is ConstantFilter { Value: false })
                {
                    // No row matches, whatever the other filters say: nothing to scan, to filter or to evaluate.
                    return new CassandraCqlPlan(CassandraCqlRenderer.Nothing(configuration), [], RequiresAllowFiltering: false, [], [],
                        PartitionScoped: true);
                }

                if (CassandraCqlRenderer.TryRender(configuration, interpreted, out var rendered))
                {
                    if (rendered.Cql.Length > 0)
                    {
                        pushed.Add((lambda, conjunct, interpreted, rendered.Cql));
                    }
                }
                else if (alternatives.Count == 0 && TryOrSplit(configuration, conjunct, alternatives))
                {
                    // An OR whose every branch is native and partition-pinned runs as parallel split queries
                    // ("one query per access path"), merged and de-duplicated client-side. One split per query.
                    partitionScoped = true;
                }
                else
                {
                    // CQL cannot express it (OR across columns, !=, NULL, …): the refusal becomes residual work.
                    residual.Add(FilterInterpreter.RebuildPredicate<TEntity>(lambda, conjunct));
                }
            }
        }

        var unreachable = UnreachableIns(configuration, pushed.Select(candidate => candidate.Cql).ToList());
        var reachable = new List<QueryFilter>();
        for (var index = 0; index < pushed.Count; index++)
        {
            if (unreachable.Contains(index))
            {
                residual.Add(FilterInterpreter.RebuildPredicate<TEntity>(pushed[index].Lambda, pushed[index].Conjunct));
                continue;
            }

            reachable.Add(pushed[index].Filter);
        }

        foreach (var interpreted in CassandraCqlRenderer.OncePerColumn(configuration, reachable))
        {
            if (interpreted is ConstantFilter { Value: false })
            {
                return new CassandraCqlPlan(CassandraCqlRenderer.Nothing(configuration), [], RequiresAllowFiltering: false, [], [],
                    PartitionScoped: true);
            }

            var (cql, values, filtering) = CassandraCqlRenderer.Render(configuration, interpreted);
            if (interpreted is InFilter inFilter && CassandraCqlRenderer.IsChunkable(configuration, inFilter))
            {
                chunkable.Add((clauses.Count, inFilter));
            }

            clauses.Add((cql, values));
            requiresFiltering |= filtering;
            partitionScoped |= CassandraCqlRenderer.PinsPartition(configuration, interpreted);
        }

        CassandraCqlChunks? chunks = null;
        if (alternatives.Count == 0 && chunkable.Count > 0)
        {
            var (index, filter) = chunkable.MaxBy(candidate => candidate.Filter.Values.Count);
            var common = clauses.Where((_, position) => position != index).ToList();
            chunks = new CassandraCqlChunks(string.Join(" AND ", common.Select(clause => clause.Cql)),
                common.SelectMany(clause => clause.Values).ToArray(),
                CassandraCqlRenderer.InChunks(configuration, filter).Select(chunk => new CassandraCqlAlternative(chunk.Cql, chunk.Values)).ToList(),
                filter.Values.Count);
        }

        return new CassandraCqlPlan(string.Join(" AND ", clauses.Select(clause => clause.Cql)),
            clauses.SelectMany(clause => clause.Values).ToArray(), requiresFiltering, residual, alternatives, partitionScoped)
        {
            Chunks = chunks,
        };
    }

    /// <summary>
    ///     The conjuncts whose <c>IN</c> restricts a clustering column some clustering column before it leaves unrestricted
    ///     (neither <c>=</c> nor <c>IN</c> in another pushed conjunct): CQL refuses such a statement ("PRIMARY KEY column …
    ///     cannot be restricted as preceding column … is not restricted"), with or without <c>ALLOW FILTERING</c>, so the
    ///     conjunct runs client-side, behind the same opt-in as any residual. A relation's resolved keys make this shape:
    ///     <c>keys.Contains(x.Id)</c> on a table clustered by another column before its key. Read off the clauses as
    ///     rendered, which is what CQL sees (an ordered comparison of an enum stored as labels renders as an <c>IN</c> too),
    ///     and repeated until nothing else leaves, since a conjunct sent client-side no longer restricts its column.
    /// </summary>
    private static HashSet<int> UnreachableIns(CassandraEntityConfiguration configuration, IReadOnlyList<string> clauses)
    {
        var unreachable = new HashSet<int>();
        if (configuration.ClusteringKeys.Count < 2)
        {
            return unreachable;
        }

        var columns = configuration.ClusteringKeys.Select(key => key.Column).ToList();
        bool changed;
        do
        {
            changed = false;
            var restricted = columns
                .Where(column => clauses.Where((_, index) => !unreachable.Contains(index))
                    .Any(clause => Restricts(clause, column, " = ?") || Restricts(clause, column, " IN (")))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < clauses.Count; index++)
            {
                if (unreachable.Contains(index))
                {
                    continue;
                }

                for (var position = 1; position < columns.Count; position++)
                {
                    if (Restricts(clauses[index], columns[position], " IN (") && columns.Take(position).Any(preceding => !restricted.Contains(preceding)))
                    {
                        unreachable.Add(index);
                        changed = true;
                        break;
                    }
                }
            }
        }
        while (changed);

        return unreachable;

        // "column IN (" / "column = ?" as a whole name: "id" is not the end of "runnerid".
        static bool Restricts(string clause, string column, string relation) =>
            System.Text.RegularExpressions.Regex.IsMatch(clause,
                $@"(?<![A-Za-z0-9_\""]){System.Text.RegularExpressions.Regex.Escape(column)}{System.Text.RegularExpressions.Regex.Escape(relation)}",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    /// <summary>
    ///     Attempts to split an OR conjunct into native branches: every disjunct must render (no
    ///     <c>ALLOW FILTERING</c>) and pin the partition — otherwise the split would multiply scans instead of
    ///     multiplying cheap point paths, and the conjunct stays residual.
    /// </summary>
    private static bool TryOrSplit(CassandraEntityConfiguration configuration,
        ExpressionNode conjunct, List<CassandraCqlAlternative> alternatives)
    {
        var branches = NodePredicates.Disjuncts(conjunct);
        if (branches.Count < 2)
        {
            return false;
        }

        var rendered = new List<CassandraCqlAlternative>(branches.Count);
        foreach (var branch in branches)
        {
            QueryFilter interpreted;
            try
            {
                interpreted = FilterInterpreter.Interpret(branch);
            }
            catch (NotSupportedException)
            {
                return false;
            }

            if (!CassandraCqlRenderer.TryRender(configuration, interpreted, out var cql)
                || cql.Cql.Length == 0
                || cql.RequiresAllowFiltering
                || !CassandraCqlRenderer.PinsPartition(configuration, interpreted))
            {
                return false;
            }

            rendered.Add(new CassandraCqlAlternative(cql.Cql, cql.Values));
        }

        alternatives.AddRange(rendered);
        return true;
    }

    /// <summary>
    ///     Renders the filters strictly — every clause must be expressible in CQL, or the renderer's
    ///     <see cref="NotSupportedException" /> propagates. Set-based writes use this: a <c>DELETE</c>/<c>UPDATE</c>
    ///     cannot half-apply a predicate, so nothing may fall to residual.
    /// </summary>
    public static (string Where, object?[] Values, bool RequiresFiltering) Where<TEntity>(
        CassandraEntityConfiguration configuration, QueryOptions<TEntity>? options,
        Expression<Func<TEntity, bool>>? extraFilter = null,
        Expression<Func<TEntity, bool>>? globalFilter = null)
        where TEntity : class
    {
        var clauses = new List<string>();
        var values = new List<object?>();
        var requiresFiltering = false;

        foreach (var filter in Filters(options, extraFilter, globalFilter))
        {
            var (cql, filterValues, allowFiltering) = CassandraCqlRenderer.Render(configuration, FilterInterpreter.Interpret(filter));
            if (cql.Length == 0)
            {
                continue;
            }

            clauses.Add(cql);
            values.AddRange(filterValues);
            requiresFiltering |= allowFiltering;
        }

        return (string.Join(" AND ", clauses), values.ToArray(), requiresFiltering);
    }

    public static bool AllowFilteringOptedIn<TEntity>(QueryOptions<TEntity>? options) where TEntity : class =>
        CassandraQueryOptionsExtensions.IsAllowFilteringOptedIn(options);

    public static bool ClientEvaluationOptedIn<TEntity>(QueryOptions<TEntity>? options) where TEntity : class =>
        CassandraQueryOptionsExtensions.IsClientEvaluationOptedIn(options);

    /// <summary>The filters a read applies: the global filter, the options' filter and specification, and the extra filter.</summary>
    public static IEnumerable<Expression<Func<TEntity, bool>>> Filters<TEntity>(
        QueryOptions<TEntity>? options, Expression<Func<TEntity, bool>>? extraFilter,
        Expression<Func<TEntity, bool>>? globalFilter) where TEntity : class
    {
        if (globalFilter is not null)
        {
            yield return globalFilter;
        }

        if (options?.Filter is not null)
        {
            yield return options.Filter;
        }

        if (options?.Specification is not null)
        {
            yield return options.Specification.SatisfiedBy();
        }

        if (extraFilter is not null)
        {
            yield return extraFilter;
        }
    }
}
