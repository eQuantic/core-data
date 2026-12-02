using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace eQuantic.Core.Data.Modeling;

/// <summary>
///     Declares that an enum is stored as its <b>labels</b>, and that the store holds no other value for it: each
///     member is written as its <c>[StoredAs]</c> label (or its own name), read back from it and filtered by it.
///     Each provider uses its own mechanism: a PostgreSQL enum type named <see cref="Name" />, a MySQL/MariaDB
///     <c>ENUM(...)</c> column, a SQL Server text column with a <c>CHECK</c> on the labels, and the label as a
///     string on MongoDB, Cosmos DB and Cassandra (which have no enum type to restrict it).
///     <para>An enum without it is stored as its number, as it always was.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Enum)]
public sealed class EnumTypeAttribute : Attribute
{
    /// <summary>Declares the enum with the store's naming convention for its type name.</summary>
    public EnumTypeAttribute()
    {
    }

    /// <summary>Declares the enum with an explicit type name (where the store has enum types).</summary>
    /// <param name="name">The type name, unquoted.</param>
    public EnumTypeAttribute(string name) => Name = name;

    /// <summary>The store's type name; <c>null</c> takes the store's naming convention.</summary>
    public string? Name { get; }

    /// <summary>The declaration on <paramref name="enumType" />, or <c>null</c> when it is stored as its number.</summary>
    /// <param name="enumType">The enum.</param>
    public static EnumTypeAttribute? For(Type enumType) =>
        GetCustomAttribute(enumType, typeof(EnumTypeAttribute)) as EnumTypeAttribute;
}

/// <summary>
///     Marks the member of an enum stored as its labels (<see cref="EnumTypeAttribute" />) that a stored label the enum
///     does not declare reads as, instead of failing the read. A label a newer version of the application added is in
///     the store before every reader knows it: during a rolling update, and after a rollback, the previous version reads
///     rows the new one wrote. With this member, such a row reads; without it, the read fails, as it always did.
///     <para>
///         The member stands for a label, so it has none of its own: it is not part of the stored type, a migration
///         does not create it, and a drift check does not look for it. Writing it, or comparing a member with it in a
///         filter, is refused, since there is no label to write or to compare with. One member at most carries it, and
///         never with <c>[StoredAs]</c>.
///     </para>
///     <para>
///         A label it stands for has no rank among the members: no ordered comparison matches it, an order puts it where
///         null goes, and a minimum or a maximum leaves it out, on every engine.
///     </para>
/// </summary>
[AttributeUsage(AttributeTargets.Field)]
public sealed class UnknownLabelAttribute : Attribute;

/// <summary>What the store assigns to a store-generated member on insert.</summary>
public enum StoreValue
{
    /// <summary>Inferred from the member: <see cref="Sequence" /> for an integral one, <see cref="Clock" /> for a date.</summary>
    Inferred,

    /// <summary>The next number of a sequence the store keeps (an integral member): unique, and growing with each insert.</summary>
    Sequence,

    /// <summary>The store's clock when the insert ran (a <c>DateTime</c> or <c>DateTimeOffset</c> member), in UTC.</summary>
    Clock,
}

/// <summary>
///     Declares a member whose value the <b>store</b> assigns on insert: the insert leaves it to the store, the
///     value is read back onto the entity, and an update never writes it. Each provider uses its own mechanism (an
///     identity or a sequence and a clock default on relational stores, a counter and the server's clock on
///     MongoDB, Cosmos DB and Cassandra); <c>Explain()</c> names it.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class StoreGeneratedAttribute : Attribute
{
    /// <summary>Declares the member store-generated, its kind inferred from its type.</summary>
    public StoreGeneratedAttribute()
    {
    }

    /// <summary>Declares the member store-generated with an explicit kind.</summary>
    /// <param name="value">What the store assigns.</param>
    public StoreGeneratedAttribute(StoreValue value) => Value = value;

    /// <summary>What the store assigns.</summary>
    public StoreValue Value { get; } = StoreValue.Inferred;

    /// <summary>
    ///     The member a model builder's <c>Generated(selector)</c> declares, from the selector's dotted path: one of the
    ///     entity's own members, never a member of a member (an embedded document's), which a store does not generate.
    ///     Read by its last segment alone, <c>x =&gt; x.Audit.Serial</c> would declare the entity's own <c>Serial</c>.
    /// </summary>
    /// <param name="path">The selector's member path (<c>Serial</c>, or <c>Audit.Serial</c>).</param>
    /// <param name="entityType">The entity, for the message.</param>
    public static string OwnMember(string path, Type entityType) =>
        path.IndexOf('.') < 0
            ? path
            : throw new InvalidOperationException(
                $"'{entityType.Name}.{path}' is a member of a member, and a store-generated member is one of the entity's own.");

    /// <summary>
    ///     What a store-generated member of <paramref name="memberType" /> receives, with <see cref="StoreValue.Inferred" />
    ///     resolved; throws when the kind cannot apply to the type, naming the member.
    /// </summary>
    /// <param name="value">The declared kind.</param>
    /// <param name="memberType">The member's type.</param>
    /// <param name="member">The member, for the message.</param>
    public static StoreValue Resolve(StoreValue value, Type memberType, string member)
    {
        var type = Nullable.GetUnderlyingType(memberType) ?? memberType;
        var integral = type == typeof(int) || type == typeof(long) || type == typeof(short);
        var date = type == typeof(DateTime) || type == typeof(DateTimeOffset);
        var resolved = value switch
        {
            StoreValue.Inferred when integral => StoreValue.Sequence,
            StoreValue.Inferred when date => StoreValue.Clock,
            _ => value,
        };

        return resolved switch
        {
            StoreValue.Sequence when integral => resolved,
            StoreValue.Clock when date => resolved,
            _ => throw new InvalidOperationException(
                $"'{member}' is declared store-generated, and a store can only generate a sequence for an integral " +
                "member (int, long, short) or its clock for a date (DateTime, DateTimeOffset); " +
                $"'{type.Name}' is neither."),
        };
    }
}

