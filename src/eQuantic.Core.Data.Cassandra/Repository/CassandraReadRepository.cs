using System.Diagnostics;
using System.Linq.Expressions;
using eQuantic.Core.Data.Diagnostics;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using eQuantic.Linq.Expressions;
using eQuantic.Linq.Specification;
using eQuantic.Linq.Web;
using global::Cassandra;

namespace eQuantic.Core.Data.Cassandra.Repository;

/// <summary>
///     The native Apache Cassandra read repository. A <see cref="QueryOptions{TEntity}" /> filter is split by the
///     pushdown engine: every clause CQL can express runs on the cluster (equality/IN/ranges over the keys,
///     <c>token()</c> partition ranges, <c>CONTAINS</c>), and the clauses it cannot (<c>OR</c> across columns,
///     <c>!=</c>, <c>NULL</c>, arbitrary predicates) run client-side over the fetched rows — behind the explicit
///     <c>.AllowClientEvaluation()</c> opt-in, with <c>.AllowFiltering()</c> gating scans, exactly as
///     <see cref="Explain" /> reports. Statements are prepared once per session; aggregate <c>Sum</c>s and
///     projections push down when the selector allows. Sorting is limited to clustering keys, and paging fetches
///     the first <c>skip+take</c> rows then slices client-side (Cassandra has no OFFSET). Synchronous members
///     delegate to the asynchronous ones.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TKey">The key type.</typeparam>
public abstract class CassandraReadRepository<TEntity, TKey> :
    IQueryableReadRepository<TEntity, TKey>,
    IAsyncQueryableReadRepository<TEntity, TKey>,
    IExplainableRepository<TEntity>,
    IContinuationReadRepository<TEntity>,
    IStreamingReadRepository<TEntity>,
    IAggregateReadRepository<TEntity>,
    IGroupedReadRepository<TEntity>,
    IDistinctReadRepository<TEntity>
    where TEntity : class, IEntity<TKey>
{
    /// <summary>The unit of work backing this repository.</summary>
    protected readonly CassandraUnitOfWork UnitOfWork;

    /// <summary>The session.</summary>
    protected readonly ISession Session;

    private readonly CassandraEntityConfiguration _configuration;
    private readonly LambdaExpression _keySelector;

    /// <summary>Initializes the repository over a unit of work.</summary>
    /// <param name="unitOfWork">The queryable unit of work (a <see cref="CassandraUnitOfWork" />).</param>
    protected CassandraReadRepository(IQueryableUnitOfWork unitOfWork)
    {
        UnitOfWork = unitOfWork as CassandraUnitOfWork
                     ?? throw new ArgumentException($"The unit of work must be a {nameof(CassandraUnitOfWork)}.", nameof(unitOfWork));
        Session = UnitOfWork.GetSession();
        _configuration = UnitOfWork.Configuration<TEntity>();
        _keySelector = MemberPathExtensions.ToSelector<TEntity>(_configuration.MemberFor(_configuration.KeyColumn));
    }

    // ---------------------------------------------------------------- asynchronous reads

    /// <inheritdoc />
    public async Task<TEntity?> GetAsync(TKey id, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        (await ReadAsync(options, 1, cancellationToken, IdPredicate(id)).ConfigureAwait(false)).FirstOrDefault();

    /// <inheritdoc />
    public async Task<IEnumerable<TEntity>> GetAllAsync(QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await ReadAsync(options, null, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IEnumerable<TEntity>> GetFilteredAsync(Expression<Func<TEntity, bool>> filter, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await ReadAsync(options, null, cancellationToken, NotNull(filter)).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IEnumerable<TEntity>> AllMatchingAsync(ISpecification<TEntity> specification, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await ReadAsync(options, null, cancellationToken, NotNull(specification).SatisfiedBy()).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    ///     A relation count in the map (<c>x.Versions.Count(v =&gt; v.DeletedAt == null)</c>) runs as
    ///     <c>SELECT fk, COUNT(*) … GROUP BY fk</c> over the related table when its partition key is the foreign key and
    ///     the filter pushes down; otherwise the foreign keys are fetched and counted client-side, behind
    ///     <c>.AllowClientEvaluation()</c>. No related row is materialized whole.
    /// </remarks>
    public async Task<IEnumerable<TResult>> GetMappedAsync<TResult>(Expression<Func<TEntity, TResult>> map, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        var (offset, limit) = ReadShapes.Window(options, null);
        return await MappedAsync(NotNull(map), options, offset, limit, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<TEntity?> GetFirstAsync(QueryOptions<TEntity> options, CancellationToken cancellationToken = default) =>
        (await ReadAsync(options, 1, cancellationToken).ConfigureAwait(false)).FirstOrDefault();

    /// <inheritdoc />
    public async Task<TResult?> GetFirstMappedAsync<TResult>(Expression<Func<TEntity, TResult>> map, QueryOptions<TEntity> options, CancellationToken cancellationToken = default)
    {
        var (offset, limit) = ReadShapes.Window(options, 1);
        return (await MappedAsync(NotNull(map), options, offset, limit, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    /// <inheritdoc />
    public async Task<TEntity?> GetSingleAsync(QueryOptions<TEntity> options, CancellationToken cancellationToken = default) =>
        (await ReadAsync(options, 2, cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    /// <inheritdoc />
    public async Task<PagedResult<TEntity>> GetPagedAsync(PageRequest page, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        ReadShapes.RefuseRowWindow(options, "GetPagedAsync");
        var total = await CountAsync(options, cancellationToken).ConfigureAwait(false);
        var items = await SelectAsync(options, page.Take, cancellationToken, null, null, page.Skip).ConfigureAwait(false);
        if (options is { IncludePaths.Count: > 0 })
        {
            await CassandraInclude.ApplyAsync(UnitOfWork, items, options, cancellationToken).ConfigureAwait(false);
        }

        return new PagedResult<TEntity>(items, total, page.PageIndex, page.PageSize);
    }

    /// <inheritdoc />
    public async Task<PagedResult<TResult>> GetPagedAsync<TResult>(PageRequest page, Expression<Func<TEntity, TResult>> map, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        ReadShapes.RefuseRowWindow(options, "GetPagedAsync");
        var total = await CountAsync(options, cancellationToken).ConfigureAwait(false);
        var items = await MappedAsync(NotNull(map), options, page.Skip, page.Take, cancellationToken).ConfigureAwait(false);
        return new PagedResult<TResult>(items, total, page.PageIndex, page.PageSize);
    }

    /// <inheritdoc />
    public async Task<long> CountAsync(QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        ReadShapes.RefuseRowWindow(options, "CountAsync");
        var plan = await GatedPlanAsync(options, null, cancellationToken).ConfigureAwait(false);

        if (plan.IsOneStatement)
        {
            // An IN longer than one statement binds counts in chunks of distinct keys, each row in one of them.
            var rows = await AggregateRowsAsync(plan, "COUNT(*)", options).ConfigureAwait(false);
            return rows.Sum(row => row.GetValue<long>(0));
        }

        // Residual/split: fetch only the needed columns, de-duplicate and filter client-side, and count.
        return (await SelectAsync(options, null, cancellationToken, null, []).ConfigureAwait(false)).Count;
    }

    /// <inheritdoc />
    public async Task<bool> AnyAsync(QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        ReadShapes.RefuseRowWindow(options, "AnyAsync");
        return (await SelectAsync(options, 1, cancellationToken).ConfigureAwait(false)).Count > 0;
    }

    /// <inheritdoc />
    public async Task<bool> AllAsync(Expression<Func<TEntity, bool>> predicate, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        ReadShapes.RefuseRowWindow(options, "AllAsync");
        var test = await CassandraPredicates.ResolveAsync(NotNull(predicate), UnitOfWork, options, cancellationToken).ConfigureAwait(false);
        var lowered = Lowered(options, null);
        if (lowered is { HasClientSteps: true } or { Take: not null })
        {
            RequireClientEvaluation(options, $"the test '{test.Body}' over the rows the customization keeps");
            return (await SelectAsync(options, null, cancellationToken).ConfigureAwait(false)).All(PredicateNormalizer.CompileResidual<TEntity>(test));
        }

        var scope = lowered?.Options ?? options;
        if (Opposites(test, scope) is { } opposites)
        {
            foreach (var beyond in opposites)
            {
                if ((await SelectAsync(scope, 1, cancellationToken, beyond, []).ConfigureAwait(false)).Count > 0)
                {
                    return false;
                }
            }

            return true;
        }

        // The rows stop coming at the first one the predicate does not accept, and carry only the columns it reads.
        var failing = Expression.Lambda<Func<TEntity, bool>>(Expression.Not(test.Body), test.Parameters);
        var plan = (await GatedPlanAsync(scope, null, cancellationToken, failing).ConfigureAwait(false)).Chunked();
        return (await SelectCoreAsync(plan, Compile(plan.Residual), SelectedColumns([], plan), scope, 1, true).ConfigureAwait(false)).Count == 0;
    }

    /// <summary>
    ///     What the rows a test does not accept match, one filter per condition the test joins, when CQL can say each exactly;
    ///     otherwise null. CQL has no <c>NOT</c>, and a comparison skips a row whose column is unset where C# does not accept
    ///     that row, so only a bound on a clustering key has an opposite: every row has one. A key the read already restricts
    ///     takes no second bound.
    /// </summary>
    private List<Expression<Func<TEntity, bool>>>? Opposites(Expression<Func<TEntity, bool>> test, QueryOptions<TEntity>? scope)
    {
        var global = GlobalFilter(scope);
        var restricted = CassandraCql.Filters(scope, null, global).Select(filter => EntityReads.Members(filter)).ToList();
        var opposites = new List<Expression<Func<TEntity, bool>>>();
        var pending = new Stack<Expression>([test.Body]);
        while (pending.TryPop(out var condition))
        {
            if (condition is BinaryExpression { NodeType: ExpressionType.AndAlso } both)
            {
                pending.Push(both.Right);
                pending.Push(both.Left);
                continue;
            }

            if (Opposed(condition) is not { } opposed)
            {
                return null;
            }

            var opposite = Expression.Lambda<Func<TEntity, bool>>(opposed, test.Parameters);
            var plan = CassandraCql.Plan(_configuration, CassandraCql.Filters(scope, opposite, global)
                .Select(filter => CassandraPredicates.Unresolved(filter, UnitOfWork)));
            if (plan.Residual.Count > 0
                || (plan.RequiresAllowFiltering && !CassandraCql.AllowFilteringOptedIn(scope) && CassandraCql.ClientEvaluationOptedIn(scope)))
            {
                return null;
            }

            opposites.Add(opposite);
        }

        return opposites;

        Expression? Opposed(Expression expression)
        {
            ExpressionType? opposite = expression.NodeType switch
            {
                ExpressionType.LessThan => ExpressionType.GreaterThanOrEqual,
                ExpressionType.LessThanOrEqual => ExpressionType.GreaterThan,
                ExpressionType.GreaterThan => ExpressionType.LessThanOrEqual,
                ExpressionType.GreaterThanOrEqual => ExpressionType.LessThan,
                _ => null,
            };
            return opposite is { } type && expression is BinaryExpression bound
                                        && (IsBound(bound.Left, bound.Right) || IsBound(bound.Right, bound.Left))
                ? Expression.MakeBinary(type, bound.Left, bound.Right)
                : null;
        }

        bool IsBound(Expression key, Expression value) =>
            key is MemberExpression { Expression: ParameterExpression } member
            && _configuration.ClusteringKeys.Any(clustering => _configuration.MemberFor(clustering.Column) == member.Member.Name)
            && restricted.All(members => members is not null && !members.Contains(member.Member.Name))
            && !value.ReadsParameter()
            && value.GetValue() switch
            {
                int or long or short or byte or DateOnly => true,
                // A timestamp holds milliseconds: a finer bound would be cut to them, and let the row between through.
                DateTime at => at.Ticks % TimeSpan.TicksPerMillisecond == 0,
                DateTimeOffset at => at.Ticks % TimeSpan.TicksPerMillisecond == 0,
                _ => false,
            };
    }

    /// <inheritdoc />
    public Task<int> SumAsync(Expression<Func<TEntity, int>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        SumCoreAsync(selector, options, cancellationToken, rows => rows.Sum(selector.Compile()));

    /// <inheritdoc />
    public Task<int?> SumAsync(Expression<Func<TEntity, int?>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        SumCoreAsync(selector, options, cancellationToken, rows => rows.Sum(selector.Compile()));

    /// <inheritdoc />
    public Task<long> SumAsync(Expression<Func<TEntity, long>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        SumCoreAsync(selector, options, cancellationToken, rows => rows.Sum(selector.Compile()));

    /// <inheritdoc />
    public Task<long?> SumAsync(Expression<Func<TEntity, long?>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        SumCoreAsync(selector, options, cancellationToken, rows => rows.Sum(selector.Compile()));

    /// <inheritdoc />
    public Task<double> SumAsync(Expression<Func<TEntity, double>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        SumCoreAsync(selector, options, cancellationToken, rows => rows.Sum(selector.Compile()));

    /// <inheritdoc />
    public Task<double?> SumAsync(Expression<Func<TEntity, double?>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        SumCoreAsync(selector, options, cancellationToken, rows => rows.Sum(selector.Compile()));

    /// <inheritdoc />
    public Task<float> SumAsync(Expression<Func<TEntity, float>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        SumCoreAsync(selector, options, cancellationToken, rows => rows.Sum(selector.Compile()));

    /// <inheritdoc />
    public Task<float?> SumAsync(Expression<Func<TEntity, float?>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        SumCoreAsync(selector, options, cancellationToken, rows => rows.Sum(selector.Compile()));

    /// <inheritdoc />
    public Task<decimal> SumAsync(Expression<Func<TEntity, decimal>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        SumCoreAsync(selector, options, cancellationToken, rows => rows.Sum(selector.Compile()));

    /// <inheritdoc />
    public Task<decimal?> SumAsync(Expression<Func<TEntity, decimal?>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        SumCoreAsync(selector, options, cancellationToken, rows => rows.Sum(selector.Compile()));

    // ---------------------------------------------------------------- min / max / average

    /// <inheritdoc />
    public async Task<TResult?> MinAsync<TResult>(Expression<Func<TEntity, TResult>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await CqlAggregateAsync(selector, options, cancellationToken,
            column => $"MIN({column})", row => Extreme<TResult>(row, selector),
            rows => Ranked(rows, selector).DefaultIfEmpty().Min(),
            values => values.Min()).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<TResult?> MaxAsync<TResult>(Expression<Func<TEntity, TResult>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await CqlAggregateAsync(selector, options, cancellationToken,
            column => $"MAX({column})", row => Extreme<TResult>(row, selector),
            rows => Ranked(rows, selector).DefaultIfEmpty().Max(),
            values => values.Max()).ConfigureAwait(false);

    /// <summary>A minimum's or a maximum's answer: the column's own value, cast as the selector casts it (<c>(long)x.Units</c>).</summary>
    private static TResult? Extreme<TResult>(Row row, LambdaExpression selector)
    {
        var read = selector.Body;
        while (read is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion)
        {
            read = conversion.Operand;
        }

        var (from, to) = (Nullable.GetUnderlyingType(read.Type) ?? read.Type, Nullable.GetUnderlyingType(typeof(TResult)) ?? typeof(TResult));
        return from != to && ValueInterpreter.IsNumber(from) && ValueInterpreter.IsNumber(to)
            ? (TResult?)ChangeValue(row.GetValue<object>(0), typeof(TResult))
            : row.GetValue<TResult?>(0);
    }

    /// <summary>
    ///     The values a minimum or a maximum read in memory compares: every row's, except the member marked
    ///     <c>[UnknownLabel]</c>, which stands for a label this version does not declare and has no value to compare, as an
    ///     aggregate of the labels' ranks leaves it out on the other engines.
    /// </summary>
    /// <remarks>
    ///     The row is judged by the member the selector reads, its conversions stripped: <c>x =&gt; (int)x.Priority</c> hands
    ///     over a number, which no longer says it was the marked member.
    /// </remarks>
    private static IEnumerable<TResult> Ranked<TResult>(List<TEntity> rows, Expression<Func<TEntity, TResult>> selector)
    {
        var read = selector.Body;
        while (read is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion)
        {
            read = conversion.Operand;
        }

        var member = Expression.Lambda<Func<TEntity, object?>>(Expression.Convert(read, typeof(object)), selector.Parameters).Compile();
        var project = selector.Compile();
        return rows.Where(row => member(row) is not Enum value || !Modeling.EnumLabels.IsUnknown(value)).Select(project);
    }

    /// <inheritdoc />
    public async Task<double> AverageAsync<TValue>(Expression<Func<TEntity, TValue>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await CqlAggregateAsync(selector, options, cancellationToken,
            column => $"AVG(CAST({column} AS double))", row => row.GetValue<double>(0),
            rows => rows.Count == 0 ? 0d : rows.Average(row => Convert.ToDouble(selector.Compile()(row))),
            combine: null).ConfigureAwait(false);

    // combine: joins the answers of the chunks a long IN runs in (the non-null ones); null for an aggregate whose chunks
    // cannot be joined (an average), which refuses such an IN with guidance.
    private async Task<TResult> CqlAggregateAsync<TSelected, TResult>(Expression<Func<TEntity, TSelected>> selector,
        QueryOptions<TEntity>? options, CancellationToken cancellationToken,
        Func<string, string> aggregate, Func<Row, TResult> read, Func<List<TEntity>, TResult> clientFallback,
        Func<IEnumerable<TResult>, TResult>? combine)
    {
        ReadShapes.RefuseRowWindow(options, "an aggregate");
        var column = SumColumn(selector);
        if (LabelEnumOfColumn(column) is { } labels)
        {
            // A minimum or a maximum of the labels would compare their text: the members are read (that column alone,
            // under the read's gates) and compared by value, as C# does. An average has no meaning over labels.
            if (combine is null)
            {
                throw EnumOrder.ArithmeticRefusal(labels, "AverageAsync");
            }

            return clientFallback(await SelectAsync(options, null, cancellationToken, null, [_configuration.MemberFor(column!)])
                .ConfigureAwait(false));
        }

        if (column is not null)
        {
            var plan = await GatedPlanAsync(options, null, cancellationToken).ConfigureAwait(false);
            if (plan.IsOneStatement)
            {
                if (combine is null)
                {
                    RefuseLongIn(plan, "AverageAsync", "an average of chunks is not the chunks' average; sum and count them instead");
                }

                var rows = (await AggregateRowsAsync(plan, aggregate(column), options).ConfigureAwait(false))
                    .Where(row => !row.IsNull(0)).ToList();
                return rows.Count == 0 ? default! : rows.Count == 1 ? read(rows[0]) : combine!(rows.Select(read));
            }
        }
        else
        {
            StoreRules.RefuseUnloaded(selector, CassandraPredicates.Navigations(UnitOfWork), _ => false);
            RequireClientEvaluation(options, $"the computation '{selector.Body}'");
            ReportClientEvaluation(selector.Body.ToString());
        }

        return clientFallback(await SelectAsync(options, null, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    ///     The rows of an aggregate's statement: one, or, when the plan's <c>IN</c> binds more values than one statement can
    ///     (<see cref="CassandraStatements.MaxValues" />), one per chunk of its distinct keys, a few at a time. Each row the
    ///     filter matches is in one chunk, so a count, a sum, a minimum and a maximum combine across the chunks' rows.
    /// </summary>
    private async Task<IReadOnlyList<Row>> AggregateRowsAsync(CassandraCqlPlan plan, string select, QueryOptions<TEntity>? options)
    {
        var consistency = CassandraQueryOptionsExtensions.ConsistencyOf(options);
        string Cql(string where) => $"SELECT {select} FROM {_configuration.TableName}"
                                    + (where.Length > 0 ? $" WHERE {where}" : string.Empty)
                                    + (plan.RequiresAllowFiltering ? " ALLOW FILTERING" : string.Empty);

        if (plan.Values.Length <= CassandraStatements.MaxValues || plan.Chunks is not { } chunks)
        {
            return [(await CassandraStatements.ExecuteAsync(Session, Cql(plan.Where), plan.Values, consistency,
                UnitOfWork.CommandLogger, UnitOfWork.SensitiveLogging).ConfigureAwait(false)).First()];
        }

        using var slots = new SemaphoreSlim(SplitQueries);
        var executions = chunks.Alternatives.Select(async chunk =>
        {
            await slots.WaitAsync().ConfigureAwait(false);
            try
            {
                var where = chunks.Where.Length > 0 ? $"{chunks.Where} AND {chunk.Where}" : chunk.Where;
                return (await CassandraStatements.ExecuteAsync(Session, Cql(where), [.. chunks.Values, .. chunk.Values], consistency,
                    UnitOfWork.CommandLogger, UnitOfWork.SensitiveLogging).ConfigureAwait(false)).First();
            }
            finally
            {
                slots.Release();
            }
        }).ToList();
        return await Task.WhenAll(executions).ConfigureAwait(false);
    }

    /// <summary>
    ///     Refuses a read that has one answer per statement (a group, a page, an average) over an <c>IN</c> longer than one
    ///     statement binds, with what to do instead.
    /// </summary>
    private static void RefuseLongIn(CassandraCqlPlan plan, string read, string reason)
    {
        if (plan.Values.Length > CassandraStatements.MaxValues)
        {
            throw new NotSupportedException(
                $"A Cassandra statement binds at most {CassandraStatements.MaxValues.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} " +
                $"values, and {read} would bind {plan.Values.Length.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} in one " +
                $"statement; it cannot run in chunks ({reason}). Narrow the IN list, call " +
                $"{read} for each part of it, or read the rows (a read of rows runs a long IN in chunks) and compute it from them.");
        }
    }

    // ---------------------------------------------------------------- grouped reads

    /// <inheritdoc />
    /// <remarks>
    ///     Renders to a native CQL <c>GROUP BY</c> — restricted, as Cassandra requires, to the primary key: the
    ///     key must be the full partition key, optionally followed by clustering columns in order. The filter
    ///     pushes into the <c>WHERE</c> under the usual gates, and a residual filter degrades — behind the same
    ///     opt-ins as any read — to fetching the matching rows and grouping them with the selectors themselves.
    ///     CQL has no <c>HAVING</c>: the predicate's aggregates are computed <b>on the cluster</b> as extra
    ///     select columns and the groups are filtered as they stream back — no extra rows travel either way.
    /// </remarks>
    public async Task<IReadOnlyList<TResult>> GroupByAsync<TGroup, TResult>(
        Expression<Func<TEntity, TGroup>> keySelector,
        Expression<Func<IGrouping<TGroup, TEntity>, TResult>> resultSelector,
        Expression<Func<IGrouping<TGroup, TEntity>, bool>>? having = null,
        QueryOptions<TEntity>? options = null,
        CancellationToken cancellationToken = default)
    {
        if (options is { Sortings.Count: > 0 })
        {
            throw new NotSupportedException("Sorting does not apply to a grouped read; order the grouped result client-side.");
        }

        if (options is { IncludePaths.Count: > 0 })
        {
            throw new NotSupportedException("Include does not apply to a grouped projection; drop the includes.");
        }

        ReadShapes.RefuseRowWindow(options, "GroupByAsync");

        // Interpret first so the contract is uniform across providers: the same shapes, the same rejections.
        var group = GroupInterpreter.Interpret(NotNull(keySelector), NotNull(resultSelector));
        var predicate = having is null ? null : GroupInterpreter.InterpretHaving(having, group.Key);
        var plan = await GatedPlanAsync(options, null, cancellationToken).ConfigureAwait(false);

        if (plan.Alternatives.Count > 0)
        {
            throw new NotSupportedException(
                "An OR-split query cannot group on the cluster (per-branch groups would need re-aggregation); " +
                "restructure the filter, or group client-side over separate reads.");
        }

        if (plan.Residual.Count > 0 || plan.EndsInMemory)
        {
            var fetched = await SelectAsync(options, null, cancellationToken).ConfigureAwait(false);
            var grouped = fetched.GroupBy(keySelector.Compile());
            if (having is not null)
            {
                // Compiled as a residual filter is: the member marked [UnknownLabel] has no rank and no label to compare with.
                grouped = grouped.Where(PredicateNormalizer.CompileResidual<IGrouping<TGroup, TEntity>>(having));
            }

            return grouped.Select(resultSelector.Compile()).ToList();
        }

        RefuseLongIn(plan, "GroupByAsync", "a group's aggregates come from one statement");
        EnumOrder.RefuseLabelAggregates(group, predicate, member => LabelEnumOfColumn(
            _configuration.Columns.FirstOrDefault(column => CassandraEntityConfiguration.Same(column.Member, member))?.Name));
        if (predicate is not null)
        {
            RefuseUnknownLabels(predicate, member => LabelEnumOfColumn(
                _configuration.Columns.FirstOrDefault(column => CassandraEntityConfiguration.Same(column.Member, member))?.Name));
        }
        var keys = group.Key.Select(member => ColumnNamed(member.Path, "group by")).ToList();
        ValidateGroupKeys(keys);

        // The aggregate cells: the projected ones first, then any the HAVING needs that are not already projected.
        var cells = group.Bindings.OfType<GroupAggregateBinding>()
            .Select(binding => (binding.Aggregate, binding.Member))
            .ToList();
        if (predicate is not null)
        {
            foreach (var comparison in Comparisons(predicate))
            {
                if (comparison.Aggregate is { } aggregate && CellIndex(cells, aggregate, comparison.Member) < 0)
                {
                    cells.Add((aggregate, comparison.Member));
                }
            }
        }

        // CQL averages no value to zero, where C# answers null: the values counted beside the average tell the two apart.
        foreach (var (_, averaged) in cells.Where(cell => cell.Aggregate == GroupAggregate.Average && CanBeNull(cell.Member!)).ToList())
        {
            if (CellIndex(cells, GroupAggregate.Count, averaged) < 0)
            {
                cells.Add((GroupAggregate.Count, averaged));
            }
        }

        var select = keys.Concat(cells.Select(cell => AggregateCql(cell.Item1, cell.Item2))).ToList();
        var cql = $"SELECT {string.Join(", ", select)} FROM {_configuration.TableName}"
                  + (plan.Where.Length > 0 ? $" WHERE {plan.Where}" : string.Empty)
                  + $" GROUP BY {string.Join(", ", keys)}"
                  + (plan.RequiresAllowFiltering ? " ALLOW FILTERING" : string.Empty);

        using var activity = DataActivitySource.Instance.StartActivity("cassandra.group_by", ActivityKind.Client);
        if (activity is not null)
        {
            activity.SetTag("db.system", "cassandra");
            activity.SetTag("equantic.partition_scoped", plan.PartitionScoped);
            activity.SetTag("equantic.allow_filtering", plan.RequiresAllowFiltering);
        }

        var rows = await CassandraStatements.ExecuteAsync(Session, cql, plan.Values,
            CassandraQueryOptionsExtensions.ConsistencyOf(options), UnitOfWork.CommandLogger, UnitOfWork.SensitiveLogging).ConfigureAwait(false);

        var constructor = group.ConstructorProjection ? typeof(TResult).GetConstructors().Single() : null;
        var properties = group.ConstructorProjection
            ? null
            : group.Bindings.Select(binding => typeof(TResult).GetProperty(binding.Target)
                                               ?? throw new NotSupportedException(
                                                   $"'{typeof(TResult).Name}' has no member '{binding.Target}'.")).ToArray();
        var targets = constructor?.GetParameters().Select(parameter => parameter.ParameterType).ToArray()
                      ?? properties!.Select(property => property.PropertyType).ToArray();
        var keyConstructor = group.Key is [{ Name: not null }, ..] ? typeof(TGroup).GetConstructors().Single() : null;

        var results = new List<TResult>();
        foreach (var row in rows)
        {
            var keyValues = new object?[keys.Count];
            for (var ordinal = 0; ordinal < keyValues.Length; ordinal++)
            {
                keyValues[ordinal] = row.IsNull(ordinal) ? null : row.GetValue<object>(ordinal);
            }

            var cellValues = new object?[cells.Count];
            for (var ordinal = 0; ordinal < cellValues.Length; ordinal++)
            {
                cellValues[ordinal] = row.IsNull(keys.Count + ordinal) ? null : row.GetValue<object>(keys.Count + ordinal);
            }

            for (var ordinal = 0; ordinal < cellValues.Length; ordinal++)
            {
                if (cells[ordinal].Aggregate == GroupAggregate.Average
                    && CellIndex(cells, GroupAggregate.Count, cells[ordinal].Member) is >= 0 and var counted && cellValues[counted] is 0L)
                {
                    cellValues[ordinal] = null;
                }
            }

            if (predicate is not null && !EvaluateHaving(predicate, group, cells, keyValues, cellValues, member => LabelEnumOfColumn(
                    _configuration.Columns.FirstOrDefault(column => CassandraEntityConfiguration.Same(column.Member, member))?.Name)))
            {
                continue;
            }

            var values = new object?[group.Bindings.Count];
            for (var index = 0; index < values.Length; index++)
            {
                values[index] = group.Bindings[index] switch
                {
                    GroupKeyBinding { KeyName: null } when keyConstructor is null =>
                        ChangeValue(keyValues[0], typeof(TGroup)),
                    GroupKeyBinding { KeyName: null } => keyConstructor.Invoke(keyConstructor.GetParameters()
                        .Select((parameter, position) => ChangeValue(keyValues[position], parameter.ParameterType))
                        .ToArray()),
                    GroupKeyBinding named => ChangeValue(
                        keyValues[KeyOrdinal(group, named.KeyName!)], targets[index]),
                    GroupAggregateBinding aggregate => ChangeValue(
                        aggregate.Projected(cellValues[CellIndex(cells, aggregate.Aggregate, aggregate.Member)]), targets[index]),
                    var unknown => throw new NotSupportedException($"Unknown group binding '{unknown.GetType().Name}'."),
                };
            }

            if (constructor is not null)
            {
                results.Add((TResult)constructor.Invoke(values));
            }
            else
            {
                var result = Activator.CreateInstance<TResult>()!;
                for (var index = 0; index < values.Length; index++)
                {
                    properties![index].SetValue(result, values[index]);
                }

                results.Add(result);
            }
        }

        return results;
    }

    private string ColumnNamed(string path, string purpose) =>
        _configuration.Columns.FirstOrDefault(column => CassandraEntityConfiguration.Same(column.Member, path))?.Name
        ?? throw new NotSupportedException($"'{typeof(TEntity).Name}' has no mapped column '{path}' to {purpose}.");

    /// <summary>CQL groups by the primary key only: the full partition key, then clustering columns in order.</summary>
    private void ValidateGroupKeys(IReadOnlyList<string> keys)
    {
        var primary = _configuration.PartitionKeys
            .Concat(_configuration.ClusteringKeys.Select(key => key.Column))
            .ToList();
        var valid = keys.Count >= _configuration.PartitionKeys.Count
                    && keys.Count <= primary.Count
                    && keys.Select((key, index) => CassandraEntityConfiguration.Same(key, primary[index])).All(match => match);
        if (!valid)
        {
            throw new NotSupportedException(
                $"Cassandra groups by the primary key only: the key must be the full partition key ({string.Join(", ", _configuration.PartitionKeys)})" +
                (_configuration.ClusteringKeys.Count > 0
                    ? $", optionally followed by clustering columns in order ({string.Join(", ", _configuration.ClusteringKeys.Select(key => key.Column))})."
                    : "."));
        }
    }

    private string AggregateCql(GroupAggregate aggregate, string? member) => aggregate switch
    {
        GroupAggregate.Count when member is null => "COUNT(*)",
        GroupAggregate.Count => $"COUNT({ColumnNamed(member, "aggregate")})",
        GroupAggregate.Sum => $"SUM({ColumnNamed(member!, "aggregate")})",
        GroupAggregate.Min => $"MIN({ColumnNamed(member!, "aggregate")})",
        GroupAggregate.Max => $"MAX({ColumnNamed(member!, "aggregate")})",
        _ => $"AVG(CAST({ColumnNamed(member!, "aggregate")} AS double))",
    };

    /// <summary>Whether a member can hold null. A column that no member declares may.</summary>
    private bool CanBeNull(string member) =>
        _configuration.Columns.FirstOrDefault(column => CassandraEntityConfiguration.Same(column.Member, member)) is not { ClrType: { IsValueType: true } type }
        || Nullable.GetUnderlyingType(type) is not null;

    private static int CellIndex(List<(GroupAggregate Aggregate, string? Member)> cells, GroupAggregate aggregate, string? member)
    {
        for (var index = 0; index < cells.Count; index++)
        {
            if (cells[index].Aggregate == aggregate
                && (cells[index].Member is null
                    ? member is null
                    : member is not null && CassandraEntityConfiguration.Same(cells[index].Member!, member)))
            {
                return index;
            }
        }

        return -1;
    }

    private static int KeyOrdinal(GroupQuery group, string keyName)
    {
        for (var index = 0; index < group.Key.Count; index++)
        {
            if (string.Equals(group.Key[index].Name, keyName, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        throw new NotSupportedException($"The key has no member '{keyName}'.");
    }

    /// <summary>Evaluates the interpreted HAVING against one grouped row's key and aggregate cells.</summary>
    private static bool EvaluateHaving(GroupPredicate predicate, GroupQuery group,
        List<(GroupAggregate Aggregate, string? Member)> cells, object?[] keyValues, object?[] cellValues,
        Func<string, Type?> labelEnumOf) => predicate switch
    {
        GroupLogical { Operator: LogicalOperator.And } logical =>
            logical.Operands.All(operand => EvaluateHaving(operand, group, cells, keyValues, cellValues, labelEnumOf)),
        GroupLogical logical =>
            logical.Operands.Any(operand => EvaluateHaving(operand, group, cells, keyValues, cellValues, labelEnumOf)),
        GroupComparison comparison => CompareHaving(comparison, comparison.Aggregate is { } aggregate
            ? cellValues[CellIndex(cells, aggregate, comparison.Member)]
            : keyValues[KeyPathOrdinal(group, comparison.Member!)], comparison.Aggregate is null ? labelEnumOf(comparison.Member!) : null),
        _ => throw new NotSupportedException($"Unknown group predicate '{predicate.GetType().Name}'."),
    };

    private static int KeyPathOrdinal(GroupQuery group, string path)
    {
        for (var index = 0; index < group.Key.Count; index++)
        {
            if (CassandraEntityConfiguration.Same(group.Key[index].Path, path))
            {
                return index;
            }
        }

        throw new NotSupportedException($"The key has no member '{path}'.");
    }

    /// <param name="comparison">The comparison.</param>
    /// <param name="value">The group's value: a key's, or an aggregate's.</param>
    /// <param name="labelEnum">
    ///     The enum a key holds the labels of: the key's label then compares by its member's value, as C# compares the enum,
    ///     never by its text.
    /// </param>
    private static bool CompareHaving(GroupComparison comparison, object? value, Type? labelEnum)
    {
        if (labelEnum is not null && value is string label && comparison.Value is not null)
        {
            var keyMember = (Enum)Modeling.EnumLabels.Parse(labelEnum, label);
            if (Modeling.EnumLabels.IsUnknown(keyMember))
            {
                // A label this version does not declare is none of its members and has no rank among them.
                return comparison.Operator == ComparisonOperator.NotEqual;
            }

            value = Convert.ToDecimal(Convert.ChangeType(keyMember, Enum.GetUnderlyingType(labelEnum),
                System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);
            comparison = new GroupComparison(null, comparison.Member, comparison.Operator, Convert.ToDecimal(
                comparison.Value is Enum member ? Convert.ChangeType(member, Enum.GetUnderlyingType(labelEnum), System.Globalization.CultureInfo.InvariantCulture) : comparison.Value,
                System.Globalization.CultureInfo.InvariantCulture));
        }

        if (comparison.Value is null)
        {
            return comparison.Operator switch
            {
                ComparisonOperator.Equal => value is null,
                ComparisonOperator.NotEqual => value is not null,
                _ => throw new NotSupportedException("Only == null and != null compare a group value against null."),
            };
        }

        if (value is null)
        {
            return comparison.HoldsForNull;
        }

        var aligned = (IComparable)ChangeValue(value, comparison.Value.GetType())!;
        var result = aligned.CompareTo(comparison.Value);
        return comparison.Operator switch
        {
            ComparisonOperator.Equal => result == 0,
            ComparisonOperator.NotEqual => result != 0,
            ComparisonOperator.GreaterThan => result > 0,
            ComparisonOperator.GreaterThanOrEqual => result >= 0,
            ComparisonOperator.LessThan => result < 0,
            _ => result <= 0,
        };
    }

    /// <summary>
    ///     Refuses, before the statement runs, a <c>HAVING</c> that compares a key with the member marked
    ///     <c>[UnknownLabel]</c>: it has no label to compare with, whatever groups the read finds, none included, as a filter
    ///     refuses it. C# compiles the comparison of an enum into one of numbers, so the value may be the member's number.
    /// </summary>
    /// <param name="predicate">The interpreted <c>HAVING</c>.</param>
    /// <param name="labelEnumOf">The enum a key member holds the labels of, or <c>null</c>.</param>
    private static void RefuseUnknownLabels(GroupPredicate predicate, Func<string, Type?> labelEnumOf)
    {
        foreach (var comparison in Comparisons(predicate))
        {
            if (comparison is { Aggregate: null, Member: { } member, Value: { } value } && labelEnumOf(member) is { } labels
                && Modeling.EnumLabels.Unknown(labels) is { } unknown
                && unknown.Equals(value as Enum ?? (Enum)Enum.ToObject(labels, value)))
            {
                Modeling.EnumLabels.Label(unknown);
            }
        }
    }

    private static IEnumerable<GroupComparison> Comparisons(GroupPredicate predicate) => predicate switch
    {
        GroupComparison comparison => [comparison],
        GroupLogical logical => logical.Operands.SelectMany(Comparisons),
        _ => [],
    };

    private static object? ChangeValue(object? value, Type target)
    {
        if (value is null)
        {
            return null;
        }

        var type = Nullable.GetUnderlyingType(target) ?? target;
        if (type.IsInstanceOfType(value))
        {
            return value;
        }

        // The driver hands timestamps back as DateTimeOffset; entity members are usually DateTime.
        if (value is DateTimeOffset offset && type == typeof(DateTime))
        {
            return offset.UtcDateTime;
        }

        // An enum stored as its labels, or a JSON member, comes back as its text.
        if (value is string && (type.IsEnum || Modeling.JsonMembers.Is(type)))
        {
            return CassandraValues.FromStored(type, value);
        }

        return type.IsEnum ? Enum.ToObject(type, value) : Convert.ChangeType(value, type);
    }

    // ---------------------------------------------------------------- continuation paging

    /// <inheritdoc />
    public async Task<ContinuedResult<TEntity>> GetPageAsync(int pageSize, string? continuationToken = null,
        QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        if (pageSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "The page size must be at least 1.");
        }

        ReadShapes.RefuseRowWindow(options, "GetPageAsync");

        // The lowered options carry the customization's filter and order; what the read loads beside its rows stays the call's.
        var asked = options;
        if (Lowered(options, null) is { } lowered)
        {
            if (lowered.HasClientSteps || lowered.Take is not null)
            {
                throw new NotSupportedException(
                    "Token paging hands out the cluster's own pages; a customization with a Take, or with a step that runs client-side, " +
                    "is not supported. Use GetPagedAsync.");
            }

            options = lowered.Options;
        }

        var plan = await GatedPlanAsync(options, null, cancellationToken).ConfigureAwait(false);
        RefuseLongIn(plan, "GetPageAsync", "a page's paging state belongs to one statement");
        if (plan.Alternatives.Count > 0)
        {
            throw new NotSupportedException(
                "Token paging cannot span an OR-split query (there is one paging state per statement); page each branch separately or restructure the filter.");
        }

        if (NonClusteringSort(options) is { } why)
        {
            throw new NotSupportedException(
                $"{why}, and token paging cannot sort client-side " +
                "(each page is the cluster's). Page in the clustering order, or read the rows and sort them.");
        }

        var residuals = Compile(plan.Residual);

        // The driver walks its native paging: one page per call, resumed by the (opaque) paging state.
        var bound = await CassandraStatements.BindAsync(Session,
            SelectCql(null, plan.Where, plan.RequiresAllowFiltering, options, pushLimit: false), plan.Values).ConfigureAwait(false);
        if (CassandraQueryOptionsExtensions.ConsistencyOf(options) is { } consistency)
        {
            bound.SetConsistencyLevel(consistency);
        }

        bound.SetPageSize(pageSize);
        bound.SetAutoPage(false);
        if (continuationToken is not null)
        {
            bound.SetPagingState(Convert.FromBase64String(continuationToken));
        }

        var rows = await Session.ExecuteAsync(bound).ConfigureAwait(false);
        var state = rows.PagingState;

        IEnumerable<TEntity> entities = rows.Select(row => CassandraMapper.Materialize<TEntity>(_configuration, row));
        if (residuals.Count > 0)
        {
            entities = entities.Where(entity => residuals.All(residual => residual(entity)));
        }

        var items = entities.ToList();
        if (asked is { IncludePaths.Count: > 0 })
        {
            await CassandraInclude.ApplyAsync(UnitOfWork, items, asked, cancellationToken).ConfigureAwait(false);
        }

        return new ContinuedResult<TEntity>(items, state is null ? null : Convert.ToBase64String(state));
    }

    // ---------------------------------------------------------------- streaming

    /// <inheritdoc />
    public async IAsyncEnumerable<TEntity> GetStreamAsync(QueryOptions<TEntity>? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (options is { IncludePaths.Count: > 0 })
        {
            throw new NotSupportedException("Include does not compose with streaming yet; use GetAllAsync or page explicitly.");
        }

        if (Lowered(options, null) is { } lowered && (lowered.HasClientSteps || lowered.Take is not null))
        {
            foreach (var row in await SelectAsync(options, null, cancellationToken).ConfigureAwait(false))
            {
                yield return row;
            }

            yield break;
        }

        // Streams over the native paging state: one page in memory at a time, stop whenever the consumer stops.
        string? token = null;
        do
        {
            var page = await GetPageAsync(1000, token, options, cancellationToken).ConfigureAwait(false);
            foreach (var entity in page.Items)
            {
                yield return entity;
            }

            token = page.ContinuationToken;
        } while (token is not null);
    }

    // ---------------------------------------------------------------- explain

    /// <inheritdoc />
    public QueryPlan Explain(QueryOptions<TEntity>? options = null)
    {
        var notes = new List<string>();
        var asked = options;
        var lowered = LoweredRead<TEntity>.Of(options, null, Rules());
        if (lowered is not null)
        {
            notes.AddRange(lowered.Notes());
            if (lowered.Take is { } taken)
            {
                notes.Add($"The customization's Take is the statement's LIMIT {taken}.");
            }

            if (lowered.HasClientSteps && !CassandraCql.ClientEvaluationOptedIn(options))
            {
                notes.Add($"Requires .AllowClientEvaluation(): CQL cannot express {lowered.ClientText}.");
            }

            CassandraQueryOptionsExtensions.CopyTo(options!, lowered.Options);
            options = lowered.Options;
        }

        if (asked is { IncludePaths.Count: > 0 })
        {
            notes.Add($"Each include ({string.Join(", ", asked.IncludePaths)}) runs as one second query over the related table " +
                      "(IN over the parents' keys" +
                      (asked.IgnoreQueryFilters ? string.Empty : " and the related entity's global query filter") +
                      "), under the read's gates; a shape's order and limit apply per parent as the rows are " +
                      "stitched, its limit pushed down as PER PARTITION LIMIT when the foreign key is the partition key and the order is the clustering order.");
        }

        if (NonClusteringSort(options) is { } why)
        {
            notes.Add($"{why}: with .AllowClientEvaluation() the fetched rows are sorted client-side " +
                      "(nulls placed as asked, an enum by its members' values) and any limit applies after the sort.");
        }

        if (asked is { SkipCount: not null } or { TakeCount: not null })
        {
            notes.Add("Cassandra has no OFFSET: Skip/Take fetch the first skip + take rows (a CQL LIMIT) and drop the skipped ones; no count runs.");
        }

        var global = GlobalFilter(options);
        if (global is not null)
        {
            notes.Add("A global query filter is ANDed into this query; IgnoringQueryFilters() opts out.");
        }

        var explained = CassandraCql.Filters(options, null, global).ToList();
        foreach (var filter in explained)
        {
            notes.AddRange(CassandraPredicates.Notes(filter, UnitOfWork));
        }

        var plan = CassandraCql.Plan(_configuration, explained.Select(filter => CassandraPredicates.Unresolved(filter, UnitOfWork)));

        string orderBy;
        try
        {
            orderBy = NonClusteringSort(options) is null ? OrderBy(options) : string.Empty;
        }
        catch (NotSupportedException exception)
        {
            orderBy = string.Empty;
            notes.Add(exception.Message);
        }

        var cql = $"SELECT * FROM {_configuration.TableName}"
                  + (plan.Where.Length > 0 ? $" WHERE {plan.Where}" : string.Empty)
                  + orderBy
                  + (plan.RequiresAllowFiltering ? " ALLOW FILTERING" : string.Empty);

        if (plan.RequiresAllowFiltering && !CassandraCql.AllowFilteringOptedIn(options))
        {
            notes.Add("Requires .AllowFiltering(): a pushed clause filters outside the primary key (server-side scan).");
        }

        if (plan.Residual.Count > 0)
        {
            if (!CassandraCql.ClientEvaluationOptedIn(options))
            {
                notes.Add("Requires .AllowClientEvaluation(): part of the filter cannot be expressed in CQL and runs client-side.");
            }

            if (!plan.PartitionScoped && !CassandraCql.AllowFilteringOptedIn(options))
            {
                notes.Add("Requires .AllowFiltering() as well: the residual filter is not partition-scoped, so the fetch scans the table.");
            }

            notes.Add("Rows are fetched without a CQL LIMIT and filtered client-side; LIMIT/Take applies after the residual.");
        }

        if (plan.Chunks is { } chunks && plan.Alternatives.Count == 0)
        {
            notes.Add($"A read of rows runs the IN over {chunks.Keys} keys in {chunks.Alternatives.Count} queries of at most " +
                      $"{CassandraCqlRenderer.InChunkSize} keys each, merged and de-duplicated by primary key client-side; a count, a " +
                      $"sum, a minimum or a maximum binds the whole list in one statement up to " +
                      $"{CassandraStatements.MaxValues.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} values " +
                      "and runs it in chunks of distinct keys beyond, combining their answers; an average, a group or a page binds it in " +
                      "one statement, and refuses a longer list.");
        }

        if (plan.Alternatives.Count > 0)
        {
            notes.Add($"Runs as {plan.Alternatives.Count} parallel single-partition queries (OR branches: "
                      + string.Join(" | ", plan.Alternatives.Select(alternative => alternative.Where))
                      + "), merged and de-duplicated by primary key client-side.");
        }

        notes.Add("The statement is prepared once per session and bound on every execution.");

        return new QueryPlan(
            "Cassandra",
            cql,
            plan.Values,
            lowered is { HasClientSteps: true }
                ? string.Join("; then ", new[] { plan.ResidualText, lowered.ClientText }.Where(text => text.Length > 0))
                : plan.Residual.Count > 0 ? plan.ResidualText : null,
            plan.RequiresAllowFiltering,
            plan.Residual.Count > 0 || lowered is { HasClientSteps: true },
            plan.PartitionScoped,
            notes);
    }

    // ---------------------------------------------------------------- synchronous reads (delegate)

    /// <inheritdoc />
    public TEntity? Get(TKey id, QueryOptions<TEntity>? options = null) => GetAsync(id, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public IEnumerable<TEntity> GetAll(QueryOptions<TEntity>? options = null) => GetAllAsync(options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public IEnumerable<TEntity> GetFiltered(Expression<Func<TEntity, bool>> filter, QueryOptions<TEntity>? options = null) => GetFilteredAsync(filter, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public IEnumerable<TEntity> AllMatching(ISpecification<TEntity> specification, QueryOptions<TEntity>? options = null) => AllMatchingAsync(specification, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public IEnumerable<TResult> GetMapped<TResult>(Expression<Func<TEntity, TResult>> map, QueryOptions<TEntity>? options = null) => GetMappedAsync(map, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public TEntity? GetFirst(QueryOptions<TEntity> options) => GetFirstAsync(options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public TResult? GetFirstMapped<TResult>(Expression<Func<TEntity, TResult>> map, QueryOptions<TEntity> options) => GetFirstMappedAsync(map, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public TEntity? GetSingle(QueryOptions<TEntity> options) => GetSingleAsync(options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public PagedResult<TEntity> GetPaged(PageRequest page, QueryOptions<TEntity>? options = null) => GetPagedAsync(page, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public PagedResult<TResult> GetPaged<TResult>(PageRequest page, Expression<Func<TEntity, TResult>> map, QueryOptions<TEntity>? options = null) => GetPagedAsync(page, map, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public long Count(QueryOptions<TEntity>? options = null) => CountAsync(options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public bool Any(QueryOptions<TEntity>? options = null) => AnyAsync(options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public bool All(Expression<Func<TEntity, bool>> predicate, QueryOptions<TEntity>? options = null) => AllAsync(predicate, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public int Sum(Expression<Func<TEntity, int>> selector, QueryOptions<TEntity>? options = null) => SumAsync(selector, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public int? Sum(Expression<Func<TEntity, int?>> selector, QueryOptions<TEntity>? options = null) => SumAsync(selector, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public long Sum(Expression<Func<TEntity, long>> selector, QueryOptions<TEntity>? options = null) => SumAsync(selector, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public long? Sum(Expression<Func<TEntity, long?>> selector, QueryOptions<TEntity>? options = null) => SumAsync(selector, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public double Sum(Expression<Func<TEntity, double>> selector, QueryOptions<TEntity>? options = null) => SumAsync(selector, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public double? Sum(Expression<Func<TEntity, double?>> selector, QueryOptions<TEntity>? options = null) => SumAsync(selector, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public float Sum(Expression<Func<TEntity, float>> selector, QueryOptions<TEntity>? options = null) => SumAsync(selector, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public float? Sum(Expression<Func<TEntity, float?>> selector, QueryOptions<TEntity>? options = null) => SumAsync(selector, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public decimal Sum(Expression<Func<TEntity, decimal>> selector, QueryOptions<TEntity>? options = null) => SumAsync(selector, options).GetAwaiter().GetResult();
    /// <inheritdoc />
    public decimal? Sum(Expression<Func<TEntity, decimal?>> selector, QueryOptions<TEntity>? options = null) => SumAsync(selector, options).GetAwaiter().GetResult();

    // ---------------------------------------------------------------- distinct values

    /// <inheritdoc />
    /// <remarks>
    ///     When the selected members are a prefix of the primary key that covers the partition key, the cluster
    ///     deduplicates: <c>SELECT a, b … GROUP BY a, b</c>. Any other selection fetches the selected (and residual)
    ///     columns and deduplicates them client-side — a scan of what the filter matches, behind
    ///     <c>.AllowClientEvaluation()</c>.
    /// </remarks>
    public async Task<IReadOnlyList<TResult>> GetDistinctAsync<TResult>(Expression<Func<TEntity, TResult>> selector,
        Expression<Func<TEntity, bool>>? filter = null, QueryOptions<TEntity>? options = null,
        CancellationToken cancellationToken = default)
    {
        NotNull(selector);
        ReadShapes.RefuseForDistinct(options);
        var members = EntityReads.Members(selector)
                      ?? throw new NotSupportedException(
                          "GetDistinctAsync selects mapped members: one (x => x.Repository), or several (x => new { x.Repository, x.IssueNumber }).");
        var columns = members.Select(_configuration.ColumnFor).ToList();
        var plan = await GatedPlanAsync(options, filter, cancellationToken).ConfigureAwait(false);
        var project = selector.Compile();

        var primary = CassandraMapper.PrimaryKey(_configuration);
        var prefix = columns.Count >= _configuration.PartitionKeys.Count && columns.Count <= primary.Count
                     && primary.Take(columns.Count).All(key => columns.Any(column => CassandraEntityConfiguration.Same(column, key)));
        if (prefix && plan.IsOneStatement)
        {
            var keys = primary.Take(columns.Count).ToList();
            var cql = $"SELECT {string.Join(", ", keys)} FROM {_configuration.TableName}"
                      + (plan.Where.Length > 0 ? $" WHERE {plan.Where}" : string.Empty)
                      + $" GROUP BY {string.Join(", ", keys)}"
                      + (plan.RequiresAllowFiltering ? " ALLOW FILTERING" : string.Empty);
            var rows = await CassandraStatements.ExecuteAsync(Session, cql, plan.Values,
                CassandraQueryOptionsExtensions.ConsistencyOf(options), UnitOfWork.CommandLogger, UnitOfWork.SensitiveLogging).ConfigureAwait(false);
            var only = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
            return rows.Select(row => project(CassandraMapper.Materialize<TEntity>(_configuration, row, only))).ToList();
        }

        if (!CassandraCql.ClientEvaluationOptedIn(options))
        {
            throw new NotSupportedException(
                $"Cassandra deduplicates on the cluster only over a prefix of the primary key that covers the partition key " +
                $"({string.Join(", ", primary)}); call .AllowClientEvaluation() to fetch the selected columns and deduplicate them client-side.");
        }

        var fetched = await SelectAsync(options, null, cancellationToken, filter, members).ConfigureAwait(false);
        return fetched.Select(project).Distinct().ToList();
    }

    // ---------------------------------------------------------------- read shapes

    /// <summary>An entity read honouring the options' <c>Skip</c>/<c>Take</c> within the read's own limit, includes loaded.</summary>
    private async Task<List<TEntity>> ReadAsync(QueryOptions<TEntity>? options, int? limit, CancellationToken cancellationToken,
        Expression<Func<TEntity, bool>>? extraFilter = null)
    {
        var (offset, effective) = ReadShapes.Window(options, limit);
        var entities = await SelectAsync(options, effective, cancellationToken, extraFilter, null, offset).ConfigureAwait(false);
        if (options is { IncludePaths.Count: > 0 })
        {
            await CassandraInclude.ApplyAsync(UnitOfWork, entities, options, cancellationToken).ConfigureAwait(false);
        }

        return entities;
    }

    /// <summary>A mapped read over the narrowed columns; relation counts come from the related tables.</summary>
    private async Task<List<TResult>> MappedAsync<TResult>(Expression<Func<TEntity, TResult>> map, QueryOptions<TEntity>? options,
        int? offset, int? limit, CancellationToken cancellationToken)
    {
        if (options is { IncludePaths.Count: > 0 })
        {
            throw new NotSupportedException(
                "Include applies to entity reads; project after including, or drop the includes from the mapped read.");
        }

        var counted = RelationCountInterpreter.Interpret(map, property => CassandraInclude.IsRelation(UnitOfWork, typeof(TEntity), property));
        RelatedMembers.Refuse(counted?.Projection ?? (LambdaExpression)map, CassandraPredicates.Navigations(UnitOfWork), path =>
            $"'{path}' is a member of a related entity, which lives in another table, and CQL reads one table at a time; read the " +
            "entities with Include and project them, or store the member in this table.");
        if (counted is not null)
        {
            var members = counted.Members?.Append(_configuration.MemberFor(_configuration.KeyColumn)).ToList();
            var entities = await SelectAsync(options, limit, cancellationToken, null, members, offset).ConfigureAwait(false);
            var counts = await CassandraInclude.CountAsync(UnitOfWork, entities, counted.Counts, options, cancellationToken).ConfigureAwait(false);
            var project = counted.Projection.Compile();
            return entities.Select((entity, index) => project(entity, counts[index])).ToList();
        }

        var rows = await SelectAsync(options, limit, cancellationToken, null, EntityReads.Members(map), offset).ConfigureAwait(false);
        return rows.Select(map.Compile()).ToList();
    }

    /// <summary>
    ///     The path of the member a sort orders by, whole, as its last segment alone may name a column of this table that the
    ///     sort never meant; <c>null</c> when its key is computed from the row.
    /// </summary>
    private string? SortMember(LambdaExpression selector)
    {
        var navigations = CassandraPredicates.Navigations(UnitOfWork);
        RelatedMembers.Refuse(selector, navigations, path =>
            $"'{path}' is a member of a related entity, which lives in another table, and CQL orders by the clustering columns of " +
            "the table it reads; read the entities with Include and sort them, or store the member in this table.");
        StoreRules.RefuseUnloaded(selector, navigations, _ => false);
        return SortKey.Member(selector);
    }

    /// <summary>
    ///     Why CQL cannot order the read, or <c>null</c> when it can: a sort by what is no clustering key, by a key computed
    ///     from the row, or by an enum stored as its labels, which a clustering order keeps by the labels' text while C#
    ///     orders the members' values.
    /// </summary>
    private string? NonClusteringSort(QueryOptions<TEntity>? options) =>
        // Every key is read, as one that no opt-in runs is refused wherever it stands.
        ReadShapes.Sorts(options).Select(sort => WhyNoOrderBy(sort.Key)).ToList().Find(why => why is not null);

    /// <summary>Whether a member's enum is stored as its labels (a <c>text</c> column).</summary>
    /// <summary>The enum a column holds the labels of (a <c>text</c> column of an enum member), or <c>null</c>.</summary>
    private Type? LabelEnumOfColumn(string? column) =>
        column is not null && _configuration.Column(column) is { CqlType: "text" } stored
                           && (Nullable.GetUnderlyingType(stored.ClrType) ?? stored.ClrType) is { IsEnum: true } enumType
            ? enumType
            : null;

    private bool StoredAsLabels(string member) =>
        _configuration.Column(_configuration.ColumnFor(member)) is { CqlType: "text" } column
        && (Nullable.GetUnderlyingType(column.ClrType) ?? column.ClrType).IsEnum;

    /// <summary>Why CQL cannot order by a key, or <c>null</c> when it can.</summary>
    private string? WhyNoOrderBy(LambdaExpression key) => SortMember(key) switch
    {
        null => $"Cassandra can only ORDER BY clustering keys; '{key.Body}' is computed from the row",
        var member when StoredAsLabels(member) =>
            $"'{member}' is stored as the labels of an enum, which CQL orders by their text while C# orders the members' values",
        var member when !_configuration.IsClusteringKey(_configuration.ColumnFor(member)) => $"Cassandra can only ORDER BY clustering keys; '{member}' is not one",
        _ => null,
    };

    /// <summary>
    ///     Whether the read sorts client-side: a sort CQL cannot order by (<see cref="NonClusteringSort" />). The rows are
    ///     fetched and sorted (nulls placed as asked, an enum by its members' values), behind <c>.AllowClientEvaluation()</c>
    ///     — and <c>.AllowFiltering()</c> when the read is not scoped to a partition, since the fetch then scans the table.
    ///     Clustering keys are never null, so a placement of nulls on one is already honoured by CQL's order.
    /// </summary>
    private bool SortsClientSide(QueryOptions<TEntity>? options, CassandraCqlPlan plan)
    {
        if (NonClusteringSort(options) is not { } why)
        {
            return false;
        }

        if (!CassandraCql.ClientEvaluationOptedIn(options))
        {
            throw new NotSupportedException(
                $"{why}. Call .AllowClientEvaluation() to sort the " +
                "fetched rows client-side, or model the read order with a clustering key.");
        }

        if (!plan.PartitionScoped && !CassandraCql.AllowFilteringOptedIn(options))
        {
            throw new NotSupportedException(
                "The client-sorted read is not scoped to a partition, so the fetch scans the whole table; call .AllowFiltering() " +
                "as well to acknowledge the scan.");
        }

        return true;
    }

    // ---------------------------------------------------------------- dispose

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases resources. The repository does not own the unit of work, so this is a no-op by default.</summary>
    /// <param name="disposing">Whether the call comes from <see cref="Dispose()" />.</param>
    protected virtual void Dispose(bool disposing)
    {
    }

    // ---------------------------------------------------------------- query plumbing

    /// <summary>How many of a split read's queries run at once.</summary>
    private const int SplitQueries = 8;

    private async Task<List<TEntity>> SelectAsync(QueryOptions<TEntity>? options, int? limit, CancellationToken cancellationToken,
        Expression<Func<TEntity, bool>>? extraFilter = null, IReadOnlyCollection<string>? mapColumns = null, int? offset = null)
    {
        if (Lowered(options, extraFilter) is { } lowered)
        {
            if (lowered.HasClientSteps)
            {
                var finished = await FinishedAsync(lowered, cancellationToken).ConfigureAwait(false);
                IEnumerable<TEntity> rest = offset is > 0 ? finished.Skip(offset.Value) : finished;
                return (limit is { } most ? rest.Take(most) : rest).ToList();
            }

            var left = lowered.Take is { } taken ? Math.Max(taken - (offset ?? 0), 0) : (int?)null;
            var effective = left is null ? limit : limit is null ? left : Math.Min(left.Value, limit.Value);
            return effective == 0
                ? []
                : await SelectAsync(lowered.Options, effective, cancellationToken, null, mapColumns, offset).ConfigureAwait(false);
        }

        // A read of rows runs a long IN in chunks, one query each, as it runs an OR split.
        var plan = (await GatedPlanAsync(options, extraFilter, cancellationToken).ConfigureAwait(false)).Chunked();
        var residuals = Compile(plan.Residual);
        var clientSort = SortsClientSide(options, plan);
        if (clientSort && mapColumns is not null)
        {
            // The client-side sort reads its keys from the fetched rows: every column, when only the entity knows which one a
            // key is (an interface's member).
            mapColumns = EntityReads.Members(options!.Sortings.Select(LambdaExpression (sort) => sort.KeySelector)) is { } keys
                ? [.. mapColumns, .. keys]
                : null;
        }

        var selected = SelectedColumns(mapColumns, plan);

        // Cassandra has no OFFSET: a window fetches the first skip + take rows and drops the skipped ones.
        if (offset is > 0 || clientSort)
        {
            var fetchLimit = limit is { } take ? take + (offset ?? 0) : (int?)null;
            var rows = await SelectCoreAsync(plan, residuals, selected, options, clientSort ? null : fetchLimit, clientSort)
                .ConfigureAwait(false);
            IEnumerable<TEntity> window = clientSort ? ReadShapes.Order(rows, ReadShapes.Sorts(options)) : rows;
            window = offset is > 0 ? window.Skip(offset.Value) : window;
            return (limit is { } kept ? window.Take(kept) : window).ToList();
        }

        return await SelectCoreAsync(plan, residuals, selected, options, limit, false).ConfigureAwait(false);
    }

    private async Task<List<TEntity>> SelectCoreAsync(CassandraCqlPlan plan, List<Func<TEntity, bool>> residuals,
        HashSet<string>? selected, QueryOptions<TEntity>? options, int? limit, bool clientSort)
    {
        // The engine span carries what no driver instrumentation can know: residual, split and gate facts.
        using var activity = DataActivitySource.Instance.StartActivity("cassandra.select", ActivityKind.Client);
        if (activity is not null)
        {
            activity.SetTag("db.system", "cassandra");
            activity.SetTag("equantic.client_evaluation", residuals.Count > 0);
            activity.SetTag("equantic.split_queries", plan.Alternatives.Count);
            activity.SetTag("equantic.partition_scoped", plan.PartitionScoped);
            activity.SetTag("equantic.allow_filtering", plan.RequiresAllowFiltering);
        }

        if (plan.Alternatives.Count > 0)
        {
            return await SelectSplitAsync(plan, residuals, selected, clientSort ? null : options, limit, options).ConfigureAwait(false);
        }

        // A CQL LIMIT would cut rows before the residual filter sees them, so it only pushes when nothing is residual.
        var pushLimit = limit.HasValue && residuals.Count == 0;
        var cql = SelectCql(selected, plan.Where, plan.RequiresAllowFiltering, clientSort ? null : options, pushLimit);
        var values = pushLimit ? [.. plan.Values, limit!.Value] : plan.Values;

        var rows = await CassandraStatements.ExecuteAsync(Session, cql, values,
            CassandraQueryOptionsExtensions.ConsistencyOf(options), UnitOfWork.CommandLogger, UnitOfWork.SensitiveLogging).ConfigureAwait(false);

        // The RowSet pages lazily; composing Where/Take before materializing the list stops fetching once satisfied.
        IEnumerable<TEntity> entities = rows.Select(row => CassandraMapper.Materialize<TEntity>(_configuration, row, selected));
        if (residuals.Count > 0)
        {
            entities = entities.Where(entity => residuals.All(residual => residual(entity)));
        }

        if (limit is { } take && !pushLimit)
        {
            entities = entities.Take(take);
        }

        return entities.ToList();
    }

    /// <summary>
    ///     Executes an OR-split plan (or a long <c>IN</c> in chunks): one native query per branch, a few at a time,
    ///     merged and de-duplicated by primary key. A per-branch LIMIT keeps the global top-N correct (every merged
    ///     top-N row is inside some branch's top-N); the merge re-applies order and limit client-side.
    /// </summary>
    private async Task<List<TEntity>> SelectSplitAsync(CassandraCqlPlan plan, List<Func<TEntity, bool>> residuals,
        HashSet<string>? selected, QueryOptions<TEntity>? options, int? limit, QueryOptions<TEntity>? sorting)
    {
        var pushLimit = limit.HasValue && residuals.Count == 0;
        var consistency = CassandraQueryOptionsExtensions.ConsistencyOf(sorting);
        using var slots = new SemaphoreSlim(SplitQueries);
        var executions = plan.Alternatives.Select(async alternative =>
        {
            var where = plan.Where.Length > 0 ? $"{plan.Where} AND {alternative.Where}" : alternative.Where;
            object?[] values = pushLimit
                ? [.. plan.Values, .. alternative.Values, limit!.Value]
                : [.. plan.Values, .. alternative.Values];
            await slots.WaitAsync().ConfigureAwait(false);
            try
            {
                return await CassandraStatements.ExecuteAsync(Session,
                    SelectCql(selected, where, plan.RequiresAllowFiltering, options, pushLimit), values, consistency,
                    UnitOfWork.CommandLogger, UnitOfWork.SensitiveLogging).ConfigureAwait(false);
            }
            finally
            {
                slots.Release();
            }
        }).ToList();

        var rowSets = await Task.WhenAll(executions).ConfigureAwait(false);

        IEnumerable<TEntity> entities = rowSets.SelectMany(rows =>
            rows.Select(row => CassandraMapper.Materialize<TEntity>(_configuration, row, selected)));
        entities = DistinctByPrimaryKey(entities);
        if (residuals.Count > 0)
        {
            entities = entities.Where(entity => residuals.All(residual => residual(entity)));
        }

        if (sorting is { Sortings.Count: > 0 })
        {
            entities = ReadShapes.Order(entities, ReadShapes.Sorts(sorting));
        }

        if (limit is { } take)
        {
            entities = entities.Take(take);
        }

        return entities.ToList();
    }

    /// <summary>
    ///     The read's plan, its gates applied: each filter prepared first — an array's <c>Contains</c> normalized, and each
    ///     test across a relation resolved into the related keys (read first, under this read's opt-ins).
    /// </summary>
    private async Task<CassandraCqlPlan> GatedPlanAsync(QueryOptions<TEntity>? options, Expression<Func<TEntity, bool>>? extraFilter,
        CancellationToken cancellationToken, Expression<Func<TEntity, bool>>? clientFilter = null)
    {
        if (Lowered(options, extraFilter) is { } lowered)
        {
            var plan = await GatedPlanAsync(lowered.Options, null, cancellationToken).ConfigureAwait(false);

            // A limit cuts the rows an aggregate would run over, and CQL aggregates before it limits.
            return lowered.HasClientSteps || lowered.Take is not null
                ? Allowed(plan, options, lowered.HasClientSteps ? lowered.ClientText : $"the aggregate over the customization's Take({lowered.Take})")
                : plan;
        }

        var filters = new List<Expression<Func<TEntity, bool>>>();
        foreach (var filter in CassandraCql.Filters(options, extraFilter, GlobalFilter(options)))
        {
            filters.Add(await CassandraPredicates.ResolveAsync(filter, UnitOfWork, options, cancellationToken).ConfigureAwait(false));
        }

        // A case-insensitive match pushes down only on an index the cluster holds case-insensitive.
        var configuration = await CassandraSearchIndexes.VerifiedAsync(UnitOfWork.GetSession(), _configuration, cancellationToken)
            .ConfigureAwait(false);
        var gated = CassandraCql.Plan(configuration, filters);
        return Gated(clientFilter is null ? gated : gated with { Residual = [.. gated.Residual, clientFilter] }, options);
    }

    private static CassandraCqlPlan Allowed(CassandraCqlPlan plan, QueryOptions<TEntity>? options, string steps)
    {
        RequireClientEvaluation(options, steps);
        return plan with { EndsInMemory = true };
    }

    private static void RequireClientEvaluation(QueryOptions<TEntity>? options, string steps)
    {
        if (!CassandraCql.ClientEvaluationOptedIn(options))
        {
            throw new NotSupportedException(
                $"CQL cannot express {steps}; call .AllowClientEvaluation() to run it client-side over the rows the cluster returns, " +
                "or put what the read needs in its filter, its order along the clustering key, and its Take.");
        }
    }

    private void ReportClientEvaluation(string steps)
    {
        DataMetrics.ClientEvaluations.Add(1, new KeyValuePair<string, object?>("db.system", "cassandra"));
        Microsoft.Extensions.Logging.LoggerExtensions.Log(UnitOfWork.CommandLogger,
            Microsoft.Extensions.Logging.LogLevel.Warning, DataEvents.ClientEvaluation,
            "Client evaluation engaged for '{Entity}': {Residual}", typeof(TEntity).Name, steps);
    }

    /// <summary>The read's options without its customization, which joined them as far as CQL goes, or null when it has none.</summary>
    private LoweredRead<TEntity>? Lowered(QueryOptions<TEntity>? options, Expression<Func<TEntity, bool>>? callFilter)
    {
        var lowered = LoweredRead<TEntity>.Of(options, callFilter, Rules());
        if (lowered is not null)
        {
            CassandraQueryOptionsExtensions.CopyTo(options!, lowered.Options);
            if (lowered.HasClientSteps)
            {
                RequireClientEvaluation(options, lowered.ClientText);
            }
        }

        return lowered;
    }

    /// <summary>What a customization's steps keep to when they run in memory.</summary>
    private StoreRules Rules() => new(typeof(TEntity), KeyProperties(), CassandraPredicates.Navigations(UnitOfWork));

    /// <summary>The rows of a customized read that ends in memory, each set its last steps test read the same way, whole.</summary>
    private async Task<List<TEntity>> FinishedAsync(LoweredRead<TEntity> lowered, CancellationToken cancellationToken)
    {
        ReportClientEvaluation(lowered.ClientText);
        var rows = lowered.Take == 0
            ? []
            : await SelectAsync(lowered.Options, lowered.Take, cancellationToken).ConfigureAwait(false);
        return await lowered.FinishAsync(rows, set =>
        {
            CassandraQueryOptionsExtensions.CopyTo(lowered.Options, set.Options);
            return FinishedAsync(set, cancellationToken);
        }).ConfigureAwait(false);
    }

    private CassandraCqlPlan Gated(CassandraCqlPlan plan, QueryOptions<TEntity>? options)
    {
        if (plan.RequiresAllowFiltering && !CassandraCql.AllowFilteringOptedIn(options))
        {
            throw new NotSupportedException(
                "This filter targets non-key columns; call .AllowFiltering() to opt into a scan, or filter by the partition/clustering keys.");
        }

        if (plan.Residual.Count > 0)
        {
            if (!CassandraCql.ClientEvaluationOptedIn(options))
            {
                throw new NotSupportedException(
                    $"The clause(s) '{plan.ResidualText}' cannot be expressed in CQL; call .AllowClientEvaluation() to run them client-side " +
                    "over the pushed-down rows, or restructure the filter around the partition/clustering keys.");
            }

            if (!plan.PartitionScoped && !CassandraCql.AllowFilteringOptedIn(options))
            {
                throw new NotSupportedException(
                    "The client-evaluated filter is not scoped to a partition, so the fetch scans the whole table; " +
                    "call .AllowFiltering() as well to acknowledge the scan.");
            }
        }

        // The gates the opt-ins allowed through: logged and counted, so a hot path quietly leaning on them is
        // an alert in production, not an archaeology project.
        if (plan.RequiresAllowFiltering)
        {
            DataMetrics.AllowFiltering.Add(1, new KeyValuePair<string, object?>("db.system", "cassandra"));
            Microsoft.Extensions.Logging.LoggerExtensions.Log(UnitOfWork.CommandLogger,
                Microsoft.Extensions.Logging.LogLevel.Warning, DataEvents.AllowFiltering,
                "ALLOW FILTERING engaged for '{Entity}' (server-side scan)", typeof(TEntity).Name);
        }

        if (plan.Residual.Count > 0)
        {
            DataMetrics.ClientEvaluations.Add(1, new KeyValuePair<string, object?>("db.system", "cassandra"));
            Microsoft.Extensions.Logging.LoggerExtensions.Log(UnitOfWork.CommandLogger,
                Microsoft.Extensions.Logging.LogLevel.Warning, DataEvents.ClientEvaluation,
                "Client evaluation engaged for '{Entity}': {Residual}", typeof(TEntity).Name, plan.ResidualText);
        }

        if (plan.Alternatives.Count > 0)
        {
            DataMetrics.QuerySplits.Add(1, new KeyValuePair<string, object?>("db.system", "cassandra"));
            Microsoft.Extensions.Logging.LoggerExtensions.Log(UnitOfWork.CommandLogger,
                Microsoft.Extensions.Logging.LogLevel.Warning, DataEvents.QuerySplit,
                "OR split into {Branches} native queries for '{Entity}'", plan.Alternatives.Count, typeof(TEntity).Name);
        }

        return plan;
    }

    private string SelectCql(IReadOnlySet<string>? selected, string where, bool allowFiltering, QueryOptions<TEntity>? options, bool pushLimit)
    {
        var columns = selected is null
            ? "*"
            : string.Join(", ", _configuration.Columns.Where(column => selected.Contains(column.Name)).Select(column => column.Name));

        var cql = $"SELECT {columns} FROM {_configuration.TableName}";
        if (where.Length > 0)
        {
            cql += $" WHERE {where}";
        }

        cql += OrderBy(options);
        if (pushLimit)
        {
            cql += " LIMIT ?";
        }

        if (allowFiltering)
        {
            cql += " ALLOW FILTERING";
        }

        return cql;
    }

    /// <summary>The columns the projected SELECT must fetch: the map's columns plus the residual's; null → all.</summary>
    private HashSet<string>? SelectedColumns(IReadOnlyCollection<string>? mapColumns, CassandraCqlPlan plan)
    {
        if (mapColumns is null)
        {
            return null;
        }

        // The collectors surface CLR member names; the selected set lives in stored-column space. A member that is not
        // a column (a navigation) is not fetched: it stays unloaded.
        var selected = new HashSet<string>(mapColumns.Select(_configuration.ColumnFor)
            .Where(column => _configuration.Column(column) is not null), StringComparer.OrdinalIgnoreCase);
        if (plan.Alternatives.Count > 0)
        {
            // The split merge de-duplicates by primary key, so a projected read must fetch the key columns too.
            selected.UnionWith(CassandraMapper.PrimaryKey(_configuration));
        }

        if (plan.Residual.Count > 0)
        {
            var residualColumns = EntityReads.Members(plan.Residual);
            if (residualColumns is null)
            {
                return null;
            }

            selected.UnionWith(residualColumns.Select(_configuration.ColumnFor));
        }

        if (selected.Count == 0)
        {
            selected.Add(_configuration.KeyColumn);
        }

        return selected;
    }

    /// <summary>The members of the primary key: the partition's and the clustering's.</summary>
    private List<System.Reflection.PropertyInfo> KeyProperties() =>
        CassandraMapper.PrimaryKey(_configuration)
            .Select(column => typeof(TEntity).GetProperty(_configuration.MemberFor(column),
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase))
            .OfType<System.Reflection.PropertyInfo>()
            .ToList();

    /// <summary>Filters out duplicate rows across OR-split branches by their primary key values.</summary>
    private IEnumerable<TEntity> DistinctByPrimaryKey(IEnumerable<TEntity> entities)
    {
        var properties = KeyProperties();
        var seen = new HashSet<string>();
        foreach (var entity in entities)
        {
            if (seen.Add(string.Join("\u0001", properties.Select(property => property.GetValue(entity)))))
            {
                yield return entity;
            }
        }
    }

    private async Task<TSum> SumCoreAsync<TSum>(LambdaExpression selector, QueryOptions<TEntity>? options,
        CancellationToken cancellationToken, Func<List<TEntity>, TSum> clientSum)
    {
        ReadShapes.RefuseRowWindow(options, "SumAsync");
        var column = SumColumn(selector);
        if (LabelEnumOfColumn(column) is { } labels)
        {
            throw EnumOrder.ArithmeticRefusal(labels, "SumAsync");
        }

        if (column is not null)
        {
            var plan = await GatedPlanAsync(options, null, cancellationToken).ConfigureAwait(false);
            if (plan.IsOneStatement)
            {
                // CQL adds in the column's own type, where an int's sum overflows without a word: a wider one is asked for first.
                var from = typeof(TEntity).GetProperty(_configuration.MemberFor(column))?.PropertyType ?? typeof(TSum);
                from = Nullable.GetUnderlyingType(from) ?? from;
                var to = Nullable.GetUnderlyingType(typeof(TSum)) ?? typeof(TSum);
                var summand = from == to || !ValueInterpreter.IsNumber(from) ? column : $"CAST({column} AS {CassandraTypes.Cql(to)})";
                var rows = (await AggregateRowsAsync(plan, $"SUM({summand})", options).ConfigureAwait(false))
                    .Where(row => !row.IsNull(0)).ToList();
                return rows.Count switch
                {
                    0 => default!,
                    1 => rows[0].GetValue<TSum>(0),
                    _ => Added(rows.Select(row => row.GetValue<TSum>(0))),
                };
            }
        }
        else
        {
            StoreRules.RefuseUnloaded(selector, CassandraPredicates.Navigations(UnitOfWork), _ => false);
            RequireClientEvaluation(options, $"the computation '{selector.Body}'");
            ReportClientEvaluation(selector.Body.ToString());
        }

        // A computation, a filter CQL cannot express or an OR over several partitions: the rows are read and added up here.
        return clientSum(await SelectAsync(options, null, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The sum of the chunks' sums, in the sum's own type (checked, as C# sums: an overflow throws).</summary>
    private static TSum Added<TSum>(IEnumerable<TSum> sums)
    {
        var type = Nullable.GetUnderlyingType(typeof(TSum)) ?? typeof(TSum);
        object total = type == typeof(double) || type == typeof(float)
            ? sums.Sum(sum => Convert.ToDouble(sum, System.Globalization.CultureInfo.InvariantCulture))
            : sums.Sum(sum => Convert.ToDecimal(sum, System.Globalization.CultureInfo.InvariantCulture));
        return (TSum)Convert.ChangeType(total, type, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The single column a <c>SUM</c> can push down, or null for a computed selector.</summary>
    private string? SumColumn(LambdaExpression selector)
    {
        var body = selector.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary && !ValueInterpreter.Narrows(unary))
        {
            body = unary.Operand;
        }

        return body is MemberExpression { Expression: ParameterExpression } member
            ? _configuration.Columns.FirstOrDefault(column =>
                CassandraEntityConfiguration.Same(column.Member, member.Member.Name))?.Name
            : null;
    }

    private string OrderBy(QueryOptions<TEntity>? options)
    {
        var parts = new List<string>();
        foreach (var sort in ReadShapes.Sorts(options))
        {
            if (WhyNoOrderBy(sort.Key) is { } why)
            {
                throw new NotSupportedException($"{why}.");
            }

            parts.Add($"{_configuration.ColumnFor(SortMember(sort.Key)!)} {(sort.Descending ? "DESC" : "ASC")}");
        }

        return parts.Count == 0 ? string.Empty : " ORDER BY " + string.Join(", ", parts);
    }

    /// <summary>
    ///     The global filter for this entity, unless the options opt out of query filters. Every read asks for it, so it is
    ///     also where a read that asked for row locks is refused: Cassandra has none, and a read that promised a lock must not
    ///     quietly run without one.
    /// </summary>
    private Expression<Func<TEntity, bool>>? GlobalFilter(QueryOptions<TEntity>? options)
    {
        if (options is { LocksRows: true })
        {
            throw new NotSupportedException(
                "Cassandra has no row locks, so a read with ForUpdate cannot run here. Serialize the work with a named lock " +
                "(AcquireLockAsync) or a compare-and-set update instead.");
        }

        return options is { IgnoreQueryFilters: true } ? null : UnitOfWork.GlobalFilter<TEntity>();
    }

    /// <summary>Builds <c>x =&gt; x.Key == id</c> over the configured key column, routed through the CQL translator.</summary>
    private Expression<Func<TEntity, bool>> IdPredicate(TKey id)
    {
        var body = Expression.Equal(_keySelector.Body, Expression.Constant(id, _keySelector.Body.Type));
        return Expression.Lambda<Func<TEntity, bool>>(body, _keySelector.Parameters);
    }

    private static List<Func<TEntity, bool>> Compile(IReadOnlyList<LambdaExpression> residual) =>
        residual.Select(PredicateNormalizer.CompileResidual<TEntity>).ToList();

    private static T NotNull<T>(T value) where T : class => value ?? throw new ArgumentNullException(typeof(T).Name);
}
