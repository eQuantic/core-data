using System.Data.Common;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using eQuantic.Core.Data.Diagnostics;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Relational.Translation;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using eQuantic.Linq.Expressions;
using eQuantic.Linq.Specification;
using eQuantic.Linq.Web;

namespace eQuantic.Core.Data.Relational.Repository;

/// <summary>
///     The native relational read repository. A <see cref="QueryOptions{TEntity}" /> filter renders to a
///     parameterized SQL <c>WHERE</c> — SQL is a complete target for the filter model, so <c>OR</c>/<c>NOT</c>/
///     <c>!=</c>/<c>NULL</c> push down whole and only arbitrary predicates degrade to the gated client-side
///     residual (<c>.AllowClientEvaluation()</c>). Sorting works on any mapped column, paging is native
///     <c>LIMIT/OFFSET</c> plus keyset continuation, aggregates and projections push down, and reads join the
///     open transaction. Synchronous members delegate to the asynchronous ones.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TKey">The key type.</typeparam>
public abstract class RelationalReadRepository<TEntity, TKey> :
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
    protected readonly RelationalUnitOfWork UnitOfWork;

    private readonly RelationalEntityConfiguration _configuration;
    private readonly SqlDialect _dialect;

    /// <summary>Initializes the repository over a unit of work.</summary>
    /// <param name="unitOfWork">The queryable unit of work (a <see cref="RelationalUnitOfWork" />).</param>
    protected RelationalReadRepository(IQueryableUnitOfWork unitOfWork)
    {
        UnitOfWork = unitOfWork as RelationalUnitOfWork
                     ?? throw new ArgumentException($"The unit of work must be a {nameof(RelationalUnitOfWork)}.", nameof(unitOfWork));
        _configuration = UnitOfWork.Configuration<TEntity>();
        _dialect = UnitOfWork.Dialect;
    }

    // ---------------------------------------------------------------- asynchronous reads

    /// <inheritdoc />
    public async Task<TEntity?> GetAsync(TKey id, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        (await SelectWindowAsync(options, 1, cancellationToken, IdPredicate(id)).ConfigureAwait(false)).FirstOrDefault();

    /// <inheritdoc />
    public async Task<IEnumerable<TEntity>> GetAllAsync(QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await SelectWindowAsync(options, null, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IEnumerable<TEntity>> GetFilteredAsync(Expression<Func<TEntity, bool>> filter, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await SelectWindowAsync(options, null, cancellationToken, NotNull(filter)).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IEnumerable<TEntity>> AllMatchingAsync(ISpecification<TEntity> specification, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await SelectWindowAsync(options, null, cancellationToken, NotNull(specification).SatisfiedBy()).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    ///     A relation count in the map (<c>x.Versions.Count(v =&gt; v.DeletedAt == null)</c>) renders as a correlated
    ///     <c>(SELECT COUNT(*) …)</c> in the select list: the database counts, and no related row is read.
    /// </remarks>
    public async Task<IEnumerable<TResult>> GetMappedAsync<TResult>(Expression<Func<TEntity, TResult>> map, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        var (offset, limit) = ReadShapes.Window(options, null);
        return await SelectMappedAsync(NotNull(map), options, limit, offset, false, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<TEntity?> GetFirstAsync(QueryOptions<TEntity> options, CancellationToken cancellationToken = default) =>
        (await SelectWindowAsync(options, 1, cancellationToken).ConfigureAwait(false)).FirstOrDefault();

    /// <inheritdoc />
    public async Task<TResult?> GetFirstMappedAsync<TResult>(Expression<Func<TEntity, TResult>> map, QueryOptions<TEntity> options, CancellationToken cancellationToken = default)
    {
        var (offset, limit) = ReadShapes.Window(options, 1);
        return (await SelectMappedAsync(NotNull(map), options, limit, offset, false, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    /// <inheritdoc />
    public async Task<TEntity?> GetSingleAsync(QueryOptions<TEntity> options, CancellationToken cancellationToken = default) =>
        (await SelectWindowAsync(options, 2, cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    /// <inheritdoc />
    public async Task<PagedResult<TEntity>> GetPagedAsync(PageRequest page, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        ReadShapes.RefuseRowWindow(options, "GetPagedAsync");
        var total = await CountAsync(options, cancellationToken).ConfigureAwait(false);
        var items = await SelectAsync(options, page.Take, page.Skip, true, cancellationToken).ConfigureAwait(false);
        return new PagedResult<TEntity>(items, total, page.PageIndex, page.PageSize);
    }

    /// <inheritdoc />
    public async Task<PagedResult<TResult>> GetPagedAsync<TResult>(PageRequest page, Expression<Func<TEntity, TResult>> map, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        ReadShapes.RefuseRowWindow(options, "GetPagedAsync");
        var total = await CountAsync(options, cancellationToken).ConfigureAwait(false);
        var rows = await SelectMappedAsync(NotNull(map), options, page.Take, page.Skip, true, cancellationToken).ConfigureAwait(false);
        return new PagedResult<TResult>(rows, total, page.PageIndex, page.PageSize);
    }

    /// <inheritdoc />
    public async Task<long> CountAsync(QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        ReadShapes.RefuseRowWindow(options, "CountAsync");
        ReadShapes.RefuseRowLocks(options, "CountAsync");
        var plan = GatedPlan(options, null, ordered: false);
        if (plan.IsNative)
        {
            var sql = $"SELECT COUNT(*) FROM {From(plan)}"
                      + (plan.Where.Length > 0 ? $" WHERE {plan.Where}" : string.Empty);
            return await UnitOfWork.RetryAsync(write: false, async _ =>
            {
                await using var command = await UnitOfWork.CommandAsync(sql, plan.Parameters, cancellationToken).ConfigureAwait(false);
                var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return Convert.ToInt64(result);
            }, cancellationToken).ConfigureAwait(false);
        }

        return (await SelectAsync(options, null, null, false, cancellationToken).ConfigureAwait(false)).Count;
    }

    /// <inheritdoc />
    public async Task<bool> AnyAsync(QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        ReadShapes.RefuseRowWindow(options, "AnyAsync");
        return (await SelectAsync(options, 1, null, false, cancellationToken).ConfigureAwait(false)).Count > 0;
    }

    /// <inheritdoc />
    public async Task<bool> AllAsync(Expression<Func<TEntity, bool>> predicate, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        ReadShapes.RefuseRowWindow(options, "AllAsync");
        ReadShapes.RefuseRowLocks(options, "AllAsync");
        var plan = GatedPlan(options, null, ordered: false);
        if (plan.IsNative)
        {
            var test = FilterInterpreter.ToNode(RelationalSql.Prepared(NotNull(predicate), UnitOfWork.Relations));
            if (TryRender(test, plan.Parameters, out var condition))
            {
                // A row the predicate does not accept answers for all of them. One SQL cannot decide counts as not accepted,
                // as it does in C#.
                var failing = plan with
                {
                    Where = (plan.Where.Length > 0 ? plan.Where + " AND " : string.Empty) + $"CASE WHEN {condition} THEN 1 ELSE 0 END = 0",
                };
                var sql = SelectSql([_configuration.Key], failing, null, false, 1, null);
                return !await ScalarAsync(sql, plan.Parameters, _ => true, cancellationToken).ConfigureAwait(false);
            }
        }

        RefuseUnloaded(options, predicate);
        if (plan.IsNative)
        {
            RequireClientEvaluation(options, $"The predicate '{predicate.Body}' cannot be expressed in SQL");
        }

        return (await SelectAsync(options, null, null, false, cancellationToken).ConfigureAwait(false))
            .All(PredicateNormalizer.CompileResidual<TEntity>(predicate));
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

    // ---------------------------------------------------------------- raw SQL (escape hatch)

    /// <summary>
    ///     The escape hatch: runs arbitrary SQL (joins, CTEs, window functions — whatever the engine cannot
    ///     express yet) and materializes rows into entities by <b>column name</b> against the mapped columns;
    ///     unmatched result columns are ignored. Parameters bind as <c>@p0…@pN</c> in order. The command joins
    ///     the open transaction. Global query filters do <b>not</b> apply — the SQL is yours.
    /// </summary>
    /// <param name="sql">The SQL text.</param>
    /// <param name="parameters">The values bound as <c>@p0…</c>, in order.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The materialized entities.</returns>
    public Task<IReadOnlyList<TEntity>> FromSqlAsync(string sql, IReadOnlyList<object?>? parameters = null,
        CancellationToken cancellationToken = default) =>
        UnitOfWork.RetryAsync<IReadOnlyList<TEntity>>(write: false, async _ =>
        {
            await using var command = await UnitOfWork.CommandAsync(sql,
                (parameters ?? []).Select(_dialect.BindValue).ToList(), cancellationToken).ConfigureAwait(false);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            var entities = new List<TEntity>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                entities.Add(RelationalMaterializer.MaterializeByName<TEntity>(reader, _configuration));
            }

            return entities;
        }, cancellationToken);

    // ---------------------------------------------------------------- min / max / average

    /// <inheritdoc />
    /// <remarks>
    ///     A member stored as an enum's labels answers the member with the smallest value, as C# does: the minimum runs over
    ///     the value each label stands for (<c>MIN(CASE col WHEN 'low' THEN 1 … END)</c>), never over the labels' text.
    /// </remarks>
    public async Task<TResult?> MinAsync<TResult>(Expression<Func<TEntity, TResult>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await AggregateAsync(selector, options, cancellationToken,
            column => $"MIN({_dialect.SortKey(column, _dialect.Quote(column.Name))})",
            value => $"MIN({value})",
            Extreme<TResult>,
            rows => rows.Count == 0 ? default : rows.Min(selector.Compile()), arithmetic: false).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>A member stored as an enum's labels answers the member with the largest value, as <see cref="MinAsync{TResult}" /> does.</remarks>
    public async Task<TResult?> MaxAsync<TResult>(Expression<Func<TEntity, TResult>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await AggregateAsync(selector, options, cancellationToken,
            column => $"MAX({_dialect.SortKey(column, _dialect.Quote(column.Name))})",
            value => $"MAX({value})",
            Extreme<TResult>,
            rows => rows.Count == 0 ? default : rows.Max(selector.Compile()), arithmetic: false).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>A member stored as an enum's labels is refused: a label has no arithmetic.</remarks>
    public async Task<double> AverageAsync<TValue>(Expression<Func<TEntity, TValue>> selector, QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default) =>
        await AggregateAsync(selector, options, cancellationToken,
            column => $"AVG(CAST({_dialect.Quote(column.Name)} AS {_dialect.SqlType(typeof(double))}))",
            value => $"AVG(CAST({value} AS {_dialect.SqlType(typeof(double))}))",
            (value, _) => Convert.ToDouble(value),
            rows => rows.Count == 0 ? 0d : rows.Average(row => Convert.ToDouble(selector.Compile()(row))), arithmetic: true).ConfigureAwait(false);

    /// <summary>A minimum's or a maximum's answer: the member a value stands for when the column holds an enum's labels.</summary>
    private static TResult? Extreme<TResult>(object value, Type? labelEnum) =>
        labelEnum is null
            ? (TResult?)RelationalMaterializer.ChangeValue(value, typeof(TResult))
            : EnumOrder.FromValue<TResult>(labelEnum, Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>The enum a column holds the labels of, or <c>null</c>.</summary>
    private Type? LabelEnumOf(RelationalColumn? column) =>
        column is { Converter: null } && _dialect.NativeEnumOf(column.StoredType) is { } native ? native.EnumType : null;

    private async Task<TResult> AggregateAsync<TSelected, TResult>(Expression<Func<TEntity, TSelected>> selector,
        QueryOptions<TEntity>? options, CancellationToken cancellationToken,
        Func<RelationalColumn, string> aggregate, Func<string, string> computed, Func<object, Type?, TResult> convert,
        Func<List<TEntity>, TResult> clientFallback, bool arithmetic)
    {
        ReadShapes.RefuseRowWindow(options, "an aggregate");
        ReadShapes.RefuseRowLocks(options, "an aggregate");
        var column = SumColumn(selector);
        if (arithmetic && LabelEnumOf(column) is { } labels)
        {
            throw EnumOrder.ArithmeticRefusal(labels, "AverageAsync");
        }

        if (column is not null)
        {
            var plan = GatedPlan(options, null, ordered: false);
            if (plan.IsNative)
            {
                var sql = $"SELECT {_dialect.Selected(aggregate(column), column.StoredType)} FROM {From(plan)}"
                          + (plan.Where.Length > 0 ? $" WHERE {plan.Where}" : string.Empty);
                return await ScalarAsync(sql, plan.Parameters, result => convert(result, LabelEnumOf(column)), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        else if (await ComputedAsync(selector, options, computed, result => convert(result, null), cancellationToken).ConfigureAwait(false)
                 is { Answered: true } answer)
        {
            return answer.Value;
        }

        return clientFallback(await SelectAsync(options, null, null, false, cancellationToken).ConfigureAwait(false));
    }

    // ---------------------------------------------------------------- grouped reads

    /// <inheritdoc />
    /// <remarks>
    ///     Renders to a native <c>GROUP BY</c> — the filter pushes into the <c>WHERE</c> (before grouping), the
    ///     <paramref name="having" /> predicate into <c>HAVING</c> (over the groups), and only the grouped rows
    ///     travel. A filter with a client-side residual degrades, behind <c>.AllowClientEvaluation()</c>, to
    ///     fetching the matching rows and grouping (and having-filtering) them with the selectors themselves —
    ///     identical semantics, explicit cost. Group order is store-defined; order the result client-side.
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
        ReadShapes.RefuseRowLocks(options, "GroupByAsync");

        // Interpret first so the contract is uniform: only server-side aggregate shapes are accepted on every path.
        var group = GroupInterpreter.Interpret(NotNull(keySelector), NotNull(resultSelector));
        var predicate = having is null ? null : GroupInterpreter.InterpretHaving(having, group.Key);
        var plan = GatedPlan(options, null);

        if (!plan.IsNative)
        {
            var rows = await SelectAsync(options, null, null, false, cancellationToken).ConfigureAwait(false);
            var groups = rows.GroupBy(keySelector.Compile());
            if (having is not null)
            {
                groups = groups.Where(having.Compile());
            }

            return groups.Select(resultSelector.Compile()).ToList();
        }

        var keys = group.Key
            .Select(member => _configuration.ColumnFor(member.Path)
                              ?? throw new NotSupportedException(
                                  $"'{typeof(TEntity).Name}' has no mapped member '{member.Path}' to group by."))
            .ToList();
        EnumOrder.RefuseLabelAggregates(group, predicate, member => LabelEnumOf(_configuration.ColumnFor(member)));

        var select = keys.Select(_dialect.Selected)
            .Concat(group.Bindings.OfType<GroupAggregateBinding>()
                .Select(aggregate => AggregateSql(aggregate.Aggregate, aggregate.Member) is var value && aggregate.Member is { } member
                    ? _dialect.Selected(value, _configuration.ColumnFor(member)!.StoredType)
                    : value))
            .ToList();

        var grouped = string.Join(", ", keys.Select(column => _dialect.Quote(column.Name)));
        var sql = $"SELECT {string.Join(", ", select)} FROM {From(plan)}"
                  + (plan.Where.Length > 0 ? $" WHERE {plan.Where}" : string.Empty)
                  + $" GROUP BY {grouped}"
                  + (predicate is not null ? $" HAVING {HavingSql(predicate)}" : string.Empty);

        await using var command = await UnitOfWork.CommandAsync(sql, plan.Parameters, cancellationToken).ConfigureAwait(false);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var project = GroupProjector<TGroup, TResult>(group);
        var results = new List<TResult>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(project(reader));
        }

        return results;

        string AggregateSql(GroupAggregate aggregate, string? member)
        {
            if (aggregate == GroupAggregate.Count)
            {
                return "COUNT(*)";
            }

            var column = _configuration.ColumnFor(member!)
                         ?? throw new NotSupportedException(
                             $"'{typeof(TEntity).Name}' has no mapped member '{member}' to aggregate.");
            var quoted = _dialect.Quote(column.Name);
            return aggregate switch
            {
                // A sum of no value is zero in C#, and null in SQL.
                GroupAggregate.Sum => SqlNulls.CanBeNull(column)
                    ? $"COALESCE({_dialect.Sum(quoted, column.Property.PropertyType)}, 0)"
                    : _dialect.Sum(quoted, column.Property.PropertyType),
                GroupAggregate.Min => $"MIN({quoted})",
                GroupAggregate.Max => $"MAX({quoted})",
                _ => $"AVG(CAST({quoted} AS {_dialect.SqlType(typeof(double))}))",
            };
        }

        string HavingSql(GroupPredicate node) => node switch
        {
            GroupLogical logical => "(" + string.Join(
                logical.Operator == LogicalOperator.And ? " AND " : " OR ",
                logical.Operands.Select(HavingSql)) + ")",
            GroupComparison comparison => ComparisonSql(comparison),
            _ => throw new NotSupportedException($"Unknown group predicate '{node.GetType().Name}'."),
        };

        string ComparisonSql(GroupComparison comparison)
        {
            // SQL cannot decide a comparison with a null, and a HAVING reads that as false. Every negation was pushed down to
            // its comparison, so only one a null passes has to say so.
            string Answered(string test, string operand) => comparison.HoldsForNull && CanBeNull(comparison)
                ? SqlNulls.OrNull(test, (operand, true))
                : test;

            // A key holding an enum's labels compares by the members' values, as C# does: an ordered comparison is
            // membership in the labels whose member satisfies it, and an equality binds the member, never its number.
            if (comparison is { Aggregate: null, Value: { } compared }
                && LabelEnumOf(_configuration.ColumnFor(comparison.Member!)) is { } labels)
            {
                var key = _dialect.Quote(_configuration.ColumnFor(comparison.Member!)!.Name);
                if (EnumOrder.IsOrdered(comparison.Operator))
                {
                    var members = EnumOrder.Satisfying(labels, comparison.Operator, compared);
                    return Answered(members.Count == 0
                        ? _dialect.FalseLiteral
                        : $"{key} IN ({string.Join(", ", members.Select(member =>
                        {
                            plan.Parameters.Add(_dialect.BindValue(member));
                            return $"@p{plan.Parameters.Count - 1}";
                        }))})", key);
                }

                plan.Parameters.Add(_dialect.BindValue(compared as Enum ?? (Enum)Enum.ToObject(labels, compared)));
                return Answered($"{key} {ComparisonToken(comparison.Operator)} @p{plan.Parameters.Count - 1}", key);
            }

            var fragment = comparison.Aggregate is { } aggregate
                ? AggregateSql(aggregate, comparison.Member)
                : _dialect.Quote((_configuration.ColumnFor(comparison.Member!)
                                  ?? throw new NotSupportedException(
                                      $"'{typeof(TEntity).Name}' has no mapped member '{comparison.Member}' in HAVING.")).Name);

            if (comparison.Value is null)
            {
                return comparison.Operator switch
                {
                    ComparisonOperator.Equal => $"{fragment} IS NULL",
                    ComparisonOperator.NotEqual => $"{fragment} IS NOT NULL",
                    _ => throw new NotSupportedException("Only == null and != null compare a group value against null."),
                };
            }

            var (asked, value) = _dialect.Reached(comparison.Operator, comparison.Value);
            plan.Parameters.Add(_dialect.Compared(value));
            return Answered($"{fragment} {ComparisonToken(asked)} @p{plan.Parameters.Count - 1}", fragment);
        }

        // A group always has a row, so only a member that can be null makes a key or an aggregate of it null. A count and a
        // sum are numbers whatever the rows hold.
        bool CanBeNull(GroupComparison comparison) =>
            comparison.Aggregate is not (GroupAggregate.Count or GroupAggregate.Sum) && SqlNulls.CanBeNull(_configuration.ColumnFor(comparison.Member!)!);

        static string ComparisonToken(ComparisonOperator op) => op switch
        {
            ComparisonOperator.Equal => "=",
            ComparisonOperator.NotEqual => "<>",
            ComparisonOperator.GreaterThan => ">",
            ComparisonOperator.GreaterThanOrEqual => ">=",
            ComparisonOperator.LessThan => "<",
            _ => "<=",
        };
    }

    /// <summary>
    ///     Builds the row projector for a grouped SELECT laid out as key columns first, aggregates after, in
    ///     binding order — reading each slot into the result member's type.
    /// </summary>
    private static Func<DbDataReader, TResult> GroupProjector<TGroup, TResult>(GroupQuery group)
    {
        var projector = new RelationalProjector<TResult>(
            group.Bindings.Select(binding => binding.Target).ToList(), group.ConstructorProjection);
        var keyConstructor = group.Key is [{ Name: not null }, ..] ? typeof(TGroup).GetConstructors().Single() : null;
        var aggregateOrdinals = new Dictionary<GroupBinding, int>();
        foreach (var binding in group.Bindings.OfType<GroupAggregateBinding>())
        {
            aggregateOrdinals.Add(binding, group.Key.Count + aggregateOrdinals.Count);
        }

        return reader =>
        {
            var keyValues = new object?[group.Key.Count];
            for (var ordinal = 0; ordinal < keyValues.Length; ordinal++)
            {
                keyValues[ordinal] = reader.IsDBNull(ordinal) ? null : RelationalMaterializer.Read(reader, ordinal);
            }

            var values = new object?[group.Bindings.Count];
            for (var index = 0; index < values.Length; index++)
            {
                values[index] = group.Bindings[index] switch
                {
                    GroupKeyBinding { KeyName: null } when keyConstructor is null =>
                        RelationalMaterializer.ChangeValue(keyValues[0], typeof(TGroup)),
                    GroupKeyBinding { KeyName: null } => keyConstructor.Invoke(keyConstructor.GetParameters()
                        .Select((parameter, position) => RelationalMaterializer.ChangeValue(keyValues[position], parameter.ParameterType))
                        .ToArray()),
                    GroupKeyBinding named => RelationalMaterializer.ChangeValue(
                        keyValues[KeyIndex(group.Key, named.KeyName!)], projector.TargetType(index)),
                    GroupAggregateBinding aggregate => RelationalMaterializer.ChangeValue(
                        reader.IsDBNull(aggregateOrdinals[aggregate])
                            ? null
                            : aggregate.Projected(RelationalMaterializer.Read(reader, aggregateOrdinals[aggregate])),
                        projector.TargetType(index)),
                    var unknown => throw new NotSupportedException($"Unknown group binding '{unknown.GetType().Name}'."),
                };
            }

            return projector.Create(values);
        };

        static int KeyIndex(IReadOnlyList<GroupKeyMember> key, string name)
        {
            for (var index = 0; index < key.Count; index++)
            {
                if (string.Equals(key[index].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return index;
                }
            }

            throw new NotSupportedException($"The key has no member '{name}'.");
        }
    }

    // ---------------------------------------------------------------- continuation paging (keyset)

    /// <inheritdoc />
    /// <remarks>Pages by keyset over the key column: <c>key &gt; last ORDER BY key LIMIT n</c> — deep pages cost an index seek.</remarks>
    public async Task<ContinuedResult<TEntity>> GetPageAsync(int pageSize, string? continuationToken = null,
        QueryOptions<TEntity>? options = null, CancellationToken cancellationToken = default)
    {
        if (pageSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "The page size must be at least 1.");
        }

        if (options is { Sortings.Count: > 0 })
        {
            throw new NotSupportedException(
                "Keyset paging orders by the key; custom sortings are not supported — use GetPagedAsync, or sort each page client-side.");
        }

        ReadShapes.RefuseRowWindow(options, "GetPageAsync");

        if (_configuration.HasCompositeKey)
        {
            throw new NotSupportedException(
                $"Keyset paging does not span '{typeof(TEntity).Name}''s composite key yet; use GetPagedAsync (offset paging) instead.");
        }

        var extra = continuationToken is null ? null : KeyAfter(ReadToken(continuationToken));
        if (Composed(options, null) is { } composed && (composed.HasClientSteps || composed.Translation.Level.Orderings.Count > 0))
        {
            throw new NotSupportedException(
                "Keyset paging orders by the key and runs on the store; a customization that orders the read, or that the store " +
                "cannot run whole, is not supported. Use GetPagedAsync, or sort each page client-side.");
        }

        var items = await SelectAsync(options, pageSize, null, true, cancellationToken, continued: extra).ConfigureAwait(false);
        var token = items.Count < pageSize ? null : WriteToken(_configuration.Key.Property.GetValue(items[^1]));
        return new ContinuedResult<TEntity>(items, token);
    }

    // ---------------------------------------------------------------- streaming

    /// <inheritdoc />
    public async IAsyncEnumerable<TEntity> GetStreamAsync(QueryOptions<TEntity>? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (options is { IncludePaths.Count: > 0 })
        {
            throw new NotSupportedException("Include does not compose with streaming yet; use GetAllAsync or page explicitly.");
        }

        ReadShapes.RefuseRowWindow(options, "GetStreamAsync");
        var plan = GatedPlan(options, null);
        if (plan.ClientSteps is ComposedRead<TEntity> composed)
        {
            // Its last steps need every row before they answer the first.
            foreach (var row in await FinishedAsync(composed, cancellationToken).ConfigureAwait(false))
            {
                yield return row;
            }

            yield break;
        }

        var residuals = Compile(plan.Residual);
        var selected = _configuration.Columns;
        var sql = SelectSql(selected, plan, options, false, null, null);

        await using var command = await UnitOfWork.CommandAsync(sql, plan.Parameters, cancellationToken).ConfigureAwait(false);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var entity = RelationalMaterializer.Materialize<TEntity>(reader, selected);
            if (residuals.Count == 0 || residuals.All(residual => residual(entity)))
            {
                yield return entity;
            }
        }
    }

    // ---------------------------------------------------------------- explain

    /// <inheritdoc />
    public QueryPlan Explain(QueryOptions<TEntity>? options = null)
    {
        var notes = new List<string>();
        var global = GlobalFilter(options);
        if (global is not null)
        {
            notes.Add("A global query filter is ANDed into this query; IgnoringQueryFilters() opts out.");
        }

        if (options is { IncludePaths.Count: > 0 })
        {
            notes.Add($"Each include ({string.Join(", ", options.IncludePaths)}) runs as one follow-up IN query" +
                      (options.IgnoreQueryFilters ? "." : ", the related entity's global query filter ANDed into it."));
        }

        if (options is { IncludeShapes.Count: > 0 })
        {
            notes.Add($"Shaped includes ({string.Join(", ", options.IncludeShapes.Keys)}) carry their filter in the follow-up WHERE and " +
                      "their order in its ORDER BY; a skip or a limit per parent ranks the rows with ROW_NUMBER() OVER (PARTITION BY the foreign key).");
        }

        if (options is { TakeCount: 0 })
        {
            notes.Add("Take(0) returns no row, and the read runs no query.");
        }
        else if (options is { SkipCount: not null } or { TakeCount: not null })
        {
            notes.Add("Skip/Take render as the dialect's LIMIT/OFFSET (a skip alone as its bare offset); no count runs.");
        }

        var composed = Composed(options, null);
        var plan = composed?.Plan() ?? RelationalSql.Plan(_dialect, _configuration, options, null, global, UnitOfWork.Relations);
        notes.AddRange(composed?.Notes() ?? []);
        foreach (var relation in RelationalSql.Relations(options, null, global, UnitOfWork.Relations))
        {
            notes.Add($"'{relation.Text}' runs as a correlated {(relation.Negated ? "NOT EXISTS" : "EXISTS")} over " +
                      $"\"{UnitOfWork.Model.For(relation.Navigation.Target).TableName}\", its rows matched by " +
                      $"{relation.Navigation.Target.Name}.{relation.Navigation.TargetKey.Name} = " +
                      $"{relation.Navigation.Owner.Name}.{relation.Navigation.OwnerKey.Name}.");
        }

        foreach (var sort in (options?.Sortings ?? []).Where(sort => sort is not null && !IsUnordered(sort.KeySelector)))
        {
            switch (SortKey.Read(sort.KeySelector, UnitOfWork.Relations.Values))
            {
                case RelatedValue key:
                    notes.Add($"The sort by '{key.Member.Text}' reads the related row's member in a correlated subquery, by its key.");
                    break;
                case { } key when SqlSortKey.IsComputed(key):
                    notes.Add($"The sort by '{sort.KeySelector.Body}' is computed for each row, so no index of a member serves it: a page of a large " +
                              "table sorts the whole of it. A stored column of the same value, with an index, would.");
                    break;
            }
        }

        var sql = SelectSql(_configuration.Columns, plan, options, false, null, null);

        if (!plan.IsNative)
        {
            if (!RelationalQueryOptionsExtensions.IsClientEvaluationOptedIn(options))
            {
                notes.Add($"Requires .AllowClientEvaluation(): part of the {(plan.Residual.Count > 0 ? "filter" : "read")} cannot be expressed in SQL and runs client-side.");
            }

            if (plan.Residual.Count > 0)
            {
                notes.Add("Rows are fetched without LIMIT/OFFSET and filtered client-side; paging applies after the residual.");
            }
        }

        notes.Add("Partition scoping does not apply to a relational store.");

        return new QueryPlan(
            _dialect.System,
            sql,
            plan.Parameters,
            plan.IsNative ? null : composed?.ClientText ?? plan.ResidualText,
            serverSideFiltering: false,
            clientEvaluation: !plan.IsNative,
            partitionScoped: false,
            notes);
    }

    // ---------------------------------------------------------------- distinct values

    /// <inheritdoc />
    /// <remarks>
    ///     Renders a <c>SELECT DISTINCT</c> of the selected columns under the read's <c>WHERE</c>: the database
    ///     deduplicates and only the distinct values travel. A filter with a client-side residual (behind
    ///     <c>.AllowClientEvaluation()</c>) fetches the selected and the residual's columns and deduplicates them in memory.
    /// </remarks>
    public async Task<IReadOnlyList<TResult>> GetDistinctAsync<TResult>(Expression<Func<TEntity, TResult>> selector,
        Expression<Func<TEntity, bool>>? filter = null, QueryOptions<TEntity>? options = null,
        CancellationToken cancellationToken = default)
    {
        NotNull(selector);
        ReadShapes.RefuseForDistinct(options);
        ReadShapes.RefuseRowLocks(options, "a distinct read");
        var members = EntityReads.Members(selector) ?? throw new NotSupportedException(DistinctMembersOnly);
        var plan = GatedPlan(options, filter);

        if (!plan.IsNative)
        {
            var rows = await SelectAsync(options, null, null, false, cancellationToken, filter, members).ConfigureAwait(false);
            return rows.Select(selector.Compile()).Distinct().ToList();
        }

        var selected = SelectedColumns(members, plan);
        var projector = RelationalMapCompiler.GetOrCompile(selector, selected)
                        ?? throw new NotSupportedException(DistinctMembersOnly);
        var sql = $"SELECT DISTINCT {_dialect.Selected(selected)}"
                  + $" FROM {From(plan)}"
                  + (plan.Where.Length > 0 ? $" WHERE {plan.Where}" : string.Empty);

        return await UnitOfWork.RetryAsync<IReadOnlyList<TResult>>(write: false, async _ =>
        {
            await using var command = await UnitOfWork.CommandAsync(sql, plan.Parameters, cancellationToken).ConfigureAwait(false);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var values = new List<TResult>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                values.Add(projector(reader));
            }

            return values;
        }, cancellationToken).ConfigureAwait(false);
    }

    private const string DistinctMembersOnly =
        "GetDistinctAsync selects mapped members: one (x => x.Repository), or several (x => new { x.Repository, x.IssueNumber }). " +
        "Compute over the values after reading them.";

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

    /// <summary>An entity read that honours the options' <c>Skip</c>/<c>Take</c> within the read's own limit.</summary>
    private Task<List<TEntity>> SelectWindowAsync(QueryOptions<TEntity>? options, int? limit, CancellationToken cancellationToken,
        Expression<Func<TEntity, bool>>? extraFilter = null)
    {
        var (offset, effective) = ReadShapes.Window(options, limit);
        return SelectAsync(options, effective, offset, false, cancellationToken, extraFilter);
    }

    internal Task<List<TEntity>> SelectAsync(QueryOptions<TEntity>? options, int? limit, int? offset,
        bool orderByKeyWhenUnsorted, CancellationToken cancellationToken,
        Expression<Func<TEntity, bool>>? extraFilter = null, IReadOnlyCollection<string>? mapColumns = null,
        Expression<Func<TEntity, bool>>? continued = null) =>
        // The read funnel runs whole under the transient-retry policy (a no-op unless one is registered).
        UnitOfWork.RetryAsync(write: false,
            _ => SelectCoreAsync(options, limit, offset, orderByKeyWhenUnsorted, cancellationToken, extraFilter, mapColumns, continued),
            cancellationToken);

    /// <summary>
    ///     A mapped read: projects straight off the reader when the map's member accesses are plain selected
    ///     columns and nothing is residual (one materialization pass); otherwise falls back to fetching the
    ///     narrowed entity columns and running the compiled map in memory — same results either way.
    /// </summary>
    private async Task<List<TResult>> SelectMappedAsync<TResult>(Expression<Func<TEntity, TResult>> map,
        QueryOptions<TEntity>? options, int? limit, int? offset, bool orderByKeyWhenUnsorted,
        CancellationToken cancellationToken)
    {
        // What the map reads of other tables, the database reads: a relation's count, a member of a referenced row. A map
        // that takes the entity whole takes it with what the includes load, and reads those from it.
        var mapColumns = EntityReads.Members(map);
        Func<string, bool>? loaded = mapColumns is null && options is { IncludePaths.Count: > 0 }
            ? path => options.IncludePaths.Any(include => Loads(include, path))
            : null;
        var counted = RelationCountInterpreter.Interpret(map, property => loaded?.Invoke(property.Name) is not true && IsRelation(property));
        var related = RelatedMembers.Extract(counted?.Projection.Body ?? map.Body, map.Parameters[0], UnitOfWork.Relations.Crossed, loaded);
        if (counted is not null || related is not null)
        {
            var counts = counted?.Projection.Parameters[1] ?? Expression.Parameter(typeof(long[]), "counts");
            var body = related?.Body ?? counted!.Projection.Body;
            var values = related?.Values ?? Expression.Parameter(typeof(object[]), "related");
            var project = Expression.Lambda<Func<TEntity, long[], object?[], TResult>>(body, map.Parameters[0], counts, values).Compile();
            var members = mapColumns is null ? null : EntityReads.Members(body, map.Parameters[0]);
            return await SelectAcrossAsync(counted?.Counts ?? [], related?.Members ?? [], members, project, options, limit, offset, orderByKeyWhenUnsorted, cancellationToken).ConfigureAwait(false);
        }

        if (mapColumns is not null && options is not { IncludePaths.Count: > 0 })
        {
            var plan = GatedPlan(options, null);
            if (plan.IsNative)
            {
                var selected = SelectedColumns(mapColumns, plan);
                if (RelationalMapCompiler.GetOrCompile(map, selected) is { } projector)
                {
                    if (limit == 0)
                    {
                        return [];
                    }

                    return await UnitOfWork.RetryAsync(write: false, async _ =>
                    {
                        using var activity = DataActivitySource.Instance.StartActivity($"{_dialect.System}.select", ActivityKind.Client);
                        activity?.SetTag("db.system", _dialect.System);
                        activity?.SetTag("equantic.client_evaluation", false);

                        var sql = SelectSql(selected, plan, options, orderByKeyWhenUnsorted || offset is not null,
                            limit, offset);
                        await using var command = await UnitOfWork.CommandAsync(sql, plan.Parameters, cancellationToken).ConfigureAwait(false);
                        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                        var results = new List<TResult>();
                        await using (reader.ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                results.Add(projector(reader));
                            }
                        }

                        return results;
                    }, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var entities = await SelectAsync(options, limit, offset, orderByKeyWhenUnsorted, cancellationToken, null, mapColumns)
            .ConfigureAwait(false);
        return entities.Select(map.Compile()).ToList();
    }

    /// <summary>Whether an include loads the navigation at a path: its own, or one it goes through (<c>Customer</c> for <c>Customer.Country</c>).</summary>
    private static bool Loads(string include, string path) =>
        include.Trim() is var loads && loads.StartsWith(path, StringComparison.OrdinalIgnoreCase)
                                    && (loads.Length == path.Length || loads[path.Length] == '.');

    /// <summary>Whether a member is a collection of entities the model maps (a navigation the database can count).</summary>
    private bool IsRelation(System.Reflection.PropertyInfo property) =>
        _configuration.ColumnFor(property.Name) is null
        && RelationCountInterpreter.ElementType(property.PropertyType) is { } element
        && UnitOfWork.Model.Configurations.ContainsKey(element);

    /// <summary>
    ///     A mapped read that reads other tables, in one statement: after the entity's columns the map reads, a correlated
    ///     <c>(SELECT COUNT(*) FROM related WHERE related.fk = parent.key AND filter)</c> for each relation counted, and a
    ///     <c>(SELECT related.member FROM related WHERE related.key = parent.fk)</c> for each member of a referenced row.
    ///     The map runs over the row and what the database returned beside it. With no <paramref name="members" /> the map takes
    ///     the entity whole, and the includes load what they name on it first.
    /// </summary>
    private async Task<List<TResult>> SelectAcrossAsync<TResult>(IReadOnlyList<RelationCount> counted, IReadOnlyList<RelatedMember> related,
        IReadOnlyCollection<string>? members, Func<TEntity, long[], object?[], TResult> project, QueryOptions<TEntity>? options,
        int? limit, int? offset, bool orderByKeyWhenUnsorted, CancellationToken cancellationToken)
    {
        if (options is { IncludePaths.Count: > 0 } && members is not null)
        {
            throw new NotSupportedException(
                "Include applies to entity reads; project after including, or drop the includes from the mapped read.");
        }

        if (counted.Count > 0 && _configuration.HasCompositeKey)
        {
            throw new NotSupportedException(
                $"'{typeof(TEntity).Name}' has a composite key, which a related entity's single foreign key cannot address; " +
                "count the related entities with a read of their own.");
        }

        if (limit == 0)
        {
            GatedPlan(options, null);
            return [];
        }

        return await UnitOfWork.RetryAsync(write: false, async _ =>
        {
            var plan = GatedPlan(options, null);
            if (plan.ClientSteps is not null)
            {
                throw new NotSupportedException(
                    "A projection that reads related rows runs on the store, and this customization ends in memory; read the entities " +
                    "with Include and project them, or make the customization's steps ones the store can run.");
            }

            var residuals = Compile(plan.Residual);
            var selected = SelectedColumns(members, plan);
            var table = _dialect.Quote(_configuration.TableName);
            var ignoreFilters = options is { IgnoreQueryFilters: true };
            var relations = UnitOfWork.RelationsRead(ignoreFilters);
            var columns = related.Select(relations.Column).ToList();
            var subqueries = counted.Select((count, index) => CountSql(count, index, table, ignoreFilters, plan.Parameters))
                .Concat(related.Select(member => relations.Value(_dialect, _configuration, member, plan.Parameters, (column, value) => _dialect.Selected(value, column.StoredType))))
                // Each under a name of its own: PostgreSQL calls a subquery by the column it selects, which an ORDER BY of the
                // entity's column of that name would then find twice.
                .Select((subquery, index) => $"{subquery} AS {_dialect.Quote("eq_value" + index)}")
                .ToList();

            var push = residuals.Count == 0;
            var sql = SelectSql(selected, plan, options, orderByKeyWhenUnsorted || offset is not null,
                push ? limit : null, push ? offset : null, subqueries);

            await using var command = await UnitOfWork.CommandAsync(sql, plan.Parameters, cancellationToken).ConfigureAwait(false);
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            var rows = new List<(TEntity Entity, long[] Counts, object?[] Related)>();
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var entity = RelationalMaterializer.Materialize<TEntity>(reader, selected);
                    if (residuals.Count > 0 && !residuals.All(residual => residual(entity)))
                    {
                        continue;
                    }

                    var counts = new long[counted.Count];
                    for (var index = 0; index < counts.Length; index++)
                    {
                        counts[index] = Convert.ToInt64(reader.GetValue(selected.Count + index));
                    }

                    // Each value in its member's own type, which is what the map unboxes it to. A null test reads the key as
                    // it is: a missing row has none, where its type's default would pass for one.
                    var values = new object?[columns.Count];
                    for (var index = 0; index < values.Length; index++)
                    {
                        var ordinal = selected.Count + counts.Length + index;
                        values[index] = reader.IsDBNull(ordinal)
                            ? null
                            : RelationalMaterializer.Cell(columns[index], RelationalMaterializer.Read(reader, ordinal),
                                columns[index].Property.PropertyType);
                    }

                    rows.Add((entity, counts, values));
                }
            }

            IEnumerable<(TEntity Entity, long[] Counts, object?[] Related)> window = rows;
            if (!push)
            {
                window = offset is { } skip ? window.Skip(skip) : window;
                window = limit is { } take ? window.Take(take) : window;
            }

            var kept = window.ToList();
            if (options is { IncludePaths.Count: > 0 })
            {
                await RelationalInclude.ApplyAsync(UnitOfWork, kept.Select(row => row.Entity).ToList(), options, cancellationToken)
                    .ConfigureAwait(false);
            }

            return kept.Select(row => project(row.Entity, row.Counts, row.Related)).ToList();
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     A relation's count: the related rows the count's filter keeps, of those a read of that entity would return (its
    ///     global filter applies, unless the read ignores them).
    /// </summary>
    private string CountSql(RelationCount count, int index, string parentTable, bool ignoreFilters, List<object?> parameters)
    {
        var (element, _, foreignKey) = RelationalInclude.Collection(UnitOfWork.Model, typeof(TEntity), count.Navigation, count.ElementType);
        var alias = _dialect.Quote("eq_count" + index);
        var where = $"{alias}.{_dialect.Quote(foreignKey.Name)} = {parentTable}.{_dialect.Quote(_configuration.Key.Name)}";
        var relations = UnitOfWork.Relations;
        if (count.ReadsOwner)
        {
            where += " AND " + SqlFilterRenderer.Beside(_dialect, count.Predicate!, element, alias, [(parentTable, _configuration)], parameters, relations);
        }

        if (RelationalRelations.And(count.ReadsOwner ? null : count.Predicate, ignoreFilters ? null : relations.Scope(element.EntityType)) is { } condition)
        {
            // The filter reads the related rows, qualified by the subquery's alias, and a test it makes across the related
            // entity's own relations (s.Logs.Any(), s.Runner.Name == v) is a correlated EXISTS on that alias, as in a filter.
            var marked = RelationPredicates.Mark(PredicateNormalizer.Normalize(condition), relations.Navigation);
            where += " AND " + SqlFilterRenderer.Render(_dialect, element, FilterInterpreter.Interpret(marked), parameters, relations, alias);
        }

        return $"(SELECT COUNT(*) FROM {_dialect.Quote(element.TableName)} {alias} WHERE {where})";
    }

    private async Task<List<TEntity>> SelectCoreAsync(QueryOptions<TEntity>? options, int? limit, int? offset,
        bool orderByKeyWhenUnsorted, CancellationToken cancellationToken,
        Expression<Func<TEntity, bool>>? extraFilter = null, IReadOnlyCollection<string>? mapColumns = null,
        Expression<Func<TEntity, bool>>? continued = null)
    {
        var plan = GatedPlan(options, extraFilter);
        if (continued is not null)
        {
            // The page goes on over what the read returns, so its key is compared outside a customization, not under it.
            var after = RelationalSql.Where(_dialect, _configuration, continued, null, plan.Parameters, UnitOfWork.Relations);
            plan = plan with { Where = plan.Where.Length > 0 ? $"{plan.Where} AND {after}" : after };
        }

        if (limit == 0)
        {
            // A limit of zero rows has its answer already: the store is not asked (SQL Server refuses FETCH NEXT 0).
            return [];
        }

        if (plan.ClientSteps is ComposedRead<TEntity> composed)
        {
            var finished = await FinishedAsync(composed, cancellationToken).ConfigureAwait(false);
            return await IncludedAsync(Window(finished, limit, offset), options, mapColumns, cancellationToken).ConfigureAwait(false);
        }

        var residuals = Compile(plan.Residual);
        var selected = SelectedColumns(mapColumns, plan);

        using var activity = DataActivitySource.Instance.StartActivity($"{_dialect.System}.select", ActivityKind.Client);
        if (activity is not null)
        {
            activity.SetTag("db.system", _dialect.System);
            activity.SetTag("equantic.client_evaluation", residuals.Count > 0);
        }

        if (residuals.Count > 0)
        {
            // The gate engaged: the opt-in allowed it, and the logs/metrics make it operable in production.
            DataMetrics.ClientEvaluations.Add(1, new KeyValuePair<string, object?>("db.system", _dialect.System));
            Microsoft.Extensions.Logging.LoggerExtensions.Log(UnitOfWork.CommandLogger,
                Microsoft.Extensions.Logging.LogLevel.Warning, DataEvents.ClientEvaluation,
                "Client evaluation engaged for '{Entity}': {Residual}", typeof(TEntity).Name, plan.ResidualText);
        }

        // LIMIT/OFFSET would cut/shift rows before the residual filter sees them, so they only push when nothing is residual.
        var push = residuals.Count == 0;
        var sql = SelectSql(selected, plan, options, orderByKeyWhenUnsorted || offset is not null,
            push ? limit : null, push ? offset : null);

        await using var command = await UnitOfWork.CommandAsync(sql, plan.Parameters, cancellationToken).ConfigureAwait(false);
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        // The reader must close before the include loader issues follow-up commands on the same connection.
        var entities = new List<TEntity>();
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var entity = RelationalMaterializer.Materialize<TEntity>(reader, selected);
                if (residuals.Count == 0 || residuals.All(residual => residual(entity)))
                {
                    entities.Add(entity);
                    if (push && limit is { } take && entities.Count >= take)
                    {
                        break;
                    }
                }
            }
        }

        return await IncludedAsync(push ? entities : Window(entities, limit, offset), options, mapColumns, cancellationToken)
            .ConfigureAwait(false);
    }

    private static List<TEntity> Window(List<TEntity> rows, int? limit, int? offset)
    {
        IEnumerable<TEntity> sliced = rows;
        if (offset is { } skip)
        {
            sliced = sliced.Skip(skip);
        }

        if (limit is { } take)
        {
            sliced = sliced.Take(take);
        }

        return sliced.ToList();
    }

    /// <summary>
    ///     The rows of a customized read whose last steps run in memory: the statement as far as the store takes it, then the
    ///     rest over its rows. A set one of those steps tests is read the same way, whole.
    /// </summary>
    private async Task<List<TEntity>> FinishedAsync(ComposedRead<TEntity> composed, CancellationToken cancellationToken)
    {
        DataMetrics.ClientEvaluations.Add(1, new KeyValuePair<string, object?>("db.system", _dialect.System));
        Microsoft.Extensions.Logging.LoggerExtensions.Log(UnitOfWork.CommandLogger,
            Microsoft.Extensions.Logging.LogLevel.Warning, DataEvents.ClientEvaluation,
            "Client evaluation engaged for '{Entity}': {Residual}", typeof(TEntity).Name, composed.ClientText);

        var plan = composed.Plan();
        var residuals = Compile(plan.Residual);
        var columns = _configuration.Columns;
        var rows = new List<TEntity>();
        await using (var command = await UnitOfWork.CommandAsync(SelectSql(columns, plan, null, false, null, null), plan.Parameters,
                         cancellationToken).ConfigureAwait(false))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var entity = RelationalMaterializer.Materialize<TEntity>(reader, columns);
                if (residuals.All(residual => residual(entity)))
                {
                    rows.Add(entity);
                }
            }
        }

        return await composed.FinishAsync(rows, set => FinishedAsync(set, cancellationToken)).ConfigureAwait(false);
    }

    private async Task<List<TEntity>> IncludedAsync(List<TEntity> entities, QueryOptions<TEntity>? options,
        IReadOnlyCollection<string>? mapColumns, CancellationToken cancellationToken)
    {
        if (options is { IncludePaths.Count: > 0 })
        {
            if (mapColumns is not null)
            {
                throw new NotSupportedException(
                    "Include applies to entity reads; project after including, or drop the includes from the mapped read.");
            }

            await RelationalInclude.ApplyAsync(UnitOfWork, entities, options, cancellationToken).ConfigureAwait(false);
        }

        return entities;
    }

    /// <summary>The read composed whole when its options carry a customization, or null: a plain read goes straight to its statement.</summary>
    /// <param name="options">The query options.</param>
    /// <param name="callFilter">The call's own filter.</param>
    /// <param name="ordered">Whether the order of the rows is part of what is read: a count has none to run.</param>
    private ComposedRead<TEntity>? Composed(QueryOptions<TEntity>? options, Expression<Func<TEntity, bool>>? callFilter, bool ordered = true)
    {
        var customized = ComposedRead<TEntity>.Applies(options);
        if (!customized && !(ordered && options is { Sortings.Count: > 0 } && options.Sortings.Any(sort => sort is not null && IsUnordered(sort.KeySelector))))
        {
            return null;
        }

        if (options!.LocksRows && !customized)
        {
            throw new NotSupportedException(
                "ForUpdate locks the rows its statement returns, and an order the database cannot compute reads them all to sort them in memory; " +
                "order by what the database computes, or claim the rows by key.");
        }

        if (options.LocksRows)
        {
            // Over a derived table PostgreSQL would refuse some shapes and MySQL would lock nothing, without a word; and the
            // rows of a read that ends in memory are chosen after the statement that could lock them.
            throw new NotSupportedException(
                "ForUpdate locks the rows of the table a read names, and a customization reads them through a query of its own; " +
                "put the customization's filter and order in the options, or claim the rows by key.");
        }

        return ComposedRead<TEntity>.Compose(_dialect, _configuration, options, GlobalFilter(options), callFilter,
            UnitOfWork.RelationsRead(options.IgnoreQueryFilters));
    }

    /// <summary>Whether the database cannot compute the key of an order, whose rows are then sorted in memory or not at all.</summary>
    private bool IsUnordered(LambdaExpression key)
    {
        if (key.Body is MemberExpression { Expression: ParameterExpression } member && _configuration.ColumnFor(member.Member.Name) is not null)
        {
            return false;
        }

        try
        {
            SqlSortKey.Render(_dialect, _configuration, key, UnitOfWork.Relations, []);
            return false;
        }
        catch (NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>What a plan's statement reads from: the table, or the customized read that stands for it under its name.</summary>
    private string From(RelationalSqlPlan plan) => plan.From ?? _dialect.Quote(_configuration.TableName);

    private RelationalSqlPlan GatedPlan(QueryOptions<TEntity>? options, Expression<Func<TEntity, bool>>? extraFilter, bool ordered = true)
    {
        if (Composed(options, extraFilter, ordered) is { } composed)
        {
            return composed.IsNative || RelationalQueryOptionsExtensions.IsClientEvaluationOptedIn(options)
                ? composed.Plan()
                : throw composed.Refusal();
        }

        var plan = RelationalSql.Plan(_dialect, _configuration, options, extraFilter, GlobalFilter(options), UnitOfWork.Relations);

        if (plan.Residual.Count > 0 && !RelationalQueryOptionsExtensions.IsClientEvaluationOptedIn(options))
        {
            throw new NotSupportedException(
                $"The clause(s) '{plan.ResidualText}' cannot be expressed in SQL; call .AllowClientEvaluation() to run them " +
                "client-side over the pushed-down rows, or restructure the filter.");
        }

        return plan;
    }

    private string SelectSql(IReadOnlyList<RelationalColumn> selected, RelationalSqlPlan plan, QueryOptions<TEntity>? options,
        bool orderByKeyWhenUnsorted, int? limit, int? offset, IReadOnlyList<string>? extraColumns = null)
    {
        var parameters = plan.Parameters;
        // A locking read holds its rows until the explicit transaction ends; without one, the lock would end with the
        // statement and claim nothing.
        var locking = options is { LocksRows: true };
        if (locking && !UnitOfWork.InExplicitTransaction)
        {
            throw new InvalidOperationException(
                "A read with ForUpdate locks its rows until the transaction ends: begin one with BeginTransactionAsync first.");
        }

        var sql = $"SELECT {string.Join(", ", selected.Select(_dialect.Selected).Concat(extraColumns ?? []))}"
                  + $" FROM {From(plan)}"
                  + (locking ? _dialect.RowLockTableHint(options!.SkipsLockedRows) : string.Empty);
        if (plan.Where.Length > 0)
        {
            sql += $" WHERE {plan.Where}";
        }

        // A dialect whose paging syntax demands an ORDER BY (OFFSET/FETCH) gets a deterministic key order.
        sql += OrderBy(options, orderByKeyWhenUnsorted || ((limit is not null || offset is not null) && _dialect.RequiresOrderByForLimit),
            plan);

        var lockClause = locking ? _dialect.RowLockClause(options!.SkipsLockedRows) : string.Empty;
        if (limit is not null)
        {
            parameters.Add(limit);
            var limitParameter = "@p" + (parameters.Count - 1);
            string? offsetParameter = null;
            if (offset is not null)
            {
                parameters.Add(offset);
                offsetParameter = "@p" + (parameters.Count - 1);
            }

            sql += " " + _dialect.LimitClause(limitParameter, offsetParameter);
        }
        else if (offset is not null)
        {
            // A skip without a take: every row after the offset.
            parameters.Add(offset);
            sql += " " + _dialect.OffsetClause("@p" + (parameters.Count - 1));
        }

        return sql + lockClause;
    }

    private string OrderBy(QueryOptions<TEntity>? options, bool orderByKeyWhenUnsorted, RelationalSqlPlan plan)
    {
        // A customized read has its own order, the options' sortings already in it: a derived table does not keep one.
        if (plan.Order is { Length: > 0 } composed)
        {
            return " ORDER BY " + composed;
        }

        if (plan.Order is null && options?.Sortings is { Count: > 0 } sortings)
        {
            var relations = UnitOfWork.RelationsRead(options.IgnoreQueryFilters);
            var parts = new List<string>(sortings.Count);
            foreach (var sort in sortings.Where(sort => sort is not null))
            {
                // A key that is one for every row orders nothing.
                if (SqlSortKey.Render(_dialect, _configuration, sort.KeySelector, relations, plan.Parameters) is { } key)
                {
                    parts.Add(_dialect.OrderTerm(key, sort.Direction == SortDirection.Descending, options.NullsOrderOf(sort)));
                }
            }

            if (parts.Count > 0)
            {
                return " ORDER BY " + string.Join(", ", parts);
            }
        }

        return orderByKeyWhenUnsorted
            ? " ORDER BY " + string.Join(", ", _configuration.Keys.Select(key => _dialect.Quote(key.Name)))
            : string.Empty;
    }

    private async Task<TSum> SumCoreAsync<TSum>(LambdaExpression selector, QueryOptions<TEntity>? options,
        CancellationToken cancellationToken, Func<List<TEntity>, TSum> clientSum)
    {
        ReadShapes.RefuseRowWindow(options, "SumAsync");
        ReadShapes.RefuseRowLocks(options, "SumAsync");

        var column = SumColumn(selector);
        if (LabelEnumOf(column) is { } labels)
        {
            throw EnumOrder.ArithmeticRefusal(labels, "SumAsync");
        }

        if (column is not null)
        {
            var plan = GatedPlan(options, null, ordered: false);
            if (plan.IsNative)
            {
                var sql = $"SELECT {_dialect.Selected(Sum(column, selector.Body.Type), selector.Body.Type)} FROM {From(plan)}"
                          + (plan.Where.Length > 0 ? $" WHERE {plan.Where}" : string.Empty);
                return await ScalarAsync(sql, plan.Parameters, Summed<TSum>, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (await ComputedAsync(selector, options, value => _dialect.Sum(value, selector.Body.Type), Summed<TSum>, cancellationToken).ConfigureAwait(false)
                 is { Answered: true } answer)
        {
            return answer.Value;
        }

        return clientSum(await SelectAsync(options, null, null, false, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    ///     The sum of a column, added in the type the selector casts it to when the column's own could overflow or round (a
    ///     decimal does neither).
    /// </summary>
    private string Sum(RelationalColumn column, Type sum)
    {
        var from = Nullable.GetUnderlyingType(column.Property.PropertyType) ?? column.Property.PropertyType;
        var to = Nullable.GetUnderlyingType(sum) ?? sum;
        var value = _dialect.Quote(column.Name);
        return from == to || from == typeof(decimal) || !ValueInterpreter.IsNumber(from)
            ? _dialect.Sum(value, from)
            : _dialect.Sum(_dialect.Widened(value, from, to), to);
    }

    /// <summary>Refuses to compute in memory with a relation the read does not include.</summary>
    private void RefuseUnloaded(QueryOptions<TEntity>? options, LambdaExpression computed) =>
        StoreRules.RefuseUnloaded(computed, UnitOfWork.Relations.Crossed,
            member => options?.IncludePaths.Any(path => path.Split('.').Contains(member, StringComparer.OrdinalIgnoreCase)) == true);

    private static TSum Summed<TSum>(object result) =>
        (TSum)Convert.ChangeType(result, Nullable.GetUnderlyingType(typeof(TSum)) ?? typeof(TSum));

    /// <summary>
    ///     An aggregate over a computation (<c>line =&gt; line.Price * line.Quantity</c>), which the database makes when it is
    ///     arithmetic over mapped numbers and constants. Anything else needs every row, so it goes through the gate: a sum that
    ///     read the table without saying so was how this used to answer.
    /// </summary>
    private async Task<(bool Answered, TResult Value)> ComputedAsync<TResult>(LambdaExpression selector, QueryOptions<TEntity>? options,
        Func<string, string> aggregate, Func<object, TResult> convert, CancellationToken cancellationToken)
    {
        RefuseUnloaded(options, selector);
        var plan = GatedPlan(options, null, ordered: false);
        if (!plan.IsNative)
        {
            return (false, default!);
        }

        string value;
        try
        {
            value = SqlValueRenderer.Render(_dialect, _configuration, ValueInterpreter.Interpret(selector), plan.Parameters);
        }
        catch (NotSupportedException refusal)
        {
            RequireClientEvaluation(options, $"The selector '{selector.Body}' cannot be computed in SQL ({refusal.Message})");
            return (false, default!);
        }

        var rows = $" FROM {From(plan)}" + (plan.Where.Length > 0 ? $" WHERE {plan.Where}" : string.Empty);
        var sql = _dialect.Aggregates(value)
            ? $"SELECT {_dialect.Selected(aggregate(value), selector.Body.Type)}{rows}"
            : $"SELECT {_dialect.Selected(aggregate("v.n"), selector.Body.Type)} FROM (SELECT {value} AS n{rows}) AS v";
        return (true, await ScalarAsync(sql, plan.Parameters, convert, cancellationToken).ConfigureAwait(false));
    }

    private Task<TResult> ScalarAsync<TResult>(string sql, List<object?> parameters, Func<object, TResult> convert,
        CancellationToken cancellationToken) =>
        UnitOfWork.RetryAsync(write: false, async _ =>
        {
            await using var command = await UnitOfWork.CommandAsync(sql, parameters, cancellationToken).ConfigureAwait(false);
            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return result is null or DBNull ? default! : convert(result);
        }, cancellationToken);

    private bool TryRender(eQuantic.Linq.Expressions.Nodes.LambdaNode predicate, List<object?> parameters, out string sql)
    {
        try
        {
            return SqlFilterRenderer.TryRender(_dialect, _configuration, FilterInterpreter.Interpret(predicate), parameters, out sql,
                UnitOfWork.Relations);
        }
        catch (NotSupportedException)
        {
            sql = string.Empty;
            return false;
        }
    }

    /// <summary>Lets a read of every row through only behind <c>.AllowClientEvaluation()</c>.</summary>
    private static void RequireClientEvaluation(QueryOptions<TEntity>? options, string reason)
    {
        if (!RelationalQueryOptionsExtensions.IsClientEvaluationOptedIn(options))
        {
            throw new NotSupportedException(
                $"{reason}; call .AllowClientEvaluation() to run it client-side over the rows the read selects, or restructure it.");
        }
    }

    /// <summary>The column a selector reads, cast or not to a number that holds it, or null when it computes something.</summary>
    private RelationalColumn? SumColumn(LambdaExpression selector)
    {
        var body = selector.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary && !ValueInterpreter.Narrows(unary))
        {
            body = unary.Operand;
        }

        return body is MemberExpression { Expression: ParameterExpression } member
            ? _configuration.ColumnFor(member.Member.Name)
            : null;
    }

    /// <summary>The columns a projected SELECT must fetch: the map's columns plus the residual's; everything when unresolvable.</summary>
    private IReadOnlyList<RelationalColumn> SelectedColumns(IReadOnlyCollection<string>? mapColumns, RelationalSqlPlan plan)
    {
        if (mapColumns is null)
        {
            return _configuration.Columns;
        }

        var names = new HashSet<string>(mapColumns, StringComparer.OrdinalIgnoreCase);
        if (plan.Residual.Count > 0)
        {
            var residualColumns = EntityReads.Members(plan.Residual);
            if (residualColumns is null)
            {
                return _configuration.Columns;
            }

            names.UnionWith(residualColumns);
        }

        var selected = _configuration.Columns.Where(column => names.Contains(column.Property.Name)).ToList();
        return selected.Count > 0 ? selected : [_configuration.Key];
    }

    private Expression<Func<TEntity, bool>>? GlobalFilter(QueryOptions<TEntity>? options) =>
        options is { IgnoreQueryFilters: true } ? null : UnitOfWork.GlobalFilter<TEntity>();

    private Expression<Func<TEntity, bool>> IdPredicate(TKey id) =>
        _configuration.HasCompositeKey ? CompositeKeyPredicate(id) : KeyAfterOrEqual(id, ExpressionType.Equal);

    /// <summary>
    ///     The point-lookup predicate for a composite key: the id is a tuple whose items align with the declared
    ///     key columns, in order (<c>Key(x =&gt; new { x.A, x.B })</c> ↔ <c>GetAsync((a, b))</c>).
    /// </summary>
    private Expression<Func<TEntity, bool>> CompositeKeyPredicate(TKey id)
    {
        if (id is not System.Runtime.CompilerServices.ITuple tuple || tuple.Length != _configuration.Keys.Count)
        {
            throw new ArgumentException(
                $"'{typeof(TEntity).Name}' has a composite key of {_configuration.Keys.Count} columns; pass a tuple with " +
                $"one item per key column, in the declared order.", nameof(id));
        }

        var parameter = Expression.Parameter(typeof(TEntity), "e");
        Expression? body = null;
        for (var index = 0; index < _configuration.Keys.Count; index++)
        {
            var property = _configuration.Keys[index].Property;
            var equal = Expression.Equal(
                Expression.MakeMemberAccess(parameter, property),
                Expression.Constant(tuple[index], property.PropertyType));
            body = body is null ? equal : Expression.AndAlso(body, equal);
        }

        return Expression.Lambda<Func<TEntity, bool>>(body!, parameter);
    }

    private Expression<Func<TEntity, bool>> KeyAfter(object? key) => KeyAfterOrEqual(key, ExpressionType.GreaterThan);

    private Expression<Func<TEntity, bool>> KeyAfterOrEqual(object? key, ExpressionType comparison)
    {
        var property = _configuration.Key.Property;
        var parameter = Expression.Parameter(typeof(TEntity), "e");
        var member = Expression.MakeMemberAccess(parameter, property);
        var value = Expression.Constant(key, property.PropertyType);

        Expression body;
        try
        {
            body = Expression.MakeBinary(comparison, member, value);
        }
        catch (InvalidOperationException)
        {
            // string/Guid have no comparison operators; CompareTo folds to the same ordering server-side.
            var compare = Expression.Call(member, property.PropertyType.GetMethod(nameof(IComparable.CompareTo), [property.PropertyType])!, value);
            body = Expression.MakeBinary(comparison, compare, Expression.Constant(0));
        }

        return Expression.Lambda<Func<TEntity, bool>>(body, parameter);
    }

    private string WriteToken(object? key) => key switch
    {
        null => throw new InvalidOperationException($"'{typeof(TEntity).Name}' produced a null key; keyset paging needs one."),
        _ => System.Text.Json.JsonSerializer.Serialize(key, _configuration.Key.Property.PropertyType),
    };

    private object? ReadToken(string token) =>
        System.Text.Json.JsonSerializer.Deserialize(token, _configuration.Key.Property.PropertyType);

    private static List<Func<TEntity, bool>> Compile(IReadOnlyList<LambdaExpression> residual) =>
        residual.Select(PredicateNormalizer.CompileResidual<TEntity>).ToList();

    private static T NotNull<T>(T value) where T : class => value ?? throw new ArgumentNullException(typeof(T).Name);
}