/// <summary>
///     The labels an enum declared with <see cref="EnumTypeAttribute" /> is stored as, both ways, and the member a label
///     it does not declare reads as (<see cref="UnknownLabelAttribute" />), when it has one.
/// </summary>
public static class EnumLabels
{
    private static readonly ConcurrentDictionary<Type, Description> Cache = new();
    private static readonly ConcurrentDictionary<Type, Enum?> UnknownMembers = new();

    /// <summary>
    ///     Each member name and its label (its <c>[StoredAs]</c> name, or its own), in declaration order. The member
    ///     marked <see cref="UnknownLabelAttribute" /> is not among them: it has no label.
    /// </summary>
    /// <param name="enumType">The enum.</param>
    public static IReadOnlyDictionary<string, string> Of(Type enumType) => Describe(enumType).ByMember;

    /// <summary>
    ///     The member marked <see cref="UnknownLabelAttribute" />, or <c>null</c> when the enum has none. Any enum may be
    ///     asked, one stored as its number included: an enum with no mark is not held to the rules of an enum stored as its
    ///     labels (two members may share a value, as <c>None = 0, Default = 0</c> do), and is answered <c>null</c>.
    /// </summary>
    /// <param name="enumType">The enum.</param>
    public static Enum? Unknown(Type enumType) =>
        UnknownMembers.GetOrAdd(enumType, static type =>
        {
            if (!type.IsEnum)
            {
                throw new ArgumentException($"'{type.Name}' is not an enum.", nameof(enumType));
            }

            var marked = type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(field => field.IsDefined(typeof(UnknownLabelAttribute)))
                .ToList();
            // A marked enum is one stored as its labels, and its description checks the mark (one member, with no label).
            return marked.Count == 0 ? null : Describe(type).Unknown;
        });

    /// <summary>Whether <paramref name="value" /> is the member marked <see cref="UnknownLabelAttribute" />; any enum may be asked.</summary>
    /// <param name="value">An enum value.</param>
    public static bool IsUnknown(Enum value) => Unknown(value.GetType()) is { } unknown && unknown.Equals(value);

    /// <summary>
    ///     The label <paramref name="value" /> is stored as; throws for a value that is not a member and for the member
    ///     marked <see cref="UnknownLabelAttribute" />, which has no label to be written or compared with.
    /// </summary>
    /// <param name="value">An enum value.</param>
    public static string Label(Enum value)
    {
        var type = value.GetType();
        var name = Enum.GetName(type, value)
                   ?? throw new InvalidOperationException(
                       $"{value} is not a member of '{type.Name}', so it has no label to be stored as.");
        return Describe(type).ByMember.TryGetValue(name, out var label)
            ? label
            : throw new InvalidOperationException(
                $"'{type.Name}.{name}' stands for a label this version of '{type.Name}' does not declare, so it has no " +
                "label to write or to compare with.");
    }

    /// <summary>
    ///     The member of <paramref name="enumType" /> a stored label names. A label the enum does not declare reads as its
    ///     member marked <see cref="UnknownLabelAttribute" />, and throws when it has none.
    /// </summary>
    /// <param name="enumType">The enum.</param>
    /// <param name="label">The stored label.</param>
    public static object Parse(Type enumType, string label)
    {
        var description = Describe(enumType);
        if (description.ByLabel.TryGetValue(label, out var member))
        {
            return member;
        }

        return description.Unknown
               ?? throw new InvalidOperationException(
                   $"'{label}' is not a label of '{enumType.Name}'. A label a newer version added reads as the member marked " +
                   "[UnknownLabel], when the enum has one.");
    }

