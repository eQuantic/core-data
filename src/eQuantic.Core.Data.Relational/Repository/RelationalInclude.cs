using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Diagnostics;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Relational.Translation;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.Extensions.Logging;

namespace eQuantic.Core.Data.Relational.Repository;

/// <summary>
///     Loads <c>QueryOptions.Include</c> navigation paths with <b>one follow-up IN query per path segment</b> —
///     no join explosion, no N+1. Two shapes are supported, resolved from the model's declared navigations
///     (<c>Reference(...)</c>/<c>Collection(...)</c> foreign-key overrides) or by convention:
///     <list type="bullet">
///         <item><b>reference</b> (<c>x =&gt; x.Customer</c>): the entity holds the foreign key
///         (<c>{Nav}Id</c> by convention), matched to the referenced entity's key.</item>
///         <item><b>collection</b> (<c>x =&gt; x.Items</c>): the elements hold the foreign key
///         (<c>{Entity}Id</c> by convention) back to the entity's key.</item>
///     </list>
///     A dotted path (<c>"Items.Product"</c>) loads level by level — each segment costs one query over the
///     previous segment's results. Both entity types must be registered in the <see cref="RelationalModel" />.
///     A shaped collection include (<c>Include(x =&gt; x.Steps, s =&gt; s.Where(…).OrderBy(…).Take(3))</c>) puts its
///     filter in the follow-up query's <c>WHERE</c> and its order in the <c>ORDER BY</c>; a skip or a limit per
///     parent ranks each parent's rows with <c>ROW_NUMBER() OVER (PARTITION BY fk ORDER BY …)</c>, so only the rows
///     each parent keeps travel. Keys past the dialect's parameter limit (2,100 on SQL Server) split the follow-up
///     query into as many statements as the limit needs.
///     <para>
///         An include loads the related rows a read of their entity would return: the entity's global filter goes in the
///         follow-up query's <c>WHERE</c>, before the ranks, and a part of it SQL cannot express asks for the read's
///         <c>.AllowClientEvaluation()</c>. A reference to a row the filter hides stays null. A read with
///         <c>.IgnoringQueryFilters()</c> loads every related row, at every level of a path.
///     </para>
/// </summary>
internal static class RelationalInclude
{
    private const BindingFlags Members = BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance;

    /// <summary>
    ///     The rows of a related entity the read may see: its global filter as the <c>WHERE</c> the database runs and the
    ///     values it binds, and the part SQL cannot express, run over the fetched rows.
    /// </summary>
    private sealed record VisibleRows(string Where, IReadOnlyList<object?> Parameters, Func<object, bool>? Keeps)
    {
        public static readonly VisibleRows All = new(string.Empty, [], null);

        /// <summary>The predicate ahead of the statement's own, which every statement has.</summary>
        public string Prefix => Where.Length == 0 ? string.Empty : Where + " AND ";
    }

