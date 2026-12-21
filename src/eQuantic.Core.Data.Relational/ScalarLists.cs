using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using eQuantic.Core.Data.Modeling;

namespace eQuantic.Core.Data.Relational;

/// <summary>
///     Members that hold a list of scalars (<c>List&lt;string&gt;</c>, <c>Guid[]</c>): what their elements are, how a
///     sequence becomes the member's own type, and the JSON array a dialect without array columns stores them as
///     (<see cref="SqlDialect.StoresListsAsJson" />).
///     <para>
///         Each value has one JSON form, whoever writes it, so that a membership test can compare the element it looks for
///         with the ones stored: a number with a fraction that has to stay exact (<c>decimal</c>) is text, because MySQL
///         holds such a JSON number as a double, and so are identifiers, time spans, bytes (base64) and dates (UTC, ISO
///         8601 to the tick).
///     </para>
/// </summary>
internal static class ScalarLists
{
    private const string DateFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    // Every digit a decimal can have after the point, none of them written unless it counts: 1.50 and 1.5 are one value.
    private const string DecimalFormat = "0.############################";

    private static readonly JsonWriterOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly ConcurrentDictionary<Type, Type?> Elements = new();

    /// <summary>Whether a member of <paramref name="type" /> is one scalar column.</summary>
    public static bool IsScalar(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsPrimitive || type.IsEnum
               || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid)
               || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan)
               || type == typeof(byte[]);
    }

    /// <summary>The scalar a list member holds (nullable when its elements may be null), or <c>null</c> for any other type.</summary>
    public static Type? ElementOf(Type type) => Elements.GetOrAdd(type, static candidate =>
    {
        if (candidate == typeof(string) || candidate == typeof(byte[]) || (!candidate.IsGenericType && !candidate.IsArray))
        {
            return null;
        }

        var element = candidate.IsArray
            ? candidate.GetElementType()
            : candidate.GetInterfaces().Append(candidate)
                .FirstOrDefault(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                ?.GetGenericArguments()[0];
        return element is not null && IsScalar(element) ? element : null;
    });

    /// <summary>The elements as the member's own type: an array, a <c>List&lt;T&gt;</c>, or a set.</summary>
    /// <param name="items">The elements, already of the element type.</param>
    /// <param name="target">The member's type.</param>
    /// <param name="element">The element type.</param>
    public static object Shape(IReadOnlyList<object?> items, Type target, Type element)
    {
        if (target.IsArray)
        {
            var array = Array.CreateInstance(element, items.Count);
            for (var index = 0; index < items.Count; index++)
            {
                array.SetValue(items[index], index);
            }

            return array;
        }

        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!;
        foreach (var item in items)
        {
            list.Add(item ?? RelationalMaterializer.NullFor(element));
        }

        if (target.IsInstanceOfType(list))
        {
            return list;
        }

        var set = typeof(HashSet<>).MakeGenericType(element);
        return Activator.CreateInstance(target.IsAssignableFrom(set) ? set : target, list)!;
    }

    /// <summary>The list a JSON array holds, as the member's own type; <c>null</c> for the JSON <c>null</c>.</summary>
    /// <param name="json">The JSON text.</param>
    /// <param name="target">The member's type.</param>
    /// <param name="element">The element type.</param>
    public static object? Read(string json, Type target, Type element)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.Array => Shape(document.RootElement.EnumerateArray().Select(item => ReadItem(item, element)).ToList(), target, element),
            var kind => throw new InvalidOperationException(
                $"The column of a list member holds a JSON {kind.ToString().ToLowerInvariant()}, and a list is stored as a JSON array."),
        };
    }

    /// <summary>The JSON array holding <paramref name="items" />.</summary>
    /// <param name="items">The elements.</param>
    /// <param name="dialect">The dialect, which knows the enums stored as their labels.</param>
    public static string Write(IEnumerable items, SqlDialect dialect) => Json(writer =>
    {
        writer.WriteStartArray();
        foreach (var item in items)
        {
            WriteItem(writer, item, dialect);
        }

        writer.WriteEndArray();
    });

    /// <summary>One element's JSON, as <see cref="Write" /> puts it in the array.</summary>
    /// <param name="value">The element, of any type that converts to <paramref name="element" />.</param>
    /// <param name="element">The element type.</param>
    /// <param name="dialect">The dialect.</param>
    public static string Item(object value, Type element, SqlDialect dialect) =>
        Json(writer => WriteItem(writer, RelationalMaterializer.ChangeValue(value, element), dialect));

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, Plain))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static void WriteItem(Utf8JsonWriter writer, object? value, SqlDialect dialect)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case Enum member when dialect.NativeEnumOf(member.GetType()) is not null:
                writer.WriteStringValue(EnumLabels.Label(member));
                break;
            case Enum member:
                WriteItem(writer, Convert.ChangeType(member, Enum.GetUnderlyingType(member.GetType()), CultureInfo.InvariantCulture), dialect);
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case char character:
                writer.WriteStringValue(character.ToString());
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case byte or sbyte or short or ushort or int or uint or long:
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                break;
            case ulong number:
                writer.WriteNumberValue(number);
                break;
            // A negative zero equals zero, so it is written as one.
            case float number:
                writer.WriteNumberValue(number == 0 ? 0 : number);
                break;
            case double number:
                writer.WriteNumberValue(number == 0 ? 0 : number);
                break;
            case decimal number:
                writer.WriteStringValue((number == 0 ? 0 : number).ToString(DecimalFormat, CultureInfo.InvariantCulture));
                break;
            case Guid id:
                writer.WriteStringValue(id);
                break;
            case DateTime or DateTimeOffset:
                writer.WriteStringValue(DateStorageRules.ToUtc(value, -1)!.Value.ToString(DateFormat, CultureInfo.InvariantCulture));
                break;
            case TimeSpan span:
                writer.WriteStringValue(span.ToString("c", CultureInfo.InvariantCulture));
                break;
            case byte[] bytes:
                writer.WriteBase64StringValue(bytes);
                break;
            default:
                throw new NotSupportedException($"A list of '{value.GetType().Name}' has no JSON form to be stored as.");
        }
    }

    private static object? ReadItem(JsonElement item, Type element)
    {
        var type = Nullable.GetUnderlyingType(element) ?? element;
        return item.ValueKind switch
        {
            JsonValueKind.Null => RelationalMaterializer.NullFor(element),
            JsonValueKind.True or JsonValueKind.False => RelationalMaterializer.ChangeValue(item.GetBoolean(), type),
            JsonValueKind.Number => ReadNumber(item, type),
            JsonValueKind.String => ReadText(item, type),
            var kind => throw new InvalidOperationException(
                $"A list of '{type.Name}' holds a JSON {kind.ToString().ToLowerInvariant()}, which is not one of its elements."),
        };
    }

    private static object? ReadNumber(JsonElement item, Type type)
    {
        if (type == typeof(float))
        {
            return item.GetSingle();
        }

        if (type == typeof(double))
        {
            return item.GetDouble();
        }

        // Each boxed as what it is: one conditional over the three would make every number a decimal.
        object number = item.TryGetInt64(out var whole) ? (object)whole
            : item.TryGetUInt64(out var large) ? (object)large
            : item.GetDecimal();
        return type.IsEnum ? Enum.ToObject(type, number) : Convert.ChangeType(number, type, CultureInfo.InvariantCulture);
    }

    private static object? ReadText(JsonElement item, Type type)
    {
        if (type == typeof(byte[]))
        {
            return item.GetBytesFromBase64();
        }

        var text = item.GetString()!;
        return type switch
        {
            _ when type == typeof(string) => text,
            _ when type == typeof(Guid) => Guid.Parse(text),
            _ when type == typeof(TimeSpan) => TimeSpan.Parse(text, CultureInfo.InvariantCulture),
            _ when DateStorageRules.IsDate(type) => DateStorageRules.FromStored(
                DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal), type),
            _ when type.IsEnum => EnumLabels.Parse(type, text),
            _ => Convert.ChangeType(text, type, CultureInfo.InvariantCulture),
        };
    }
}
