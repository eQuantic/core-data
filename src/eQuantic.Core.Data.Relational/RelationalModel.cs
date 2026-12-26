using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Relational;

/// <summary>A member's value converter: how a domain type (a Value Object, an enum-as-string) maps to its stored scalar.</summary>
/// <param name="StoredType">The stored CLR type (drives the DDL column type and parameter binding).</param>
/// <param name="ToStored">Converts the member value into the stored value.</param>
/// <param name="FromStored">Converts the stored value back into the member value.</param>
public sealed record RelationalConverter(Type StoredType, Func<object?, object?> ToStored, Func<object?, object?> FromStored);

/// <summary>How a date column is stored: without its zone or with it, and to how many fractional digits of a second.</summary>
/// <param name="WithoutZone">Whether the column holds the UTC wall time with no zone attached.</param>
/// <param name="Precision">The fractional digits of a second kept, or <c>-1</c> for the store's own.</param>
public sealed record RelationalDateStorage(bool WithoutZone, int Precision)
{
    /// <summary>
    ///     The conversion every value of the column goes through: the member's date as UTC, rounded to the precision,
    ///     and marked as the zone-less wall time when the column holds no zone (<see cref="ZonelessDate" />); and the
    ///     stored date read back as UTC, a <c>DateTimeOffset</c> member with offset zero.
    /// </summary>
    /// <param name="memberType">The member's type.</param>
    public RelationalConverter Converter(Type memberType)
    {
        var precision = Precision;
        return WithoutZone
            ? new RelationalConverter(typeof(DateTime),
                value => Modeling.DateStorageRules.ToUtc(value, precision) is { } utc ? new ZonelessDate(utc) : null,
                stored => Modeling.DateStorageRules.FromStored(stored, memberType))
            : new RelationalConverter(typeof(DateTime),
                value => Modeling.DateStorageRules.ToUtc(value, precision),
                stored => Modeling.DateStorageRules.FromStored(stored, memberType));
    }
}

/// <summary>
///     A date bound for a column that holds the UTC wall time with no zone (<c>[DateStorage(WithoutZone = true)]</c>):
///     the dialect binds <see cref="Value" /> as its zone-less type, so the store does not read it in the session's time
///     zone. Part of the provider SPI; application code never sees it.
/// </summary>
/// <param name="Value">The UTC wall time, already rounded to the column's precision.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public readonly record struct ZonelessDate(DateTime Value);

/// <summary>
///     The text bound for a JSON column: a <c>string</c> member stored as JSON (<c>Json(...)</c>), or a list a dialect
///     without array columns stores as a JSON array. The dialect binds <see cref="Value" /> as the store's JSON type
///     (PostgreSQL's <c>jsonb</c>), where a plain string would bind as text.
///     Part of the provider SPI; application code never sees it.
/// </summary>
/// <param name="Value">The JSON text.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public readonly record struct JsonText(string Value);

/// <summary>A declared navigation: the member, the foreign-key member and which side holds it.</summary>
/// <param name="Member">The navigation property name.</param>
/// <param name="ForeignKey">The foreign-key member: on <b>this</b> entity for a reference, on the <b>element</b> for a collection.</param>
/// <param name="Collection">Whether the navigation is a collection.</param>
public sealed record RelationalNavigation(string Member, string ForeignKey, bool Collection);

/// <summary>A mapped column: the entity property, its stored name and (optionally) its value converter.</summary>
/// <param name="Property">The entity property.</param>
/// <param name="Name">The column name (already through the dialect's naming convention or an explicit override).</param>
/// <param name="Converter">The value converter, or <c>null</c> when the member stores as-is.</param>
public sealed record RelationalColumn(PropertyInfo Property, string Name, RelationalConverter? Converter = null)
{
    private Data.Repository.EntityAccessor? _accessor;
    private bool _accessorResolved;

    /// <summary>The stored CLR type — the converter's, or the member's own.</summary>
    public Type StoredType => Converter?.StoredType ?? Property.PropertyType;

    /// <summary>The maximum length of text, or of bytes (0 = the dialect's default), from <c>[Facet]</c> / <c>Facet(...)</c>.</summary>
    public int Length { get; init; }

    /// <summary>
    ///     How the store compares the column's text: the member's own declaration, or the model's
    ///     (<see cref="RelationalModelBuilder.CompareText" />). Always <see cref="Modeling.TextComparison.Store" /> for a
    ///     column that holds no plain text.
    /// </summary>
    public Modeling.TextComparison Comparison { get; internal set; }

    /// <summary>Whether the member declared its own comparison, which the model's does not replace.</summary>
    internal bool DeclaresComparison { get; init; }

    /// <summary>Whether the column holds plain text: not JSON, and not an enum's labels.</summary>
    internal bool HoldsText => StoredType == typeof(string) && !IsJsonText;

    /// <summary>The decimal precision (0 = the dialect's default).</summary>
    public int Precision { get; init; }

    /// <summary>The decimal scale (meaningful when <see cref="Precision" /> is set).</summary>
    public int Scale { get; init; }

    /// <summary>
    ///     The stored names this column used to have, from <c>[PreviousName]</c> / <c>PreviousName(...)</c>. A
    ///     model comparison uses them to recognise a rename instead of reading it as a drop and an add.
    /// </summary>
    public IReadOnlyList<string> PreviousNames { get; init; } = [];

    /// <summary>
    ///     The value existing records take when this column is added to a model already in production, from
    ///     <c>[DefaultValue]</c> / <c>Default(...)</c>. <c>null</c> means none was declared, and a comparison that
    ///     needs one says so rather than inventing it.
    /// </summary>
    public object? DefaultValue { get; init; }

    /// <summary>
    ///     Whether the store assigns this column's value on insert (an identity, a sequence, a default), from
    ///     <c>Generated(...)</c>: inserts leave it out and read it back, updates never write it.
    /// </summary>
    public bool IsStoreGenerated { get; init; }

    /// <summary>
    ///     What the store assigns a store-generated column (<see cref="Modeling.StoreValue.Sequence" /> or
    ///     <see cref="Modeling.StoreValue.Clock" />) when no <see cref="StoreDefaultSql" /> is declared.
    /// </summary>
    public Modeling.StoreValue StoreValue { get; init; }

    /// <summary>
    ///     The default expression the store assigns a store-generated column with, as SQL (<c>now()</c>), or
    ///     <c>null</c> for an identity column. Only the migrations read it.
    /// </summary>
    public string? StoreDefaultSql { get; init; }

    /// <summary>
    ///     Whether the store must hold a value for the column, from <c>[Facet(Required = true)]</c> /
    ///     <c>Required(...)</c>: the migrations create it <c>NOT NULL</c> and the drift check expects it so. A key is
    ///     required with or without it.
    /// </summary>
    public bool IsRequired { get; init; }

    /// <summary>
    ///     How a date column is stored, from <c>[DateStorage]</c> / <c>DateStorage(...)</c>, or <c>null</c>. Such a column
    ///     carries the conversion that writes UTC and reads UTC back (<see cref="Converter" />), and the dialect spells
    ///     its type (<see cref="SqlDialect.DateSqlType" />).
    /// </summary>
    public RelationalDateStorage? DateStorage { get; init; }

    /// <summary>
    ///     Whether the column holds JSON the engine writes as text: a <c>string</c> member stored as JSON, from
    ///     <c>Json(...)</c>, or a list (<see cref="IsJsonList" />). The dialect gives it the store's JSON type, and its
    ///     values bind as <see cref="JsonText" />.
    /// </summary>
    public bool IsJsonText { get; init; }