    /// <summary>Loads the read's include paths into the materialized entities.</summary>
    public static async Task ApplyAsync<TEntity>(RelationalUnitOfWork unitOfWork, List<TEntity> entities,
        QueryOptions<TEntity> options, CancellationToken cancellationToken)
        where TEntity : class
    {
        if (entities.Count == 0)
        {
            return;
        }

        VisibleRows Visible(PropertyInfo navigation, RelationalEntityConfiguration related) => options.IgnoreQueryFilters
            ? VisibleRows.All
            : VisibleOf(unitOfWork, navigation, related, RelationalQueryOptionsExtensions.IsClientEvaluationOptedIn(options));

        // A shape orders by what the read sees of the rows its own refer to.
        var relations = unitOfWork.RelationsRead(options.IgnoreQueryFilters);
        foreach (var path in options.IncludePaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            IReadOnlyList<object> current = entities;
            var currentType = typeof(TEntity);
            var depth = 0;
            foreach (var segment in path.Split('.', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                // A shape belongs to a navigation of the read entity itself: the first segment of a path.
                var shape = depth++ == 0 && options.IncludeShapes.TryGetValue(segment, out var declared) ? declared : null;
                (current, currentType) = await ApplySegmentAsync(unitOfWork, current, currentType, segment, shape, Visible, relations, cancellationToken)
                    .ConfigureAwait(false);
                if (current.Count == 0)
                {
                    break;
                }
            }
        }
    }

    /// <summary>Loads one path segment into the current level's entities; returns the loaded targets for the next level.</summary>
    private static async Task<(IReadOnlyList<object> Targets, Type Type)> ApplySegmentAsync(
        RelationalUnitOfWork unitOfWork, IReadOnlyList<object> entities, Type entityType, string segment,
        IncludeShape? shape, Func<PropertyInfo, RelationalEntityConfiguration, VisibleRows> visible, RelationalRelations relations,
        CancellationToken cancellationToken)
    {
        var navigation = entityType.GetProperty(segment, Members)
                         ?? throw new NotSupportedException(
                             $"Cannot include '{segment}': '{entityType.Name}' has no such navigation property.");

        if (ElementType(navigation.PropertyType) is { } elementType)
        {
            return (await CollectionAsync(unitOfWork, entities, entityType, navigation, elementType, shape, visible, relations, cancellationToken)
                .ConfigureAwait(false), elementType);
        }

        if (shape is not null)
        {
            throw new NotSupportedException(
                $"Cannot shape the include '{segment}': a filter, an order or a limit applies to a collection, and it is a reference.");
        }

        return (await ReferenceAsync(unitOfWork, entities, entityType, navigation, visible, cancellationToken).ConfigureAwait(false),
            navigation.PropertyType);
    }

    /// <summary>What a read may see of the entity a navigation leads to, refused when SQL cannot say it and the read did not opt in.</summary>
    private static VisibleRows VisibleOf(RelationalUnitOfWork unitOfWork, PropertyInfo navigation,
        RelationalEntityConfiguration related, bool clientEvaluation) =>
        unitOfWork.GlobalFilter(related.EntityType) is null
            ? VisibleRows.All
            : (VisibleRows)typeof(RelationalInclude)
                .GetMethod(nameof(FilteredBy), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(related.EntityType)
                .Invoke(null, BindingFlags.DoNotWrapExceptions, null, [unitOfWork, navigation, related, clientEvaluation], null)!;

    private static VisibleRows FilteredBy<TRelated>(RelationalUnitOfWork unitOfWork, PropertyInfo navigation,
        RelationalEntityConfiguration related, bool clientEvaluation) where TRelated : class
    {
        var plan = RelationalSql.Plan(unitOfWork.Dialect, related, null, globalFilter: unitOfWork.GlobalFilter<TRelated>(),
            relations: unitOfWork.Relations);
        if (plan.Residual.Count == 0)
        {
            return new VisibleRows(plan.Where, plan.Parameters, null);
        }

        if (!clientEvaluation)
        {
            throw new NotSupportedException(
                $"Cannot include '{navigation.Name}': the clause(s) '{plan.ResidualText}' of the global query filter of " +
                $"'{typeof(TRelated).Name}' cannot be expressed in SQL; call .AllowClientEvaluation() on the read to run them " +
                "client-side over the rows it includes, or .IgnoringQueryFilters() to include every row.");
        }

        // As for the read's own residual: the opt-in allowed it, and the logs/metrics make it operable in production.
        DataMetrics.ClientEvaluations.Add(1, new KeyValuePair<string, object?>("db.system", unitOfWork.Dialect.System));
        unitOfWork.CommandLogger.Log(LogLevel.Warning, DataEvents.ClientEvaluation,
            "Client evaluation engaged for '{Entity}': {Residual}", typeof(TRelated).Name, plan.ResidualText);
        var residuals = plan.Residual.Select(PredicateNormalizer.CompileResidual<TRelated>).ToList();
        return new VisibleRows(plan.Where, plan.Parameters, row => residuals.All(residual => residual((TRelated)row)));
    }

    /// <summary>
    ///     Resolves a collection navigation: the element's mapping, the parent's mapping and the element's foreign-key
    ///     column back to the parent's key — the declared navigation first, the <c>{Entity}Id</c> convention after.
    /// </summary>
    internal static (RelationalEntityConfiguration Element, RelationalEntityConfiguration Parent, RelationalColumn ForeignKey)
        Collection(RelationalModel model, Type entityType, PropertyInfo navigation, Type elementType)
    {
        var configuration = model.For(elementType);
        var parentConfiguration = model.For(entityType);
        var foreignKeyName = parentConfiguration.NavigationFor(navigation.Name)?.ForeignKey ?? entityType.Name + "Id";
        var foreignKey = configuration.ColumnFor(foreignKeyName)
                         ?? throw new NotSupportedException(
                             $"Cannot load '{navigation.Name}': no '{foreignKeyName}' property found on '{elementType.Name}'.");
        return (configuration, parentConfiguration, foreignKey);
    }

    private static async Task<IReadOnlyList<object>> ReferenceAsync(RelationalUnitOfWork unitOfWork,
        IReadOnlyList<object> entities, Type entityType, PropertyInfo navigation,
        Func<PropertyInfo, RelationalEntityConfiguration, VisibleRows> visible, CancellationToken cancellationToken)
    {
        var configuration = unitOfWork.Model.For(navigation.PropertyType);
        if (configuration.HasCompositeKey)
        {
            throw new NotSupportedException(
                $"Cannot include '{navigation.Name}': '{navigation.PropertyType.Name}' has a composite key, which a " +
                "single foreign-key column cannot address — load it explicitly with its key tuple.");
        }

        // The declared navigation wins; the {Nav}Id convention covers the rest.
        var foreignKeyName = unitOfWork.Model.For(entityType).NavigationFor(navigation.Name)?.ForeignKey
                             ?? navigation.Name + "Id";
        var foreignKey = entityType.GetProperty(foreignKeyName, Members)
                         ?? throw new NotSupportedException(
                             $"Cannot include '{navigation.Name}': no '{foreignKeyName}' property found on '{entityType.Name}'.");

        var ids = entities.Select(foreignKey.GetValue).Where(id => id is not null).Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var referenced = await LoadAsync(unitOfWork, configuration, configuration.Key, ids, visible(navigation, configuration),
            cancellationToken).ConfigureAwait(false);
        var byKey = referenced.ToDictionary(entity => configuration.Key.Property.GetValue(entity)!);

        foreach (var entity in entities)
        {
            if (foreignKey.GetValue(entity) is { } id && byKey.TryGetValue(id, out var match))
            {
                navigation.SetValue(entity, match);
            }
        }

        return referenced;
    }

    private static async Task<IReadOnlyList<object>> CollectionAsync(RelationalUnitOfWork unitOfWork,
        IReadOnlyList<object> entities, Type entityType, PropertyInfo navigation, Type elementType, IncludeShape? shape,
        Func<PropertyInfo, RelationalEntityConfiguration, VisibleRows> visible, RelationalRelations relations, CancellationToken cancellationToken)
    {
        var (configuration, parentConfiguration, foreignKey) = Collection(unitOfWork.Model, entityType, navigation, elementType);

        var keys = entities.Select(parentConfiguration.Key.Property.GetValue).Where(key => key is not null).Distinct().ToList();
        if (keys.Count == 0)
        {
            return [];
        }

        // A shape that keeps no row per parent has its answer already: every parent gets an empty collection, unasked.
        var elements = shape is { TakeCount: 0 }
            ? []
            : shape is null
                ? await LoadAsync(unitOfWork, configuration, foreignKey, keys, visible(navigation, configuration), cancellationToken)
                    .ConfigureAwait(false)
                : await LoadShapedAsync(unitOfWork, configuration, foreignKey, keys, shape, visible(navigation, configuration), relations,
                    cancellationToken).ConfigureAwait(false);

        // GroupBy keeps the rows' order within each group, so a shaped include's order survives the stitching.
        var byParent = elements.GroupBy(element => foreignKey.Property.GetValue(element)!)
            .ToDictionary(group => group.Key, group => group.ToList());

        foreach (var entity in entities)
        {
            var key = parentConfiguration.Key.Property.GetValue(entity);
            var matches = key is not null && byParent.TryGetValue(key, out var found) ? found : [];

            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType))!;
            foreach (var match in matches)
            {
                list.Add(match);
            }

            navigation.SetValue(entity, list);
        }

        return elements;
    }

