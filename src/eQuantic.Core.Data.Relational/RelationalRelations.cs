using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Relational;

/// <summary>
///     What a statement needs to render a filter that crosses a relation as a correlated <c>EXISTS</c>: the model's
///     navigations (declared with <c>Reference(...)</c>/<c>Collection(...)</c>, or by the <c>{Nav}Id</c> /
///     <c>{Entity}Id</c> conventions an include follows) and the related entity's global filter, which the subquery
///     honours as a read of that entity would. A sort and a projection read a related row's member the same way, as a
///     scalar subquery. One instance serves one statement: it numbers the subqueries' aliases.
/// </summary>
/// <param name="model">The model the related entities are mapped in.</param>
/// <param name="scope">The global filter of an entity, or <c>null</c>.</param>
/// <param name="readsHidden">
///     Whether a member read across a reference (a projection's, a sort's) is read whatever the related entity's global filter
///     says: the read ignores them.
/// </param>
internal sealed class RelationalRelations(RelationalModel model, Func<Type, LambdaExpression?> scope, bool readsHidden = false)
{
    private const BindingFlags Members = BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance;
    private int _aliases;

    /// <summary>The model the related entities are mapped in.</summary>
    public RelationalModel Model { get; } = model;

    /// <summary>The relations as a value reads them, a member across one and a test of one.</summary>
    public ValueRelations Values => new(Crossed, Navigation);

    /// <summary>The related entity's global filter (its tenant scope, its live rows), or <c>null</c>.</summary>
    public LambdaExpression? Scope(Type entityType) => scope(entityType);

    /// <summary>A fresh alias for a subquery of the statement.</summary>
    public string NextAlias() => "eq_rel" + _aliases++;

    /// <summary>The navigation a member of a mapped entity is, or <c>null</c> when it is not one.</summary>
    public RelationNavigation? Navigation(Type owner, PropertyInfo member) => Navigation(Model, owner, member);

    /// <summary>The navigation a member of a mapped entity is in a model, or <c>null</c> when it is not one.</summary>
    public static RelationNavigation? Navigation(RelationalModel model, Type owner, PropertyInfo member)
    {
        if (!model.Configurations.TryGetValue(owner, out var ownerConfiguration))
        {
            return null;
        }

        var declared = ownerConfiguration.NavigationFor(member.Name);
        if (RelationCountInterpreter.ElementType(member.PropertyType) is { } element && model.Configurations.TryGetValue(element, out var elements))
        {
            var foreignKeyName = declared?.ForeignKey ?? owner.Name + "Id";
            var foreignKey = elements.ColumnFor(foreignKeyName)?.Property
                             ?? throw new NotSupportedException(
                                 $"'{owner.Name}.{member.Name}' is a collection of '{element.Name}', which has no '{foreignKeyName}' member " +
                                 $"naming its '{owner.Name}'; declare the navigation with Collection(...).");
            RequireSimpleKey(ownerConfiguration, member);
            return new RelationNavigation(owner, member, element, isCollection: true, ownerConfiguration.Key.Property, foreignKey);
        }

        if (!model.Configurations.TryGetValue(member.PropertyType, out var target))
        {
            return null;
        }

        var referenceKeyName = declared?.ForeignKey ?? member.Name + "Id";
        var referenceKey = owner.GetProperty(referenceKeyName, Members)
                           ?? throw new NotSupportedException(
                               $"'{owner.Name}.{member.Name}' references '{member.PropertyType.Name}', and '{owner.Name}' has no " +
                               $"'{referenceKeyName}' member naming it; declare the navigation with Reference(...).");
        RequireSimpleKey(target, member);
        return new RelationNavigation(owner, member, member.PropertyType, isCollection: false, referenceKey, target.Key.Property);
    }

    private static void RequireSimpleKey(RelationalEntityConfiguration configuration, PropertyInfo member)
    {
        if (configuration.HasCompositeKey)
        {
            throw new NotSupportedException(
                $"A read across '{member.Name}' relates the rows by one key, and '{configuration.EntityType.Name}' has a composite key.");
        }
    }

    /// <summary>
    ///     The navigation a sort or a projection crosses, or <c>null</c>: as <see cref="Navigation(Type, PropertyInfo)" />,
    ///     but never for a member the entity stores in a column of its own (a JSON document of a mapped type).
    /// </summary>
    public RelationNavigation? Crossed(Type owner, PropertyInfo member) =>
        Model.Configurations.TryGetValue(owner, out var configuration) && configuration.ColumnFor(member.Name) is null
            ? Navigation(owner, member)
            : null;

