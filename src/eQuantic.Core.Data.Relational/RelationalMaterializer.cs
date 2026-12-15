using System.Collections;
using System.Data.Common;
using System.Reflection;

namespace eQuantic.Core.Data.Relational;

/// <summary>
///     Materializes <see cref="DbDataReader" /> rows into entities by ordinal, against the column list the
///     SELECT was rendered from — no name lookups per row. Provider CLR values assign directly; the two common
///     impedance gaps are bridged (driver arrays into <c>List&lt;T&gt;</c> members, numeric/enum coercions).
/// </summary>
internal static class RelationalMaterializer
{
    /// <summary>Materializes the current row.</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="reader">The reader, positioned on a row.</param>
    /// <param name="selected">The columns the SELECT listed, in ordinal order.</param>
    public static TEntity Materialize<TEntity>(DbDataReader reader, IReadOnlyList<RelationalColumn> selected) =>
        (TEntity)Materialize(typeof(TEntity), reader, selected);

    /// <summary>Materializes the current row (non-generic — the include loader works over runtime types).</summary>
    public static object Materialize(Type entityType, DbDataReader reader, IReadOnlyList<RelationalColumn> selected)
    {
        // Generated accessors (shipped with the package's source generator) replace the reflection calls —
        // construction and member writes become direct code; reflection remains the fallback contract.
        var accessor = eQuantic.Core.Data.Repository.EntityAccessors.For(entityType);
        var entity = accessor?.Create() ?? Activator.CreateInstance(entityType)!;
        for (var ordinal = 0; ordinal < selected.Count; ordinal++)
        {
            // A NULL is written too: skipped, a member the entity initializes would read its initializer, not what
            // the row holds.
            var column = selected[ordinal];
            var value = reader.IsDBNull(ordinal)
                ? NullFor(column.Property.PropertyType)
                : Cell(column, Read(reader, ordinal), column.Property.PropertyType);
            if (accessor is not null)
            {
                accessor.Set(entity, column.Property.Name, value);
            }
            else
            {
                column.Property.SetValue(entity, value);
            }
        }

        return entity;
    }

    /// <summary>
    ///     Materializes the current row of an <b>arbitrary</b> result set (a <c>FromSql</c> escape hatch),
    ///     matching the reader's column names to the mapped columns; unmatched result columns are ignored.
    /// </summary>
    public static TEntity MaterializeByName<TEntity>(DbDataReader reader, RelationalEntityConfiguration configuration)
    {
        var entity = Activator.CreateInstance<TEntity>()!;
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            var name = reader.GetName(ordinal);
            var column = configuration.Columns.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
            if (column is null)
            {
                continue;
            }

            if (reader.IsDBNull(ordinal))
            {
                column.Property.SetValue(entity, NullFor(column.Property.PropertyType));
            }
            else
            {
                Assign(entity, column, Read(reader, ordinal));
            }
        }