    /// <summary>
    ///     Loads a shaped collection: the global filter and the shape's join the <c>IN</c> in the <c>WHERE</c>, its order is the
    ///     <c>ORDER BY</c>, and a skip or a limit ranks each parent's rows with <c>ROW_NUMBER()</c> partitioned by the
    ///     foreign key, keeping the ranks the window allows. Only the rows a parent keeps leave the database. The parents'
    ///     keys go in as many statements as the dialect's parameter limit needs: a parent's rows are ranked within one
    ///     statement, since all of them answer to its one key. Where part of the global filter runs client-side, the ranks
    ///     would count rows it drops: every ordered row is fetched, and each parent's window is cut after it.
    /// </summary>
    private static async Task<List<object>> LoadShapedAsync(RelationalUnitOfWork unitOfWork,
        RelationalEntityConfiguration configuration, RelationalColumn foreignKey, IReadOnlyList<object?> keys,
        IncludeShape shape, VisibleRows visible, RelationalRelations relations, CancellationToken cancellationToken)
    {
        var dialect = unitOfWork.Dialect;
        var filter = shape.Filter is null ? null : FilterInterpreter.Interpret(shape.Filter);
        var windowed = shape.SkipCount is not null || shape.TakeCount is not null;
        var ranked = windowed && visible.Keeps is null;

        // What every statement binds besides the keys: the filters' values and the bounds of the ranks.
        var shared = visible.Parameters.ToList();
        if (filter is not null)
        {
            SqlFilterRenderer.Render(dialect, configuration, filter, shared);
        }

        Order(shared);
        var bound = shared.Count + (!ranked ? 0 : shape.TakeCount is null ? 1 : 2);
        var columns = string.Join(", ", configuration.Columns.Select(column => dialect.Quote(column.Name)));
        var selected = dialect.Selected(configuration.Columns);
        var table = dialect.Quote(configuration.TableName);

        var loaded = new List<object>();
        foreach (var chunk in Chunks(keys, dialect.MaxParameters - bound))
        {
            var parameters = visible.Parameters.ToList();
            var where = visible.Prefix + In(dialect, foreignKey, chunk, parameters);
            if (filter is not null)
            {
                where += " AND " + SqlFilterRenderer.Render(dialect, configuration, filter, parameters);
            }

            string sql;
            var order = Order(parameters);
            if (!ranked)
            {
                sql = $"SELECT {selected} FROM {table} WHERE {where} ORDER BY {order}";
            }
            else
            {
                var rank = dialect.Quote("eq_rank");
                var skip = shape.SkipCount ?? 0;
                parameters.Add(skip);
                var bounds = $"{rank} > @p{parameters.Count - 1}";
                if (shape.TakeCount is { } take)
                {
                    parameters.Add(skip + take);
                    bounds += $" AND {rank} <= @p{parameters.Count - 1}";
                }

                sql = $"SELECT {selected} FROM (SELECT {columns}, ROW_NUMBER() OVER (PARTITION BY {dialect.Quote(foreignKey.Name)} " +
                      $"ORDER BY {order}) AS {rank} FROM {table} WHERE {where}) {dialect.Quote("eq_ranked")} " +
                      $"WHERE {bounds} ORDER BY {rank}";
            }

            await ReadIntoAsync(unitOfWork, configuration, sql, parameters, visible, loaded, cancellationToken).ConfigureAwait(false);
        }

        return windowed && !ranked
            ? loaded.GroupBy(foreignKey.Property.GetValue)
                .SelectMany(rows => rows.Skip(shape.SkipCount ?? 0).Take(shape.TakeCount ?? int.MaxValue))
                .ToList()
            : loaded;

        // The shape's order, or the key's when it says nothing of the rows. What it computes with is bound in each statement.
        string Order(List<object?> parameters)
        {
            var terms = ReadShapes.Sorts(shape).Select(sort =>
            {
                try
                {
                    return SqlSortKey.Render(dialect, configuration, sort.Key, relations, parameters) is { } key
                        ? dialect.OrderTerm(key, sort.Descending, sort.Nulls)
                        : null;
                }
                catch (NotSupportedException refusal)
                {
                    throw new NotSupportedException($"The include cannot order '{configuration.EntityType.Name}' by '{sort.Key.Body}': {refusal.Message}", refusal);
                }
            }).OfType<string>().ToList();
            return string.Join(", ", terms.Count > 0 ? terms : configuration.Keys.Select(key => dialect.Quote(key.Name) + " ASC"));
        }
    }