    private static Description Describe(Type enumType) =>
        Cache.GetOrAdd(enumType, type =>
        {
            if (!type.IsEnum)
            {
                throw new ArgumentException($"'{type.Name}' is not an enum.", nameof(enumType));
            }

            var byMember = new Dictionary<string, string>(StringComparer.Ordinal);
            var byLabel = new Dictionary<string, object>(StringComparer.Ordinal);
            var byValue = new Dictionary<object, string>();
            FieldInfo? unknown = null;
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                // Two members of one value are one value to C#: which name Enum.GetName gives it is not specified, so the
                // label it is stored as would not be either, and a row written as one could be filtered as the other.
                var value = field.GetRawConstantValue()!;
                if (!byValue.TryAdd(value, field.Name))
                {
                    throw new InvalidOperationException(
                        $"The members '{type.Name}.{byValue[value]}' and '{type.Name}.{field.Name}' share the value {value}, so which label " +
                        "that value is stored as is not defined; each member of an enum stored as its labels needs a value of its own.");
                }

                var storedAs = field.GetCustomAttribute<StoredAsAttribute>();
                if (field.IsDefined(typeof(UnknownLabelAttribute)))
                {
                    if (unknown is not null)
                    {
                        throw new InvalidOperationException(
                            $"'{type.Name}.{unknown.Name}' and '{type.Name}.{field.Name}' are both marked [UnknownLabel]; a label " +
                            "the enum does not declare reads as one member.");
                    }

                    if (storedAs is not null)
                    {
                        throw new InvalidOperationException(
                            $"'{type.Name}.{field.Name}' is marked [UnknownLabel] and [StoredAs(\"{storedAs.Name}\")]: the member " +
                            "unknown labels read as has no label of its own.");
                    }

                    unknown = field;
                    continue;
                }

                var label = storedAs?.Name ?? field.Name;
                if (string.IsNullOrWhiteSpace(label))
                {
                    throw new InvalidOperationException($"The member '{type.Name}.{field.Name}' has an empty stored label.");
                }

                if (byLabel.ContainsKey(label))
                {
                    throw new InvalidOperationException(
                        $"Two members of '{type.Name}' are stored as '{label}'; each label names one member.");
                }

                byMember[field.Name] = label;
                byLabel[label] = field.GetValue(null)!;
            }

            return new Description(byMember, byLabel, (Enum?)unknown?.GetValue(null));
        });

    private sealed record Description(
        IReadOnlyDictionary<string, string> ByMember,
        IReadOnlyDictionary<string, object> ByLabel,
        Enum? Unknown);
}

/// <summary>
///     The JSON document types a member can hold — <c>JsonDocument</c>, <c>JsonElement</c>, <c>JsonNode</c> and its
///     subtypes — whatever JSON they hold: an object, an array or a scalar. Every provider stores them in its own
///     JSON form (<c>jsonb</c>, <c>JSON</c>, text checked by <c>ISJSON</c>, an embedded BSON value, an embedded
///     JSON value, JSON text) and gives them back equal.
/// </summary>
public static class JsonMembers
{
    /// <summary>Whether a member of <paramref name="type" /> holds a JSON document (nullable <c>JsonElement</c> included).</summary>
    /// <param name="type">The member's type.</param>
    public static bool Is(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying == typeof(JsonDocument) || underlying == typeof(JsonElement) || typeof(JsonNode).IsAssignableFrom(underlying);
    }

    /// <summary>Whether <paramref name="value" /> is a JSON document a member of one of those types holds.</summary>
    /// <param name="value">The value.</param>
    public static bool IsValue(object? value) => value is JsonDocument or JsonElement or JsonNode;

    /// <summary>The JSON text of a JSON member's value (<c>null</c> stays <c>null</c>).</summary>
    /// <param name="value">A <c>JsonDocument</c>, <c>JsonElement</c> or <c>JsonNode</c>.</param>
    public static string? Text(object? value) => value switch
    {
        null => null,
        JsonDocument document => document.RootElement.GetRawText(),
        JsonElement element => element.GetRawText(),
        JsonNode node => node.ToJsonString(),
        _ => throw new ArgumentException($"'{value.GetType().Name}' is not a JSON member's value.", nameof(value)),
    };

    /// <summary>Parses JSON text read from the store into the member's type.</summary>
    /// <param name="json">The JSON text.</param>
    /// <param name="type">The member's type.</param>
    public static object? Parse(string json, Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(JsonDocument))
        {
            return JsonDocument.Parse(json);
        }

        if (underlying == typeof(JsonElement))
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }

        var node = JsonNode.Parse(json);
        return node is null || underlying.IsInstanceOfType(node)
            ? node
            : throw new InvalidOperationException(
                $"The stored JSON is a {node.GetType().Name}, which a '{underlying.Name}' member cannot hold.");
    }
}