        return entity;
    }

    /// <summary>
    ///     What a NULL cell reads as in a member of <paramref name="memberType" />: <c>null</c>, or the type's default
    ///     where it cannot hold one, as a projection reads it. Never the value the member was initialized with.
    /// </summary>
    internal static object? NullFor(Type memberType) =>
        memberType.IsValueType && Nullable.GetUnderlyingType(memberType) is null ? Activator.CreateInstance(memberType) : null;

    /// <summary>
    ///     A cell's value as the driver hands it, except where the driver converts a stored label into a CLR enum itself
    ///     (Npgsql does, for an enum type the data source maps). The driver fails on a label the enum does not declare,
    ///     which a newer version wrote during a rolling update or before a rollback, so that cell is read as its label
    ///     text and <see cref="Modeling.EnumLabels.Parse" /> names the member: the one marked <c>[UnknownLabel]</c> for a
    ///     label it does not declare. Every engine then reads a label the same way.
    /// </summary>
    /// <remarks>
    ///     A single enum cell says so in its field type, and is read as text at once. An array cell does not (Npgsql reports
    ///     every array as <see cref="Array" />, whatever its elements are, and an enum array may hold its labels or its
    ///     numbers), so it is read as the driver hands it, and as its labels only when the driver refuses one of them.
    /// </remarks>
    /// <param name="reader">The reader, positioned on a row.</param>
    /// <param name="ordinal">The cell, which is not NULL.</param>
    internal static object Read(DbDataReader reader, int ordinal)
    {
        var type = reader.GetFieldType(ordinal);
        if (type.IsEnum)
        {
            return reader.GetFieldValue<string>(ordinal);
        }

        if (type != typeof(Array) && type.GetElementType() is not { IsEnum: true })
        {
            return reader.GetValue(ordinal);
        }

        try
        {
            return reader.GetValue(ordinal);
        }
        catch (InvalidCastException refused)
        {
            return Labels(reader, ordinal, refused);
        }
    }

    private static string?[] Labels(DbDataReader reader, int ordinal, InvalidCastException refused)
    {
        try
        {
            return reader.GetFieldValue<string?[]>(ordinal);
        }
        catch (InvalidCastException)
        {
            // Not an array of labels after all: the driver's own refusal says what is wrong.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refused);
            throw;
        }
    }

    /// <summary>Converts a reader value into a target CLR type (nullable unwrap, enum and numeric coercions).</summary>
    internal static object? ChangeValue(object? value, Type target)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        var type = Nullable.GetUnderlyingType(target) ?? target;
        if (type.IsInstanceOfType(value))
        {
            return value;
        }

        if (value is string json && Modeling.JsonMembers.Is(type))
        {
            return Modeling.JsonMembers.Parse(json, type);
        }

        if (type.IsEnum && value is string label)
        {
            return Modeling.EnumLabels.Parse(type, label);
        }

        // An enum the driver read from its labels reads into a string as the label it was stored as, as the label
        // text read from a single cell does, never as the member's name.
        if (type == typeof(string) && value is Enum member)
        {
            return Modeling.EnumLabels.Label(member);
        }

        // A driver may read a date or a time of day as DateOnly or TimeOnly (Npgsql from 10 does, for `date` and
        // `time`). A DateTime or TimeSpan member reads it as it always did: the date at midnight with no kind, and the
        // time of day as its offset from midnight.
        switch (value)
        {
            case DateOnly date when type == typeof(DateTime):
                return date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            case DateOnly date when type == typeof(DateTimeOffset):
                return new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), TimeSpan.Zero);
            // A DateTimeOffset member is an instant. PostgreSQL's timestamptz and MySQL's datetime hold it in UTC, and
            // their drivers read it back as a DateTime (UTC, or with no kind): it reads as that instant, at offset zero.
            // Only a local DateTime carries a zone of its own to keep.
            case DateTime moment when type == typeof(DateTimeOffset):
                return moment.Kind == DateTimeKind.Local
                    ? new DateTimeOffset(moment)
                    : new DateTimeOffset(DateTime.SpecifyKind(moment, DateTimeKind.Utc), TimeSpan.Zero);
            case TimeOnly time when type == typeof(TimeSpan):
                return time.ToTimeSpan();
        }

        return type.IsEnum ? Enum.ToObject(type, value) : Convert.ChangeType(value, type);
    }

    /// <summary>
    ///     Materializes one cell into the target CLR type, through the column's converter and the same
    ///     impedance bridges the entity path applies — the shared per-cell pipeline behind entity assignment
    ///     and reader-direct projections.
    /// </summary>
    internal static object? Cell(RelationalColumn column, object value, Type memberType)
    {
        // A converted column materializes through its converter — the stored scalar becomes the domain value.
        if (column.Converter is { } converter)
        {
            return converter.FromStored(ChangeValue(value, converter.StoredType));
        }

        return Coerce(value, memberType);
    }

    private static void Assign(object entity, RelationalColumn column, object value) =>
        column.Property.SetValue(entity, Cell(column, value, column.Property.PropertyType));

    /// <summary>Coerces a provider value into a member type (nullable unwrap, jsonb, arrays, enum/numeric).</summary>
    private static object? Coerce(object value, Type memberType)
    {
        var target = Nullable.GetUnderlyingType(memberType) ?? memberType;

        if (target.IsInstanceOfType(value))
        {
            return value;
        }

        // A JSON document member comes back as JSON text; parsed into the member's own type.
        if (value is string text && Modeling.JsonMembers.Is(target))
        {
            return Modeling.JsonMembers.Parse(text, target);
        }

        // Document columns (jsonb) come back as JSON text; shape them into the member's dictionary.
        if (value is string json && typeof(System.Collections.IDictionary).IsAssignableFrom(target))
        {
            return System.Text.Json.JsonSerializer.Deserialize(json, target);
        }

        // An array of another element type (an enum array read as its labels) converts element by element.
        if (value is Array source && target.IsArray && target.GetElementType() is { } elementType)
        {
            var converted = Array.CreateInstance(elementType, source.Length);
            for (var index = 0; index < source.Length; index++)
            {
                converted.SetValue(ChangeValue(source.GetValue(index), elementType), index);
            }

            return converted;
        }

        // A driver hands collections back as arrays; shape them into the member's List<T>.
        if (value is Array array && !target.IsArray && typeof(IEnumerable).IsAssignableFrom(target) && target.IsGenericType)
        {
            var element = target.GetGenericArguments()[0];
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!;
            foreach (var item in array)
            {
                list.Add(ChangeValue(item, element));
            }

            return list;
        }

        return ChangeValue(value, target);
    }
}