    /// <summary>
    ///     Whether the column is a list of scalars held as a JSON array, on a dialect without array columns
    ///     (<see cref="SqlDialect.StoresListsAsJson" />).
    /// </summary>
    public bool IsJsonList => ListDialect is not null;

    /// <summary>The dialect whose JSON the column's list is written in, or <c>null</c> when it is not one.</summary>
    internal SqlDialect? ListDialect { get; init; }

    /// <summary>Reads the member from an entity as its <b>stored</b> value.</summary>
    public object? Read(object entity)
    {
        // A generated accessor (from the package's source generator) reads without reflection; the lookup
        // resolves once per column and reflection remains the fallback contract.
        if (!_accessorResolved)
        {
            _accessor = Property.DeclaringType is { } declaring ? Data.Repository.EntityAccessors.For(declaring) : null;
            _accessorResolved = true;
        }

        var value = _accessor is not null ? _accessor.Get(entity, Property.Name) : Property.GetValue(entity);
        return Store(value);
    }

    /// <summary>Converts a value that is about to bind against this column into its stored form.</summary>
    public object? Store(object? value)
    {
        if (ListDialect is { } lists)
        {
            return value is null ? null : new JsonText(ScalarLists.Write((System.Collections.IEnumerable)value, lists));
        }

        var stored = Converter is null ? value : Converter.ToStored(value);
        // A JSON text column binds its text as JSON, an entity write, a set-based update and a filter value alike.
        return IsJsonText && stored is string json ? new JsonText(json) : stored;
    }
}

/// <summary>A search-indexed text column: the migration materializes an index serving <c>LIKE</c> where the dialect can.</summary>
/// <param name="Column">The column.</param>
/// <param name="Mode">What the declaration promises to match (<c>Contains</c> serves any pattern).</param>
public sealed record RelationalSearchColumn(RelationalColumn Column, Data.Modeling.SearchMode Mode);

/// <summary>What a foreign key does to the rows that reference a row being deleted.</summary>
public enum OnDelete
{
    /// <summary>The delete is refused while rows reference it (checked at the end of the statement).</summary>
    NoAction,

    /// <summary>The delete is refused while rows reference it (checked at once).</summary>
    Restrict,

    /// <summary>The rows that reference it are deleted with it.</summary>
    Cascade,

    /// <summary>The rows that reference it keep living, their reference set to null.</summary>
    SetNull,
}

/// <summary>A foreign key declared in the model: a column that references another entity's key.</summary>
/// <param name="Column">The referencing column, on this entity's table.</param>
/// <param name="PrincipalType">The referenced entity.</param>
/// <param name="OnDelete">What deleting the referenced row does to this one.</param>
/// <param name="Name">The constraint's declared name, or <c>null</c> for <c>fk_{table}_{principal table}_{column}</c>.</param>
public sealed record RelationalForeignKey(RelationalColumn Column, Type PrincipalType, OnDelete OnDelete, string? Name);

/// <summary>A check constraint declared in the model: a predicate every row of the table satisfies.</summary>
/// <param name="Name">The constraint's name.</param>
/// <param name="Predicate">The predicate, rendered as SQL with its values inlined.</param>
public sealed record RelationalCheck(string Name, LambdaExpression Predicate);

/// <summary>An ordered-read column: the migration materializes a multi-column index with the declared directions.</summary>
/// <param name="Column">The column.</param>
/// <param name="Descending">Whether the declared order is descending.</param>
public sealed record RelationalClusteringColumn(RelationalColumn Column, bool Descending);

/// <summary>
///     The relational mapping for an entity: its table, key column, columns (named through the dialect's
///     convention unless overridden) and whether the key is database-generated. Declared up front — the engine
///     renders SQL from it and never spells a name by hand.
/// </summary>
public abstract class RelationalEntityConfiguration
{
    /// <summary>Initializes the configuration.</summary>
    protected RelationalEntityConfiguration(Type entityType, string tableName, IReadOnlyList<RelationalColumn> columns,
        RelationalColumn key, bool keyIsGenerated, RelationalColumn? concurrencyToken = null,
        IReadOnlyList<RelationalNavigation>? navigations = null, IReadOnlyList<RelationalSearchColumn>? searchColumns = null,
        IReadOnlyList<RelationalColumn>? keys = null, IReadOnlyList<RelationalClusteringColumn>? clusteringColumns = null)
    {
        EntityType = entityType;
        TableName = tableName;
        Columns = columns;
        Key = key;
        KeyIsGenerated = keyIsGenerated;
        ConcurrencyToken = concurrencyToken;
        Navigations = navigations ?? [];
        SearchColumns = searchColumns ?? [];
        Keys = keys is { Count: > 0 } ? keys : [key];
        ClusteringColumns = clusteringColumns ?? [];
    }

    /// <summary>The entity type.</summary>
    public Type EntityType { get; }

    /// <summary>The table name.</summary>
    public string TableName { get; }

    /// <summary>Every mapped column.</summary>
    public IReadOnlyList<RelationalColumn> Columns { get; }

    /// <summary>The key column (the first one when the key is composite — see <see cref="Keys" />).</summary>
    public RelationalColumn Key { get; }

    /// <summary>The key columns, in declared order (one for a simple key; several for <c>Key(x =&gt; new { … })</c>).</summary>
    public IReadOnlyList<RelationalColumn> Keys { get; }

    /// <summary>Whether the key spans more than one column.</summary>
    public bool HasCompositeKey => Keys.Count > 1;

    /// <summary>The ordered-read columns (a multi-column index materializes them).</summary>
    public IReadOnlyList<RelationalClusteringColumn> ClusteringColumns { get; }

    /// <summary>Whether the key is database-generated (identity): inserts omit it and read it back.</summary>
    public bool KeyIsGenerated { get; }

    /// <summary>
    ///     The optimistic-concurrency column, or <c>null</c>: updates and deletes match it in the WHERE and bump
    ///     it, and a commit whose writes miss rows throws <c>ConcurrencyConflictException</c>.
    /// </summary>
    public RelationalColumn? ConcurrencyToken { get; }

    /// <summary>The declared navigations (foreign-key overrides); undeclared ones resolve by convention.</summary>
    public IReadOnlyList<RelationalNavigation> Navigations { get; }

    /// <summary>
    ///     The foreign keys the model declares on this table: the migration that creates the table creates them, and a
    ///     flush orders its writes so they hold.
    /// </summary>
    public IReadOnlyList<RelationalForeignKey> ForeignKeys { get; internal set; } = [];

    /// <summary>The check constraints the model declares on this table, created with it.</summary>
    public IReadOnlyList<RelationalCheck> Checks { get; internal set; } = [];

    /// <summary>The name a foreign key takes: its declared one, or <c>fk_{table}_{principal table}_{column}</c>.</summary>
    /// <param name="foreignKey">The foreign key.</param>
    /// <param name="principal">The referenced entity's configuration.</param>
    public string ForeignKeyName(RelationalForeignKey foreignKey, RelationalEntityConfiguration principal) =>
        foreignKey.Name ?? $"fk_{TableName}_{principal.TableName}_{foreignKey.Column.Name}";

    /// <summary>
    ///     The search-indexed text columns. Relational <c>LIKE</c> already pushes down without them — the
    ///     declaration is about the <b>index</b>: on PostgreSQL the migration materializes a GIN trigram index
    ///     (<c>pg_trgm</c>) so substring matches stop scanning; dialects without an equivalent ignore it (the
    ///     semantics never change, only the plan).
    /// </summary>
    public IReadOnlyList<RelationalSearchColumn> SearchColumns { get; }