    /// <summary>
    ///     Loads the visible rows whose column holds one of the values: one <c>IN</c> per as many values as the dialect binds
    ///     in a statement beside the global filter's.
    /// </summary>
    private static async Task<List<object>> LoadAsync(RelationalUnitOfWork unitOfWork,
        RelationalEntityConfiguration configuration, RelationalColumn filterColumn, IReadOnlyList<object?> values,
        VisibleRows visible, CancellationToken cancellationToken)
    {
        var dialect = unitOfWork.Dialect;
        var select = $"SELECT {dialect.Selected(configuration.Columns)}"
                     + $" FROM {dialect.Quote(configuration.TableName)} WHERE {visible.Prefix}";

        var loaded = new List<object>();
        foreach (var chunk in Chunks(values, dialect.MaxParameters - visible.Parameters.Count))
        {
            var parameters = visible.Parameters.ToList();
            var sql = select + In(dialect, filterColumn, chunk, parameters);
            await ReadIntoAsync(unitOfWork, configuration, sql, parameters, visible, loaded, cancellationToken).ConfigureAwait(false);
        }

        return loaded;
    }

    /// <summary><c>column IN (…)</c>, its values bound after the ones the statement already binds.</summary>
    private static string In(SqlDialect dialect, RelationalColumn column, IReadOnlyList<object?> values, List<object?> parameters)
    {
        var placeholders = string.Join(", ", Enumerable.Range(parameters.Count, values.Count).Select(index => "@p" + index));
        parameters.AddRange(values.Select(dialect.BindValue));
        return $"{dialect.Quote(column.Name)} IN ({placeholders})";
    }