    /// <summary>
    ///     A related row's member as a scalar subquery on the key it is related by, one inside the other for a path of several
    ///     references. The key is unique, so it holds one row at most, and a missing one reads as <c>NULL</c>. The related
    ///     entity's global filter applies, as it does to a relation in a filter.
    /// </summary>
    /// <param name="dialect">The dialect.</param>
    /// <param name="owner">The mapping of the entity read.</param>
    /// <param name="related">The related member.</param>
    /// <param name="parameters">The statement's bound values, appended to.</param>
    /// <param name="shape">What the subquery selects, given the column and how the statement names it; the column when omitted.</param>
    /// <param name="ownerReference">What the statement calls the entity's rows: an alias, or its table when omitted.</param>
    public string Value(SqlDialect dialect, RelationalEntityConfiguration owner, RelatedMember related, List<object?> parameters,
        Func<RelationalColumn, string, string>? shape = null, string? ownerReference = null)
    {
        return Step(0, owner, ownerReference ?? dialect.Quote(owner.TableName));

        string Step(int index, RelationalEntityConfiguration from, string reference)
        {
            var navigation = related.References[index];
            var target = Model.For(navigation.Target);
            var alias = dialect.Quote(NextAlias());
            string value;
            if (index < related.References.Count - 1)
            {
                value = Step(index + 1, target, alias);
            }
            else
            {
                var column = Column(target, related.Member, related.Text);
                value = $"{alias}.{dialect.Quote(column.Name)}";
                value = shape is null ? value : shape(column, value);
            }

            var where = $"{alias}.{dialect.Quote(Column(target, navigation.TargetKey, related.Text).Name)} = " +
                        $"{reference}.{dialect.Quote(Column(from, navigation.OwnerKey, related.Text).Name)}";
            if (!readsHidden && Scope(navigation.Target) is { } filter)
            {
                var marked = RelationPredicates.Mark(PredicateNormalizer.Normalize(filter), Navigation);
                where += " AND " + SqlFilterRenderer.Render(dialect, target, FilterInterpreter.Interpret(marked), parameters, this, alias);
            }

            return $"(SELECT {value} FROM {dialect.Quote(target.TableName)} {alias} WHERE {where})";
        }
    }

    /// <summary>The column a related member is read from.</summary>
    public RelationalColumn Column(RelatedMember related) => Column(Model.For(related.References[^1].Target), related.Member, related.Text);

    private static RelationalColumn Column(RelationalEntityConfiguration configuration, PropertyInfo member, string path) =>
        configuration.ColumnFor(member.Name)
        ?? throw new NotSupportedException($"'{path}' reads '{member.Name}', which '{configuration.EntityType.Name}' does not map to a column.");

    /// <summary>Whether a filter crosses a relation that reads <paramref name="table" /> — directly, or through a related row's own relations.</summary>
    public bool ReadsTable(LambdaExpression? filter, Type table) => ReadsTable(filter, table, 0);

    private bool ReadsTable(LambdaExpression? filter, Type table, int depth) =>
        filter is not null && depth < 8
                           && RelationPredicates.Find(PredicateNormalizer.Normalize(filter), Navigation).Any(relation =>
                               relation.Navigation.Target == table
                               || ReadsTable(relation.Condition, table, depth + 1)
                               || ReadsTable(Scope(relation.Navigation.Target), table, depth + 1));

    /// <summary>
    ///     The top-level conjuncts of the filter and the global filter that do <b>not</b> read <paramref name="table" />,
    ///     joined over the filter's parameter — what a write by locked keys still applies — or <c>null</c> when none is left.
    /// </summary>
    public LambdaExpression? Without(LambdaExpression filter, LambdaExpression? global, Type table)
    {
        var whole = And(filter, global)!;
        var kept = Conjuncts(whole.Body)
            .Where(conjunct => !ReadsTable(Expression.Lambda(conjunct, whole.Parameters), table))
            .ToList();
        return kept.Count == 0
            ? null
            : Expression.Lambda(whole.Type, kept.Aggregate(Expression.AndAlso), whole.Parameters);
    }

    private static IEnumerable<Expression> Conjuncts(Expression body) =>
        body is BinaryExpression { NodeType: ExpressionType.AndAlso } and ? Conjuncts(and.Left).Concat(Conjuncts(and.Right)) : [body];

    /// <summary>The conjunction of two conditions over the same entity (either may be <c>null</c>).</summary>
    public static LambdaExpression? And(LambdaExpression? left, LambdaExpression? right)
    {
        if (left is null || right is null)
        {
            return left ?? right;
        }

        return Expression.Lambda(left.Type, Expression.AndAlso(left.Body, right.Inline(left.Parameters[0])), left.Parameters);
    }
}