    /// <summary>Resolves a declared navigation by member name, or <c>null</c> — conventions apply then.</summary>
    public RelationalNavigation? NavigationFor(string memberName) =>
        Navigations.FirstOrDefault(navigation => string.Equals(navigation.Member, memberName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Resolves a member (property) name to its column, or <c>null</c> when the member is not mapped.</summary>
    public RelationalColumn? ColumnFor(string memberName) =>
        Columns.FirstOrDefault(column => string.Equals(column.Property.Name, memberName, StringComparison.OrdinalIgnoreCase));
}

/// <summary>The typed relational mapping for <typeparamref name="TEntity" />.</summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
public sealed class RelationalEntityConfiguration<TEntity> : RelationalEntityConfiguration
    where TEntity : class
{
    internal RelationalEntityConfiguration(string tableName, IReadOnlyList<RelationalColumn> columns,
        RelationalColumn key, bool keyIsGenerated, RelationalColumn? concurrencyToken = null,
        IReadOnlyList<RelationalNavigation>? navigations = null, IReadOnlyList<RelationalSearchColumn>? searchColumns = null,
        IReadOnlyList<RelationalColumn>? keys = null, IReadOnlyList<RelationalClusteringColumn>? clusteringColumns = null)
        : base(typeof(TEntity), tableName, columns, key, keyIsGenerated, concurrencyToken, navigations, searchColumns,
            keys, clusteringColumns)
    {
    }
}

/// <summary>The registered relational mappings, keyed by entity type.</summary>
public sealed class RelationalModel
{
    private readonly Dictionary<Type, RelationalEntityConfiguration> _configurations = new();

    /// <summary>The registered configurations.</summary>
    public IReadOnlyDictionary<Type, RelationalEntityConfiguration> Configurations => _configurations;

    /// <summary>Gets the configuration for an entity type, or throws when it was not registered.</summary>
    /// <param name="entityType">The entity type.</param>
    public RelationalEntityConfiguration For(Type entityType) =>
        _configurations.TryGetValue(entityType, out var configuration)
            ? configuration
            : throw new InvalidOperationException(
                $"No relational configuration is registered for '{entityType.Name}'. Register it with Entity<{entityType.Name}>(...).");

    internal void Add(RelationalEntityConfiguration configuration)
    {
        // One mapping per type: a second one used to replace the first without a word, which across modules means one
        // module's mapping silently undoing another's.
        if (!_configurations.TryAdd(configuration.EntityType, configuration))
        {
            throw new InvalidOperationException(
                $"'{configuration.EntityType.Name}' is mapped more than once. Map each entity type in one Entity<{configuration.EntityType.Name}>(...) call.");
        }
    }

    /// <summary>
    ///     Describes every mapping decision the model made — what convention decided, what annotations and
    ///     fluent configuration declared — the way <c>Explain()</c> describes a query. The model never lies:
    ///     read this instead of guessing what a column ended up being called.
    /// </summary>
    /// <param name="dialect">The dialect (for stored DDL types).</param>
    public string Explain(SqlDialect dialect)
    {
        var report = new System.Text.StringBuilder();
        foreach (var native in dialect.NativeEnums.OrderBy(entry => entry.EnumType.Name))
        {
            var unknown = Data.Modeling.EnumLabels.Unknown(native.EnumType);
            report.AppendLine($"{native.EnumType.Name} -> stored as labels, {dialect.EnumSqlType(native)} (" +
                              string.Join(", ", native.Labels.Select(label => label.Key == label.Value ? label.Key : $"{label.Key} '{label.Value}'")) + ")" +
                              (unknown is null ? "" : $", a label it does not declare reads as {unknown}"));
        }

        foreach (var configuration in _configurations.Values.OrderBy(entry => entry.EntityType.Name))
        {
            report.AppendLine($"{configuration.EntityType.Name} -> table \"{configuration.TableName}\"");
            if (configuration.HasCompositeKey)
            {
                report.AppendLine("  key: (" + string.Join(", ",
                    configuration.Keys.Select(key => $"{key.Property.Name} \"{key.Name}\"")) + ") composite, client-generated");
            }
            else
            {
                report.AppendLine($"  key: {configuration.Key.Property.Name} \"{configuration.Key.Name}\" " +
                                  $"({dialect.ColumnSqlType(configuration.Key)})" +
                                  (configuration.KeyIsGenerated ? " database-generated" : " client-generated"));
            }

            if (configuration.ConcurrencyToken is { } token)
            {
                report.AppendLine($"  concurrency token: {token.Property.Name} \"{token.Name}\"");
            }

            foreach (var column in configuration.Columns.Where(column => !configuration.Keys.Contains(column)))
            {
                var converted = column.DateStorage is { } dates
                    ? (dates.WithoutZone ? " without zone, UTC" : " UTC") +
                      (dates.Precision >= 0 ? $", {dates.Precision} fractional digits" : string.Empty)
                    : column.IsJsonList
                        ? " list as a JSON array"
                    : column.IsJsonText
                        ? " JSON text"
                    : column.Converter is not null
                        ? $" (converted from {column.Property.PropertyType.Name})"
                        : string.Empty;
                var required = column.IsRequired ? " required (NOT NULL)" : string.Empty;
                var generated = column.IsStoreGenerated
                    ? column.StoreDefaultSql is { } sql
                        ? $" store-generated (default {sql})"
                        : column.StoreValue == Modeling.StoreValue.Sequence ? " store-generated (sequence)" : " store-generated (clock)"
                    : string.Empty;
                report.AppendLine($"  column: {column.Property.Name} \"{column.Name}\" ({dialect.ColumnSqlType(column)}){converted}{required}{generated}");
            }

            if (configuration.ClusteringColumns.Count > 0)
            {
                report.AppendLine("  clustering: " + string.Join(", ", configuration.ClusteringColumns.Select(clustering =>
                    $"{clustering.Column.Name} {(clustering.Descending ? "DESC" : "ASC")}")) + " (multi-column index)");
            }

            foreach (var navigation in configuration.Navigations)
            {
                report.AppendLine($"  navigation: {navigation.Member} ({(navigation.Collection ? "collection" : "reference")} " +
                                  $"via {navigation.ForeignKey})");
            }

            foreach (var search in configuration.SearchColumns)
            {
                var materialized = dialect.SearchIndexSql("probe", "probe", "probe").Count > 0;
                report.AppendLine($"  search index: {search.Column.Property.Name} \"{search.Column.Name}\" " +
                                  (materialized
                                      ? "(GIN trigram via pg_trgm; LIKE stops scanning)"
                                      : "(no index structure on this dialect; LIKE still pushes down, unindexed)"));
            }

            if (eQuantic.Core.Data.Repository.EntityLifecycle.IsSoftDelete(
                    configuration.EntityType, new eQuantic.Core.Data.Repository.DataConventions()))
            {
                report.AppendLine("  lifecycle: soft delete + live-rows filter (IEntityTimeEnded)");
            }
        }

        return report.ToString();
    }
}

/// <summary>Fluent builder for the <see cref="RelationalModel" /> — one <c>Entity</c> call per mapped type.</summary>
public sealed class RelationalModelBuilder
{
    private readonly RelationalModel _model = new();
    private readonly SqlDialect _dialect;
    private Modeling.TextComparison? _comparison;

    internal RelationalModelBuilder(SqlDialect dialect) => _dialect = dialect;

    /// <summary>
    ///     Declares how the store compares the text of every entity in the model, whichever call maps it, except where a
    ///     member declares its own (<see cref="RelationalEntityBuilder{TEntity}.CompareText{TMember}" />,
    ///     <c>[Facet(Comparison = …)]</c>). A model written against an engine that compares text exactly (PostgreSQL)
    ///     means the same on SQL Server, MySQL and MariaDB with <see cref="Modeling.TextComparison.Ordinal" />.
    /// </summary>
    /// <param name="comparison">How text compares.</param>
    /// <returns>The same builder for chaining.</returns>
    public RelationalModelBuilder CompareText(Modeling.TextComparison comparison)
    {
        if (_comparison is { } declared && declared != comparison)
        {
            throw new InvalidOperationException(
                $"The model already compares text as '{declared}', and is now told '{comparison}'. Declare one for the model, and " +
                "the other on the members that need it.");
        }

        _comparison = comparison;
        return this;
    }

    /// <summary>
    ///     Declares <typeparamref name="TEnum" /> stored as its labels, as <see cref="Modeling.EnumTypeAttribute" />
    ///     does on the enum: written, read and filtered by each member's <c>[StoredAs]</c> label (or its own name),
    ///     in the dialect's own column (a PostgreSQL enum type, a MySQL <c>ENUM(...)</c>, or text the labels
    ///     restrict), which the migrations create. An enum declared neither way is stored as its number.
    /// </summary>
    /// <typeparam name="TEnum">The enum.</typeparam>
    /// <param name="storedName">The store's type name; the dialect's naming of the enum's name when omitted.</param>
    /// <returns>The same builder for chaining.</returns>
    public RelationalModelBuilder Enum<TEnum>(string? storedName = null) where TEnum : struct, global::System.Enum
    {
        _dialect.DeclareNativeEnum(RelationalNativeEnum.Describe<TEnum>(storedName ?? _dialect.TableName(typeof(TEnum).Name)));
        return this;
    }

    /// <summary>Maps <typeparamref name="TEntity" /> to a table and key.</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="configure">The fluent configuration.</param>
    /// <returns>The same builder for chaining.</returns>
    public RelationalModelBuilder Entity<TEntity>(Action<RelationalEntityBuilder<TEntity>> configure) where TEntity : class
    {
        var builder = new RelationalEntityBuilder<TEntity>(_dialect);
        configure(builder);
        _model.Add(builder.Build());
        return this;
    }

    internal RelationalModel Build()
    {
        if (_comparison is { } comparison)
        {
            foreach (var column in _model.Configurations.Values.SelectMany(configuration => configuration.Columns)
                         .Where(column => column is { HoldsText: true, DeclaresComparison: false }))
            {
                column.Comparison = comparison;
            }
        }

        // A constraint between two entities is checked once both are mapped, whichever was declared first.
        foreach (var configuration in _model.Configurations.Values)
        {
            foreach (var foreignKey in configuration.ForeignKeys)
            {
                var where = $"The foreign key '{configuration.EntityType.Name}.{foreignKey.Column.Property.Name}'";
                if (!_model.Configurations.TryGetValue(foreignKey.PrincipalType, out var principal))
                {
                    throw new InvalidOperationException(
                        $"{where} references '{foreignKey.PrincipalType.Name}', which the model does not map. Map it with Entity<{foreignKey.PrincipalType.Name}>(...).");
                }

                if (principal.HasCompositeKey)
                {
                    throw new NotSupportedException(
                        $"{where} references '{principal.EntityType.Name}', whose key spans several columns; a foreign key references a single-column key.");
                }

                var stored = Nullable.GetUnderlyingType(foreignKey.Column.StoredType) ?? foreignKey.Column.StoredType;
                if (stored != (Nullable.GetUnderlyingType(principal.Key.StoredType) ?? principal.Key.StoredType))
                {
                    throw new InvalidOperationException(
                        $"{where} is stored as {foreignKey.Column.StoredType.Name}, and the key of '{principal.EntityType.Name}' " +
                        $"as {principal.Key.StoredType.Name}: a foreign key holds the key it references.");
                }

                if (foreignKey.Column.HoldsText && foreignKey.Column.Comparison != principal.Key.Comparison)
                {
                    throw new InvalidOperationException(
                        $"{where} compares its text as {foreignKey.Column.Comparison}, and the key of '{principal.EntityType.Name}' as " +
                        $"{principal.Key.Comparison}: declare the same comparison on both, or a store refuses the constraint.");
                }

                var name = configuration.ForeignKeyName(foreignKey, principal);
                if (name.Length > _dialect.MaxIdentifierLength)
                {
                    throw new InvalidOperationException(
                        $"{where} is named '{name}', longer than the {_dialect.MaxIdentifierLength} characters {_dialect.System} keeps: " +
                        "give it a shorter name with ForeignKey<T>(member, onDelete, name).");
                }

                if (foreignKey.OnDelete == OnDelete.SetNull && (foreignKey.Column.IsRequired || configuration.Keys.Contains(foreignKey.Column)))
                {
                    throw new InvalidOperationException(
                        $"{where} sets the reference to null when its row is deleted, and the column is required: declare it optional, or choose another rule.");
                }
            }

            foreach (var check in configuration.Checks)
            {
                if (check.Name.Length > _dialect.MaxIdentifierLength)
                {
                    throw new InvalidOperationException(
                        $"The check constraint '{check.Name}' is longer than the {_dialect.MaxIdentifierLength} characters {_dialect.System} keeps.");
                }

                try
                {
                    SqlFilterRenderer.RenderInlined(_dialect, configuration, Query.FilterInterpreter.Interpret(Query.PredicateNormalizer.Declared(check.Predicate)));
                }
                catch (NotSupportedException inner)
                {
                    throw new NotSupportedException(
                        $"The check constraint '{check.Name}' on '{configuration.EntityType.Name}' cannot be rendered as SQL. {inner.Message}", inner);
                }
            }
        }

        return _model;
    }
}

/// <summary>Fluent configuration for one entity's relational mapping.</summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
public sealed class RelationalEntityBuilder<TEntity> where TEntity : class
{
    private readonly SqlDialect _dialect;
    private readonly Dictionary<string, string> _columnOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ignored = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RelationalConverter> _converters = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RelationalNavigation> _navigations = [];
    private readonly Dictionary<string, Modeling.SearchMode> _searchMembers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Member, bool Descending)> _clusteringMembers = [];
    private readonly Dictionary<string, (int Length, int Precision, int Scale)> _facets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Modeling.TextComparison> _comparisons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _previousNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object?> _defaults = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Modeling.StoreValue Value, string? Sql)> _generated = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _required = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RelationalDateStorage> _dates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _json = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Member, Type Principal, OnDelete OnDelete, string? Name)> _foreignKeys = [];
    private readonly List<RelationalCheck> _checks = [];
    private List<string>? _keyMembers;
    private string? _table;
    private string? _keyMember;
    private bool _keyIsGenerated;
    private string? _concurrencyMember;

    internal RelationalEntityBuilder(SqlDialect dialect)
    {
        _dialect = dialect;

        // The eQuantic.Core.Data.Modeling annotations seed the builder; fluent calls override them
        // (conventions < annotations < fluent). Annotations outside the relational vocabulary are ignored.
        if (Modeling.EntityAttribute.NameFor(typeof(TEntity)) is { } name)
        {
            _table = name;
        }

        foreach (var property in typeof(TEntity).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetCustomAttribute<Modeling.UnmappedAttribute>() is not null)
            {
                _ignored.Add(property.Name);
            }

            if (property.GetCustomAttribute<Modeling.StoredAsAttribute>() is { } stored)
            {
                _columnOverrides[property.Name] = stored.Name;
            }

            if (property.GetCustomAttribute<Modeling.EntityKeyAttribute>() is { } key)
            {
                _keyMember = property.Name;
                _keyIsGenerated = key.Generated;
            }

            if (property.GetCustomAttribute<Modeling.ConcurrencyTokenAttribute>() is not null)
            {
                _concurrencyMember = property.Name;
            }

            if (property.GetCustomAttribute<Modeling.SearchIndexAttribute>() is { } search)
            {
                _searchMembers[property.Name] = search.Mode;
            }

            if (property.GetCustomAttribute<Modeling.FacetAttribute>() is { } facet)
            {
                _facets[property.Name] = (facet.Length, facet.Precision, facet.Scale);
                if (facet.Comparison != Modeling.TextComparison.Store)
                {
                    _comparisons[property.Name] = facet.Comparison;
                }

                if (facet.Required)
                {
                    _required.Add(property.Name);
                }
            }

            if (property.GetCustomAttribute<Modeling.DateStorageAttribute>() is { } dates)
            {
                _dates[property.Name] = new RelationalDateStorage(dates.WithoutZone, dates.Precision);
            }

            var renames = property.GetCustomAttributes<Modeling.PreviousNameAttribute>().ToList();
            if (renames.Count > 0)
            {
                _previousNames[property.Name] = renames.Select(previous => previous.Name).ToList();
            }

            if (property.GetCustomAttribute<Modeling.DefaultValueAttribute>() is { } fallback)
            {
                _defaults[property.Name] = fallback.Value;
            }

            if (property.GetCustomAttribute<Modeling.StoreGeneratedAttribute>() is { } generated)
            {
                _generated[property.Name] = (generated.Value, null);
            }
        }

        foreach (var property in typeof(TEntity).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(candidate => candidate.GetCustomAttribute<Modeling.ClusteringKeyAttribute>() is not null)
                     .OrderBy(candidate => candidate.GetCustomAttribute<Modeling.ClusteringKeyAttribute>()!.Order))
        {
            _clusteringMembers.Add((property.Name, property.GetCustomAttribute<Modeling.ClusteringKeyAttribute>()!.Descending));
        }
    }

    /// <summary>Sets the table name (defaults to the entity type name through the dialect's naming convention).</summary>
    /// <param name="name">The table name.</param>
    public RelationalEntityBuilder<TEntity> Table(string name)
    {
        _table = name;
        return this;
    }

    /// <summary>
    ///     Declares the key member (defaults to a member named <c>Id</c>) — or a <b>composite key</b> with an
    ///     anonymous projection: <c>Key(x =&gt; new { x.OrderId, x.LineNumber })</c>, member order defining the
    ///     column order. Point lookups take the same shape as a tuple (<c>GetAsync((orderId, lineNumber))</c>);
    ///     a composite key cannot be database-generated.
    /// </summary>
    /// <typeparam name="TKey">The member (or anonymous projection) type.</typeparam>
    /// <param name="selector">The member selector.</param>
    /// <param name="generated">Whether the database generates the key (identity): inserts omit it and read it back.</param>
    public RelationalEntityBuilder<TEntity> Key<TKey>(Expression<Func<TEntity, TKey>> selector, bool generated = false)
    {
        if (selector.Body is NewExpression { Arguments.Count: > 1 } projection)
        {
            if (generated)
            {
                throw new InvalidOperationException(
                    $"Entity '{typeof(TEntity).Name}': a composite key cannot be database-generated.");
            }

            _keyMembers = projection.Arguments
                .Select(argument => argument is MemberExpression member
                    ? member.Member.Name
                    : throw new InvalidOperationException("A composite key projects entity members only (new { x.A, x.B })."))
                .ToList();
            _keyMember = _keyMembers[0];
            _keyIsGenerated = false;
            return this;
        }

        _keyMembers = null;
        _keyMember = selector.GetMemberName();
        _keyIsGenerated = generated;
        return this;
    }

    /// <summary>
    ///     Declares an ordered-read member — "I read this sorted" — materialized as a multi-column index with
    ///     the declared directions by the migration's <c>EnsureCollection()</c>. Call in order for several.
    /// </summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <param name="selector">The member selector.</param>
    /// <param name="descending">Whether the declared order is descending.</param>
    public RelationalEntityBuilder<TEntity> ClusteringKey<TMember>(Expression<Func<TEntity, TMember>> selector, bool descending = false)
    {
        _clusteringMembers.Add((selector.GetMemberName(), descending));
        return this;
    }

    /// <summary>Declares storage facets for a member: a length of text or bytes, a decimal precision/scale (the DDL sizes the column).</summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <param name="selector">The member selector.</param>
    /// <param name="length">
    ///     The maximum length of text, or of a <c>byte[]</c> (0 = the dialect's default). SQL Server, MySQL and MariaDB
    ///     index bytes only when they are sized; PostgreSQL does not size them. A length over what the store sizes,
    ///     <see cref="Modeling.FacetAttribute.Unbounded" /> included, is its unbounded type.
    /// </param>
    /// <param name="precision">The decimal precision (0 = the dialect's default).</param>
    /// <param name="scale">The decimal scale (with <paramref name="precision" />).</param>
    public RelationalEntityBuilder<TEntity> Facet<TMember>(Expression<Func<TEntity, TMember>> selector,
        int length = 0, int precision = 0, int scale = 0)
    {
        _facets[selector.GetMemberName()] = (length, precision, scale);
        return this;
    }

    /// <summary>
    ///     Declares how the store compares a text member, as <c>[Facet(Comparison = …)]</c> does, over the model's own
    ///     declaration (<see cref="RelationalModelBuilder.CompareText" />): the migrations give the column a collation
    ///     that compares so, and the drift check expects it. PostgreSQL compares exactly without one.
    /// </summary>
    /// <typeparam name="TMember">The member type, stored as text.</typeparam>
    /// <param name="selector">The member selector.</param>
    /// <param name="comparison">How it compares.</param>
    public RelationalEntityBuilder<TEntity> CompareText<TMember>(Expression<Func<TEntity, TMember>> selector,
        Modeling.TextComparison comparison)
    {
        _comparisons[selector.GetMemberName()] = comparison;
        return this;
    }

    /// <summary>
    ///     Declares a member the store must hold a value for, as <c>[Facet(Required = true)]</c> does: the migrations
    ///     create its column <c>NOT NULL</c>, the store refuses a row that leaves it null, and the drift check expects it
    ///     so. Adding a required column to a table with rows needs the value they take (<see cref="Default{TMember}" />).
    /// </summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <param name="selector">The member selector.</param>
    public RelationalEntityBuilder<TEntity> Required<TMember>(Expression<Func<TEntity, TMember>> selector)
    {
        _required.Add(selector.GetMemberName());
        return this;
    }

    /// <summary>
    ///     Declares how a date member is stored, as <see cref="Modeling.DateStorageAttribute" /> does: without its zone
    ///     (the UTC wall time) or with it, and to <paramref name="precision" /> fractional digits of a second. Values
    ///     are written as UTC whatever the session's time zone, rounded to the precision, and read back as UTC.
    /// </summary>
    /// <typeparam name="TMember">The member type (<c>DateTime</c> or <c>DateTimeOffset</c>).</typeparam>
    /// <param name="selector">The member selector.</param>
    /// <param name="withoutZone">Whether the column holds the UTC wall time with no zone attached.</param>
    /// <param name="precision">The fractional digits of a second kept, 0 to 6; <c>-1</c> keeps the store's own.</param>
    public RelationalEntityBuilder<TEntity> DateStorage<TMember>(Expression<Func<TEntity, TMember>> selector,
        bool withoutZone, int precision = -1)
    {
        _dates[selector.GetMemberName()] = new RelationalDateStorage(withoutZone, precision);
        return this;
    }

    /// <summary>
    ///     Stores a <c>string</c> member that holds serialized JSON in the store's JSON column: <c>jsonb</c> on PostgreSQL,
    ///     <c>JSON</c> on MySQL and MariaDB, <c>nvarchar(max)</c> held to JSON by an <c>ISJSON</c> check on SQL Server. The
    ///     store refuses a value that is not JSON, and reads it back as its own rendering of it (PostgreSQL and MySQL
    ///     normalize whitespace and key order), equal as JSON. A member that is not a <c>string</c> is refused when the
    ///     model is built.
    /// </summary>
    /// <typeparam name="TMember">The member type, <c>string</c>.</typeparam>
    /// <param name="selector">The member selector.</param>
    public RelationalEntityBuilder<TEntity> Json<TMember>(Expression<Func<TEntity, TMember>> selector)
    {
        _json.Add(selector.GetMemberName());
        return this;
    }

    /// <summary>Overrides the stored column name for a member (the dialect's naming convention applies otherwise).</summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <param name="selector">The member selector.</param>
    /// <param name="columnName">The column name.</param>
    public RelationalEntityBuilder<TEntity> Column<TMember>(Expression<Func<TEntity, TMember>> selector, string columnName)
    {
        _columnOverrides[selector.GetMemberName()] = columnName;
        return this;
    }

    /// <summary>
    ///     Records a stored name this member used to have, so a rename reads as a rename rather than as one
    ///     column dropped and another added — which is the difference between keeping the data and losing it.
    ///     Call it more than once for a member renamed more than once.
    /// </summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <param name="selector">The member selector.</param>
    /// <param name="previousName">The stored name it used to have.</param>
    public RelationalEntityBuilder<TEntity> PreviousName<TMember>(Expression<Func<TEntity, TMember>> selector, string previousName)
    {
        var member = selector.GetMemberName();
        if (!_previousNames.TryGetValue(member, out var names))
        {
            _previousNames[member] = names = [];
        }

        names.Add(previousName);
        return this;
    }

    /// <summary>
    ///     The value existing records take when this member is added to a model already in production. Without
    ///     it, adding a member produces a change that refuses to run: the value is a domain decision and the
    ///     engine will not guess it — see <c>[DefaultValue]</c> for what that costs on a document store.
    /// </summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <param name="selector">The member selector.</param>
    /// <param name="value">The value existing records take.</param>
    public RelationalEntityBuilder<TEntity> Default<TMember>(Expression<Func<TEntity, TMember>> selector, TMember value)
    {
        _defaults[selector.GetMemberName()] = value;
        return this;
    }

    /// <summary>
    ///     Declares a column outside the key whose value the store assigns on insert, as
    ///     <see cref="Modeling.StoreGeneratedAttribute" /> does: the next number of a sequence for an integral member,
    ///     the store's clock for a date (or the kind given). Inserts leave the column out and read the store's value
    ///     back onto the entity, updates never write it, and a bulk insert leaves it to the store.
    /// </summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <param name="selector">The member selector.</param>
    /// <param name="value">What the store assigns; inferred from the member's type by default.</param>
    public RelationalEntityBuilder<TEntity> Generated<TMember>(Expression<Func<TEntity, TMember>> selector,
        Modeling.StoreValue value = Modeling.StoreValue.Inferred)
    {
        _generated[Modeling.StoreGeneratedAttribute.OwnMember(selector.GetMemberPath(), typeof(TEntity))] = (value, null);
        return this;
    }

    /// <summary>
    ///     Declares a store-generated column whose default is the given SQL expression (a relational escape hatch
    ///     for what no <see cref="Modeling.StoreValue" /> says, such as a schema another tool created). It behaves as
    ///     any store-generated column: left out of inserts, read back, never written by an update.
    /// </summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <param name="selector">The member selector.</param>
    /// <param name="defaultSql">The store's default expression, as SQL in this dialect.</param>
    public RelationalEntityBuilder<TEntity> Generated<TMember>(Expression<Func<TEntity, TMember>> selector, string defaultSql)
    {
        if (string.IsNullOrWhiteSpace(defaultSql))
        {
            throw new ArgumentException("A store default needs its SQL expression.", nameof(defaultSql));
        }

        _generated[Modeling.StoreGeneratedAttribute.OwnMember(selector.GetMemberPath(), typeof(TEntity))] = (Modeling.StoreValue.Inferred, defaultSql);
        return this;
    }

    /// <summary>Excludes a member from the mapping (navigations are excluded automatically; this is for the rest).</summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <param name="selector">The member selector.</param>
    public RelationalEntityBuilder<TEntity> Ignore<TMember>(Expression<Func<TEntity, TMember>> selector)
    {
        _ignored.Add(selector.GetMemberName());
        return this;
    }

    /// <summary>
    ///     Declares a <b>reference navigation with an explicit foreign key</b> — for schemas the
    ///     <c>{Nav}Id</c> convention does not fit. <c>Include</c> loads it with one follow-up <c>IN</c> query.
    /// </summary>
    /// <typeparam name="TTarget">The referenced entity type.</typeparam>
    /// <param name="navigation">The navigation selector.</param>
    /// <param name="foreignKey">The foreign-key member on <b>this</b> entity.</param>
    public RelationalEntityBuilder<TEntity> Reference<TTarget>(
        Expression<Func<TEntity, TTarget?>> navigation, Expression<Func<TEntity, object?>> foreignKey)
        where TTarget : class
    {
        _navigations.Add(new RelationalNavigation(navigation.GetMemberName(), foreignKey.GetMemberName(), Collection: false));
        return this;
    }

    /// <summary>
    ///     Declares a <b>collection navigation with an explicit foreign key</b> — for schemas the
    ///     <c>{Entity}Id</c> convention does not fit. <c>Include</c> loads it with one follow-up <c>IN</c> query.
    /// </summary>
    /// <typeparam name="TElement">The element entity type.</typeparam>
    /// <param name="navigation">The navigation selector.</param>
    /// <param name="foreignKey">The foreign-key member on the <b>element</b>, pointing back at this entity's key.</param>
    public RelationalEntityBuilder<TEntity> Collection<TElement>(
        Expression<Func<TEntity, IEnumerable<TElement>?>> navigation, Expression<Func<TElement, object?>> foreignKey)
        where TElement : class
    {
        _navigations.Add(new RelationalNavigation(navigation.GetMemberName(), foreignKey.GetMemberName(), Collection: true));
        return this;
    }

    /// <summary>
    ///     Declares a <b>foreign key</b>: the member references the key of <typeparamref name="TPrincipal" />, and the
    ///     store refuses a row that points at a row that is not there. The migration that creates this table creates the
    ///     constraint, once all of its tables exist, and a flush writes a referenced row before the rows that reference it
    ///     (and deletes them before it). Refused when the model is built if the principal is not mapped, has a composite
    ///     key or a key of another type, and for <see cref="OnDelete.SetNull" /> on a required member.
    /// </summary>
    /// <typeparam name="TPrincipal">The referenced entity.</typeparam>
    /// <param name="member">The referencing member, on this entity.</param>
    /// <param name="onDelete">What deleting the referenced row does to this one.</param>
    /// <param name="name">The constraint's name; <c>fk_{table}_{principal table}_{column}</c> when unset.</param>
    public RelationalEntityBuilder<TEntity> ForeignKey<TPrincipal>(Expression<Func<TEntity, object?>> member,
        OnDelete onDelete = OnDelete.NoAction, string? name = null)
        where TPrincipal : class
    {
        _foreignKeys.Add((member.GetMemberName(), typeof(TPrincipal), onDelete, name));
        return this;
    }

    /// <summary>
    ///     Declares a <b>check constraint</b>: every row of the table satisfies the predicate, which renders as SQL the way
    ///     a filtered index's does (its values inlined), and the store refuses a write that breaks it. Refused when the
    ///     model is built if the predicate cannot be rendered.
    /// </summary>
    /// <param name="name">The constraint's name.</param>
    /// <param name="predicate">What every row satisfies.</param>
    public RelationalEntityBuilder<TEntity> Check(string name, Expression<Func<TEntity, bool>> predicate)
    {
        _checks.Add(new RelationalCheck(
            !string.IsNullOrWhiteSpace(name) ? name : throw new ArgumentException("A check constraint needs a name.", nameof(name)),
            predicate ?? throw new ArgumentNullException(nameof(predicate))));
        return this;
    }

    /// <summary>
    ///     Declares a <b>value converter</b>: the member (a Value Object, an enum-as-string — any domain type)
    ///     stores as the scalar <typeparamref name="TStored" />. The conversion applies everywhere the member
    ///     crosses the engine — DDL column type, inserts and updates (set-based included), filter values and
    ///     materialization — so the domain type never leaks to the driver.
    /// </summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <typeparam name="TStored">The stored scalar type.</typeparam>
    /// <param name="selector">The member selector.</param>
    /// <param name="toStored">Converts the member value into the stored value.</param>
    /// <param name="fromStored">Converts the stored value back into the member value.</param>
    public RelationalEntityBuilder<TEntity> Converts<TMember, TStored>(
        Expression<Func<TEntity, TMember>> selector,
        Func<TMember, TStored> toStored,
        Func<TStored, TMember> fromStored)
    {
        _converters[selector.GetMemberName()] = new RelationalConverter(
            typeof(TStored),
            value => value is null ? null : toStored((TMember)value),
            value => value is null ? null : fromStored((TStored)value));
        return this;
    }

    /// <summary>
    ///     Declares the <b>optimistic-concurrency token</b> (an <c>int</c>, <c>long</c> or <c>Guid</c> member):
    ///     every update and delete of the entity matches the token it read (<c>WHERE … AND version = @old</c>)
    ///     and bumps it; a commit whose writes miss rows throws <c>ConcurrencyConflictException</c> and rolls
    ///     back — the lost update is caught, not silently overwritten.
    /// </summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <param name="selector">The member selector.</param>
    public RelationalEntityBuilder<TEntity> ConcurrencyToken<TMember>(Expression<Func<TEntity, TMember>> selector)
    {
        _concurrencyMember = selector.GetMemberName();
        return this;
    }

    /// <summary>
    ///     Declares a search-indexed text member. Relational <c>LIKE</c> already pushes down — this is about the
    ///     <b>index</b>: on PostgreSQL the migration's <c>EnsureCollection()</c> materializes a GIN trigram index
    ///     (<c>pg_trgm</c>) so <c>Contains</c>/<c>EndsWith</c> stop scanning; dialects without an equivalent
    ///     ignore the declaration (same semantics, unindexed plan — <c>Explain()</c> says which).
    /// </summary>
    /// <param name="selector">The member selector.</param>
    /// <param name="mode">What the search should serve (<see cref="Modeling.SearchMode.Contains" /> by default).</param>
    public RelationalEntityBuilder<TEntity> SearchIndex(Expression<Func<TEntity, string?>> selector,
        Modeling.SearchMode mode = Modeling.SearchMode.Contains)
    {
        _searchMembers[selector.GetMemberName()] = mode;
        return this;
    }

    internal RelationalEntityConfiguration<TEntity> Build()
    {
        // A JSON member the dialect cannot store would otherwise fall out of the mapping without a word: the
        // insert writes NULL, the read returns nothing, and nothing fails. Refused here instead, by name.
        foreach (var property in typeof(TEntity).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property is { CanRead: true, CanWrite: true } && Modeling.JsonMembers.Is(property.PropertyType)
                && !_ignored.Contains(property.Name) && !_converters.ContainsKey(property.Name)
                && !_dialect.IsDocumentColumn(property.PropertyType))
            {
                throw new NotSupportedException(
                    $"Entity '{typeof(TEntity).Name}' has the JSON member '{property.Name}', and {_dialect.System} has no " +
                    "JSON document column to store it in. Map it with Converts(...) to a string, or Ignore(...) it.");
            }
        }

        // A date declaration is refused here, by name, when it cannot apply: a member that is not a date, a precision
        // the store cannot keep, or a member that also declares its own converter (the two would fight over the value).
        foreach (var (member, dates) in _dates)
        {
            var property = typeof(TEntity).GetProperty(member, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                           ?? throw new InvalidOperationException(
                               $"Entity '{typeof(TEntity).Name}' has no member '{member}' to declare a date storage for.");
            Modeling.DateStorageRules.Validate(property.PropertyType, dates.Precision, $"{typeof(TEntity).Name}.{property.Name}",
                _dialect.System);
            if (_converters.ContainsKey(property.Name))
            {
                throw new InvalidOperationException(
                    $"'{typeof(TEntity).Name}.{property.Name}' declares both a date storage and its own converter; " +
                    "declare one of them.");
            }
        }

        // A JSON text declaration applies to a string member, which holds the JSON's text, and to nothing else: a JSON
        // document member (JsonNode and its kin) is stored as JSON already.
        foreach (var member in _json)
        {
            var property = typeof(TEntity).GetProperty(member, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                           ?? throw new InvalidOperationException(
                               $"Entity '{typeof(TEntity).Name}' has no member '{member}' to store as JSON.");
            if (property.PropertyType != typeof(string))
            {
                throw new InvalidOperationException(
                    $"'{typeof(TEntity).Name}.{property.Name}' is declared stored as JSON, which a string member holding " +
                    $"JSON text is; it is a {property.PropertyType.Name}.");
            }

            if (_converters.ContainsKey(property.Name))
            {
                throw new InvalidOperationException(
                    $"'{typeof(TEntity).Name}.{property.Name}' declares both JSON storage and its own converter; declare one of them.");
            }
        }

        // Scalar members and collections of scalars (an array column, or a JSON one) map to columns; entity
        // references and entity collections are navigations — loaded through Include, never selected.
        var columns = typeof(TEntity)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property is { CanRead: true, CanWrite: true }
                               && property.GetIndexParameters().Length == 0
                               && !_ignored.Contains(property.Name)
                               && (IsMapped(property.PropertyType) || _converters.ContainsKey(property.Name)))
            .Select(property =>
            {
                var facet = _facets.TryGetValue(property.Name, out var declared) ? declared : default;
                var dates = _dates.TryGetValue(property.Name, out var declaredDates) ? declaredDates : null;
                // A member's own converter wins: what it writes is what the column holds.
                var isJsonList = _dialect.StoresListsAsJson && !_converters.ContainsKey(property.Name)
                                                            && ScalarLists.ElementOf(property.PropertyType) is not null;
                return new RelationalColumn(property,
                    _columnOverrides.TryGetValue(property.Name, out var explicitName) ? explicitName : _dialect.ColumnName(property.Name),
                    _converters.TryGetValue(property.Name, out var converter) ? converter : dates?.Converter(property.PropertyType))
                {
                    IsRequired = _required.Contains(property.Name),
                    DateStorage = dates,
                    IsJsonText = isJsonList || _json.Contains(property.Name),
                    ListDialect = isJsonList ? _dialect : null,
                    Length = facet.Length,
                    Comparison = _comparisons.GetValueOrDefault(property.Name),
                    DeclaresComparison = _comparisons.ContainsKey(property.Name),
                    Precision = facet.Precision,
                    Scale = facet.Scale,
                    PreviousNames = _previousNames.TryGetValue(property.Name, out var renamed) ? renamed : [],
                    DefaultValue = _defaults.TryGetValue(property.Name, out var fallback) ? fallback : null,
                    IsStoreGenerated = _generated.ContainsKey(property.Name),
                    StoreValue = _generated.TryGetValue(property.Name, out var generated) && generated.Sql is null
                        ? Modeling.StoreGeneratedAttribute.Resolve(generated.Value,
                            _converters.TryGetValue(property.Name, out var stored) ? stored.StoredType : property.PropertyType,
                            $"{typeof(TEntity).Name}.{property.Name}")
                        : Modeling.StoreValue.Inferred,
                    StoreDefaultSql = generated.Sql,
                };
            })
            .ToList();

        foreach (var member in _required)
        {
            if (columns.All(candidate => !string.Equals(candidate.Property.Name, member, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Entity '{typeof(TEntity).Name}' has no mapped member '{member}' to declare required.");
            }
        }

        foreach (var member in _comparisons.Keys)
        {
            if (columns.FirstOrDefault(candidate => string.Equals(candidate.Property.Name, member, StringComparison.OrdinalIgnoreCase))
                is not { HoldsText: true })
            {
                throw new InvalidOperationException(
                    $"'{typeof(TEntity).Name}.{member}' declares how its text compares, and it is not a member the model stores as text.");
            }
        }

        foreach (var member in _generated.Keys)
        {
            if (columns.All(candidate => !string.Equals(candidate.Property.Name, member, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Entity '{typeof(TEntity).Name}' has no mapped member '{member}' to declare store-generated.");
            }

            if (!_dialect.ReadsBackInsertedValues)
            {
                throw new NotSupportedException(
                    $"'{typeof(TEntity).Name}.{member}' is declared store-generated, and {_dialect.System} cannot read a value " +
                    "back from an insert. Assign the value on the client instead.");
            }

            if (_dialect.ReadsBackByKey && _keyIsGenerated && _dialect.LastGeneratedKeySql is null)
            {
                throw new NotSupportedException(
                    $"'{typeof(TEntity).Name}.{member}' is declared store-generated, and {_dialect.System} reads it back by the " +
                    "row's key, which the store generates here and cannot hand back. Assign the key on the client " +
                    "(a Guid, for one) and the store-generated members are read back.");
            }
        }

        if (_dialect.NumbersOneColumnPerTable)
        {
            var numbered = columns.Where(column => column.StoreValue == Modeling.StoreValue.Sequence)
                .Select(column => column.Property.Name).ToList();
            if (numbered.Count > (_keyIsGenerated ? 0 : 1))
            {
                throw new NotSupportedException(
                    $"'{typeof(TEntity).Name}.{numbered[^1]}' is declared numbered by the store, and {_dialect.System} numbers one column " +
                    $"per table, which is '{(_keyIsGenerated ? "the key" : numbered[0])}' here. Assign one of the two on the client.");
            }
        }

        // An enum declared stored as its labels on its own type ([EnumType]) is declared here, the first time a
        // column uses it; Enum<TEnum>(...) on the model builder declares it ahead and wins.
        foreach (var column in columns.Where(column => column.Converter is null))
        {
            if (RelationalNativeEnum.EnumOf(column.StoredType) is { } enumType && _dialect.NativeEnumOf(enumType) is null
                && Modeling.EnumTypeAttribute.For(enumType) is { } declared)
            {
                _dialect.DeclareNativeEnum(RelationalNativeEnum.Describe(enumType, declared.Name ?? _dialect.TableName(enumType.Name)));
            }
        }

        foreach (var converted in _converters)
        {
            if (columns.All(column => !string.Equals(column.Property.Name, converted.Key, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Entity '{typeof(TEntity).Name}' has no member '{converted.Key}' to convert.");
            }

            if (!ScalarLists.IsScalar(converted.Value.StoredType))
            {
                throw new InvalidOperationException(
                    $"The converter for '{converted.Key}' must store a scalar type; '{converted.Value.StoredType.Name}' is not.");
            }
        }

        var keyMember = _keyMember ?? "Id";
        var key = columns.FirstOrDefault(column => string.Equals(column.Property.Name, keyMember, StringComparison.OrdinalIgnoreCase))
                  ?? throw new InvalidOperationException(
                      $"Entity '{typeof(TEntity).Name}' has no mapped member '{keyMember}'; declare the key with Key(x => ...).");

        RelationalColumn? concurrencyToken = null;
        if (_concurrencyMember is not null)
        {
            concurrencyToken = columns.FirstOrDefault(column =>
                                   string.Equals(column.Property.Name, _concurrencyMember, StringComparison.OrdinalIgnoreCase))
                               ?? throw new InvalidOperationException(
                                   $"Entity '{typeof(TEntity).Name}' has no mapped member '{_concurrencyMember}' to use as the concurrency token.");
            var type = Nullable.GetUnderlyingType(concurrencyToken.Property.PropertyType) ?? concurrencyToken.Property.PropertyType;
            if (type != typeof(int) && type != typeof(long) && type != typeof(Guid))
            {
                throw new InvalidOperationException(
                    $"The concurrency token '{_concurrencyMember}' must be an int, long or Guid (it is bumped on every write).");
            }
        }

        var searchColumns = new List<RelationalSearchColumn>();
        foreach (var (member, mode) in _searchMembers)
        {
            var column = columns.FirstOrDefault(candidate =>
                             string.Equals(candidate.Property.Name, member, StringComparison.OrdinalIgnoreCase))
                         ?? throw new InvalidOperationException(
                             $"Entity '{typeof(TEntity).Name}' has no mapped member '{member}' to search-index.");
            searchColumns.Add(new RelationalSearchColumn(column, mode));
        }

        var keys = (_keyMembers ?? [keyMember])
            .Select(member => columns.FirstOrDefault(candidate =>
                                  string.Equals(candidate.Property.Name, member, StringComparison.OrdinalIgnoreCase))
                              ?? throw new InvalidOperationException(
                                  $"Entity '{typeof(TEntity).Name}' has no mapped member '{member}' in the composite key."))
            .ToList();

        if (keys.Concat(concurrencyToken is null ? [] : [concurrencyToken]).FirstOrDefault(column => column.IsStoreGenerated) is { } misplaced)
        {
            throw new InvalidOperationException(
                $"'{typeof(TEntity).Name}.{misplaced.Property.Name}' is a key or the concurrency token, and cannot also be " +
                "declared store-generated. A key the store generates is declared with Key(x => x.Member, generated: true).");
        }

        var clusteringColumns = _clusteringMembers
            .Select(declared => new RelationalClusteringColumn(
                columns.FirstOrDefault(candidate =>
                    string.Equals(candidate.Property.Name, declared.Member, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"Entity '{typeof(TEntity).Name}' has no mapped member '{declared.Member}' to cluster by."),
                declared.Descending))
            .ToList();

        var foreignKeys = _foreignKeys.Select(declared => new RelationalForeignKey(
            columns.FirstOrDefault(column => string.Equals(column.Property.Name, declared.Member, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"The foreign key '{typeof(TEntity).Name}.{declared.Member}' names a member the model does not map."),
            declared.Principal, declared.OnDelete, declared.Name)).ToList();

        return new RelationalEntityConfiguration<TEntity>(
            _table ?? _dialect.TableName(typeof(TEntity).Name), columns, keys[0], _keyIsGenerated, concurrencyToken, _navigations,
            searchColumns, keys, clusteringColumns)
        {
            ForeignKeys = foreignKeys,
            Checks = _checks.ToList(),
        };
    }

    private bool IsMapped(Type type) =>
        ScalarLists.IsScalar(type) || _dialect.IsDocumentColumn(type) || ScalarLists.ElementOf(type) is not null;
}