    /// <summary>Runs a read of entities and adds the visible ones it returns to <paramref name="loaded" />.</summary>
    private static async Task ReadIntoAsync(RelationalUnitOfWork unitOfWork, RelationalEntityConfiguration configuration,
        string sql, IReadOnlyList<object?> parameters, VisibleRows visible, List<object> loaded, CancellationToken cancellationToken)
    {
        await using var command = await unitOfWork.CommandAsync(sql, parameters, cancellationToken).ConfigureAwait(false);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = RelationalMaterializer.Materialize(configuration.EntityType, reader, configuration.Columns);
            if (visible.Keeps is null || visible.Keeps(row))
            {
                loaded.Add(row);
            }
        }
    }

    /// <summary>The values in runs of at most <paramref name="size" /> (one at least, whatever else a statement binds).</summary>
    private static IEnumerable<object?[]> Chunks(IReadOnlyList<object?> values, int size) => values.Chunk(Math.Max(1, size));

    private static Type? ElementType(Type type)
    {
        if (type == typeof(string) || type == typeof(byte[]))
        {
            return null;
        }

        if (type.IsArray)
        {
            return type.GetElementType();
        }

        return type.GetInterfaces()
            .Append(type)
            .FirstOrDefault(candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            ?.GetGenericArguments()[0];
    }
}
