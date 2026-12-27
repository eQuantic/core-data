using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Query;
using Microsoft.Azure.Cosmos;

namespace eQuantic.Core.Data.CosmosDb;

/// <summary>What a document holds for a member.</summary>
internal enum CosmosStoredForm
{
    /// <summary>The number, the text or the flag the member reads as, which Cosmos DB computes with as C# would.</summary>
    Value,

    /// <summary>A date in ISO 8601, at the kind or the offset it was written with.</summary>
    Date,

    /// <summary>A date in ISO 8601 and always in UTC (<see cref="DateStorageAttribute" />).</summary>
    UtcDate,

    /// <summary>An enum as a text, or as another number than its own.</summary>
    Label,

    /// <summary>A text or a number a converter writes, which sorts as the member does: a day, or the seconds since 1970.</summary>
    Sortable,

    /// <summary>Anything else, or a value a converter writes its own way: equal to another alone.</summary>
    Other,
}

/// <summary>
///     How a client's serializer writes each member: what a filter that computes has to know, since it computes with what the
///     document holds. The serializer itself is asked, with a value of the member's type, so a converter of the application's
///     counts whoever registered it.
/// </summary>
internal sealed class CosmosStoredForms
{
    private static readonly ConditionalWeakTable<CosmosSerializer, CosmosStoredForms> BySerializer = [];

    private static readonly MethodInfo Written = typeof(CosmosStoredForms).GetMethod(nameof(Write), BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo Held = typeof(CosmosStoredForms).GetMethod(nameof(Read), BindingFlags.NonPublic | BindingFlags.Instance)!;

    private readonly CosmosSerializer _serializer;
    private readonly ConcurrentDictionary<Type, CosmosStoredForm> _types = new();
    private readonly ConcurrentDictionary<MemberInfo, CosmosStoredForm> _members = new();
    private readonly ConcurrentDictionary<MemberInfo, Own?> _own = new();
    private readonly ConcurrentDictionary<MemberInfo, bool> _apart = new();
    private readonly ConcurrentDictionary<MemberInfo, string?> _nulls = new();
    private readonly ConcurrentDictionary<Type, char> _opening = new();

    // Each library reads its own attributes alone: which of the two a serializer is made of shows in what it writes.
    private readonly Lazy<bool> _readsNewtonsoft;
    private readonly Lazy<bool> _readsSystemText;
    private readonly Lazy<bool> _writesFields;

    private CosmosStoredForms(CosmosSerializer serializer)
    {
        _serializer = serializer;
        // Newtonsoft writes any object: a serializer that refuses ours is made of System.Text.Json, over the application's types alone.
        _readsNewtonsoft = new Lazy<bool>(() => serializer is not CosmosEntitySerializer && Writes(new OfNewtonsoft(), nameof(DayOfWeek.Friday), unasked: false));
        _readsSystemText = new Lazy<bool>(() => serializer is CosmosEntitySerializer || Writes(new OfSystemText(), nameof(DayOfWeek.Friday), unasked: true));
        _writesFields = new Lazy<bool>(() => Writes(new OfFields(), "\"kept\"", unasked: false));
    }

    /// <summary>The converter a member alone is given.</summary>
    /// <param name="Name">What tells it from another: the attribute, with what it is given.</param>
    /// <param name="Converter">The converter, of the library the serializer is made of.</param>
    private sealed record Own(string Name, object Converter);

    private sealed class OfNewtonsoft
    {
        [Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
        public DayOfWeek Asked { get; set; } = DayOfWeek.Friday;
    }

    private sealed class OfSystemText
    {
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public DayOfWeek Asked { get; set; } = DayOfWeek.Friday;
    }

    private sealed class OfFields
    {
        public string Asked = "kept";
    }

    /// <summary>Whether what the serializer writes of an object of ours holds a text, or a guess where it writes the application's types alone.</summary>
    private bool Writes<T>(T asked, string text, bool unasked)
    {
        try
        {
            return Write(asked).Contains(text, StringComparison.Ordinal);
        }
        catch (Exception failure) when (failure is NotSupportedException or InvalidOperationException or JsonException or Newtonsoft.Json.JsonException)
        {
            return unasked;
        }
    }

    /// <summary>The forms of a client's documents. A client that was given no serializer answers with the SDK's own.</summary>
    public static CosmosStoredForms Of(CosmosClient client) => Of(client.ClientOptions.Serializer);

    /// <summary>The forms of the documents a serializer writes.</summary>
    public static CosmosStoredForms Of(CosmosSerializer serializer) => BySerializer.GetValue(serializer, static each => new CosmosStoredForms(each));

    /// <summary>What a document holds for a member.</summary>
    /// <exception cref="NotSupportedException">It is a field, and the serializer writes none.</exception>
    public CosmosStoredForm Of(MemberInfo member) => _members.GetOrAdd(member, asked =>
        asked is FieldInfo && !_writesFields.Value && !(_readsSystemText.Value && asked.IsDefined(typeof(JsonIncludeAttribute)))
            ? throw new NotSupportedException($"'{asked.Name}' is a field, and the client's serializer writes no field to a document. Make it a property.")
        : OwnOf(asked) is not { } own ? Of(TypeOf(asked))
        : own.Name == nameof(DateStorageAttribute) ? CosmosStoredForm.UtcDate
        : FormOf(TypeOf(asked), value => Json(asked, value)));

    /// <summary>Whether a document holds a member as an array, which has a length: the bytes of an array are a text, and a list a converter writes is what it writes.</summary>
    public bool IsList(MemberInfo member) => OwnOf(member) is null && IsList(TypeOf(member));

    /// <summary>Whether a document holds what is of a type, and has no converter of its own, as an array.</summary>
    public bool IsList(Type type) => IsWalked(type) && Opening(type) == '[';

    /// <summary>Whether a document holds what can be walked otherwise than as an object with the members its type has.</summary>
    public bool HasNoMembers(Type type) => IsWalked(type) && Opening(type) != '{';

    private static bool IsWalked(Type type) => type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type);

    /// <summary>What opens the text of a type that can be walked: an empty one is written to see.</summary>
    private char Opening(Type type) => _opening.GetOrAdd(type, asked =>
    {
        try
        {
            if (Empty(asked) is { } empty && Written.MakeGenericMethod(asked).Invoke(this, BindingFlags.DoNotWrapExceptions, null, [empty], null) is string and [var first, ..])
            {
                return first;
            }
        }
        catch (Exception failure) when (failure is NotSupportedException or InvalidOperationException or JsonException or Newtonsoft.Json.JsonException or TargetInvocationException)
        {
            // A serializer of the application's types alone is not asked with a sample of ours, and a list may refuse to be empty.
        }

        // Pairs are an object, and of .NET's own lists it is known; of the application's, nothing says.
        return Walked(asked) is { IsGenericType: true } pair && pair.GetGenericTypeDefinition() == typeof(KeyValuePair<,>) ? '{'
            : asked.IsArray || ValueInterpreter.IsCollection(asked) ? '['
            : ' ';
    });

    /// <summary>An empty one of a type that can be walked; <c>null</c> where nothing says how to make it.</summary>
    private static object? Empty(Type type)
    {
        var none = Walked(type) is { } element ? Array.CreateInstance(element, 0) : null;
        object?[] made =
        [
            none,
            .. none is null ? [] : new[] { typeof(HashSet<>), typeof(ImmutableList<>), typeof(ImmutableHashSet<>) }.Select(list => Shared(list.MakeGenericType(Walked(type)!)) ?? Activator.CreateInstance(list.MakeGenericType(Walked(type)!))),
            Shared(type),
        ];
        return made.FirstOrDefault(type.IsInstanceOfType)
               ?? (type.IsAbstract ? null
                   : type.GetConstructors().Select(constructor => (constructor, parameters: constructor.GetParameters())).OrderBy(each => each.parameters.Length)
                       .Where(each => each.parameters.All(parameter => parameter.HasDefaultValue) || (each.parameters is [var only] && only.ParameterType.IsInstanceOfType(none)))
                       .Select(each => each.constructor.Invoke([.. each.parameters.Select(parameter => parameter.HasDefaultValue ? parameter.DefaultValue : none)])).FirstOrDefault());

        static object? Shared(Type type) => type.GetField(nameof(Empty), BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                                            ?? type.GetProperty(nameof(Empty), BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
    }

    /// <summary>What a type that can be walked holds.</summary>
    public static Type? Walked(Type type) =>
        type.GetInterfaces().Prepend(type).FirstOrDefault(each => each.IsGenericType && each.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];

    /// <summary>The type of a member's value, under its nullable.</summary>
    public static Type TypeOf(MemberInfo member) => Nullable.GetUnderlyingType(Declared(member)) ?? Declared(member);

    private static Type Declared(MemberInfo member) => member is FieldInfo field ? field.FieldType : ((PropertyInfo)member).PropertyType;

    /// <summary>
    ///     What tells how a member is written from how another is, where a value of its type doesn't: the converter it alone is given,
    ///     unless a document holds the value the member reads as all the same.
    /// </summary>
    public string? ConverterOf(MemberInfo member) =>
        Of(member) is CosmosStoredForm.Value or CosmosStoredForm.Date or CosmosStoredForm.UtcDate ? null : OwnOf(member)?.Name;

    /// <summary>Whether a value beside a member is not what the SDK would write of it: the SDK goes by the value's type, and writes a number, a text and a flag as they are.</summary>
    public bool IsItsOwn(MemberInfo member) =>
        OwnOf(member) is not null
        || (TypeOf(member) is var type && (type == typeof(string) || type == typeof(bool) || ValueInterpreter.IsNumber(type)) && Of(member) != CosmosStoredForm.Value);

    /// <summary>Whether the SDK, which writes a value beside a member by the value's type, answers a test of the member wrongly.</summary>
    public bool IsMistaken(MemberInfo member) =>
        NullOf(member) is not null || (Of(member) is CosmosStoredForm.Label or CosmosStoredForm.Sortable or CosmosStoredForm.Other && IsItsOwn(member));

    /// <summary>
    ///     Whether the SDK writes a date beside a member otherwise than a document holds it: it gives a local one its offset, and one
    ///     of no kind none, where a member kept in UTC has both in UTC.
    /// </summary>
    public bool IsMoved(MemberInfo member, object? value)
    {
        if (value is not (DateTime or DateTimeOffset) || Of(member) is not (CosmosStoredForm.Date or CosmosStoredForm.UtcDate) || !IsItsOwn(member))
        {
            return false;
        }

        // A fraction may be cut, and sorts as it did.
        object whole = value switch
        {
            DateTime date => date.AddTicks(-(date.Ticks % TimeSpan.TicksPerSecond)),
            DateTimeOffset moment => moment.AddTicks(-(moment.Ticks % TimeSpan.TicksPerSecond)),
            _ => value,
        };
        return TypeOf(member) != whole.GetType() || Holds(member, whole) is not { } held || JsonSerializer.Deserialize<string>(held) != Newtonsoft.Json.JsonConvert.SerializeObject(whole).Trim('"');
    }

    /// <summary>
    ///     What a converter writes of a member that is null; <c>null</c> where a document holds a null as one, and where the converter
    ///     reads what it writes of it as a value (<c>0</c>), which the member then has.
    /// </summary>
    public string? NullOf(MemberInfo member) => _nulls.GetOrAdd(member, asked =>
    {
        try
        {
            return OwnOf(asked) is not null && Json(asked, null) is var written && written != "null" && ReadsNull(asked) ? written : null;
        }
        catch (Exception failure) when (IsRefusal(failure))
        {
            // It was not made for one, and no document holds what it does not write.
            return null;
        }

        bool ReadsNull(MemberInfo written)
        {
            try
            {
                return ReadBack(written, null) is null;
            }
            catch (Exception failure) when (IsRefusal(failure))
            {
                // A converter that only writes.
                return true;
            }
        }
    });

    /// <summary>The converter a member alone is given, by whichever attribute the serializer reads.</summary>
    private Own? OwnOf(MemberInfo member) => _own.GetOrAdd(member, asked =>
    {
        if (_serializer is CosmosEntitySerializer && asked is PropertyInfo property && DateStorageRules.For(property) is { } dates && DateStorageRules.IsDate(property.PropertyType))
        {
            return new Own(nameof(DateStorageAttribute), Activator.CreateInstance(typeof(CosmosDateStorageConverter<>).MakeGenericType(property.PropertyType), dates)!);
        }

        if (_readsSystemText.Value)
        {
            if (asked.GetCustomAttribute<JsonConverterAttribute>(inherit: false) is { } given)
            {
                return new Own(Named(given), given.CreateConverter(Declared(asked)) ?? Activator.CreateInstance(given.ConverterType!)!);
            }

            if (ValueInterpreter.IsNumber(TypeOf(asked))
                && (asked.GetCustomAttribute<JsonNumberHandlingAttribute>() ?? asked.ReflectedType?.GetCustomAttribute<JsonNumberHandlingAttribute>(inherit: false))
                    ?.Handling.HasFlag(JsonNumberHandling.WriteAsString) == true)
            {
                return new Own(nameof(JsonNumberHandling.WriteAsString), new CosmosMemberValue.NumberAsText());
            }
        }

        return _readsNewtonsoft.Value && asked.GetCustomAttribute<Newtonsoft.Json.JsonConverterAttribute>(inherit: false) is { } other
            ? new Own(Named(other), Activator.CreateInstance(other.ConverterType, other.ConverterParameters)!)
            : null;

        string Named(Attribute attribute) => asked.GetCustomAttributesData().First(data => data.AttributeType == attribute.GetType()).ToString();
    });

    /// <summary>The clock a document holds for a date of the application's in a member, which a converter that keeps every date in UTC moves.</summary>
    public DateTime Clock(MemberInfo member, DateTime date)
    {
        // The form of a date is found with one in UTC, which is therefore written as it is.
        if (date.Kind == DateTimeKind.Utc || date == DateTime.MinValue || date == DateTime.MaxValue)
        {
            return OwnDates.Clock(date);
        }

        var fraction = date.Ticks % TimeSpan.TicksPerSecond;
        using var written = JsonDocument.Parse(Json(member, date.AddTicks(-fraction)));
        return written.RootElement.ValueKind == JsonValueKind.String && written.RootElement.GetString() is { Length: >= 19 } text
               && DateTime.TryParseExact(text.AsSpan(0, 19), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var clock)
            ? clock.AddTicks(fraction)
            : OwnDates.Clock(date);
    }

    /// <summary>A value as the serializer writes it, which a comparison with a member names.</summary>
    public string Json(object value) => (string)Written.MakeGenericMethod(value.GetType()).Invoke(this, BindingFlags.DoNotWrapExceptions, null, [value], null)!;

    /// <summary>A value as a document holds it for a member, which a comparison with the member names.</summary>
    public string Json(MemberInfo member, object? value) => Stored(member, value) is { } stored ? Json(stored) : "null";

    /// <summary>What a document holds for a value of a member; <c>null</c> for one the converter refuses, which no document holds.</summary>
    public string? Holds(MemberInfo member, object value)
    {
        try
        {
            return Json(member, value);
        }
        catch (Exception failure) when (IsRefusal(failure))
        {
            return null;
        }
    }

    /// <summary>Whether a member reads what is given in the form a document holds, which its converter alone knows.</summary>
    public bool Reads(MemberInfo member, object held)
    {
        try
        {
            if (OwnOf(member) is { } own)
            {
                Json(new CosmosMemberValue(own.Converter, Declared(member), held) { Reads = true, IsHeld = true });
            }

            return true;
        }
        catch (Exception failure) when (IsRefusal(failure))
        {
            return false;
        }
    }

    /// <summary>
    ///     Every text a document may hold for a value of a member: a decimal keeps the zeros it was given, so where one is written as
    ///     a text, <c>10.5</c> is <c>"10.5"</c>, <c>"10.50"</c> and each longer one.
    /// </summary>
    public IReadOnlyList<string> Writings(MemberInfo member, object? value) =>
        value is decimal number && WritesEqualApart(member) ? [.. Scaled(number).Select(each => Json(member, each)).Distinct()] : [Json(member, value)];

    /// <summary>Whether a member writes two equal values as two texts: a decimal with the zeros it has, or a moment with its offset.</summary>
    public bool WritesEqualApart(MemberInfo member) => _apart.GetOrAdd(member, asked =>
    {
        // Of a value held as it is, and of a date in ISO 8601, the renderer knows what is equal.
        return Of(asked) is CosmosStoredForm.Sortable or CosmosStoredForm.Other
               && ((TypeOf(asked) == typeof(decimal) && AreApart(1m, 1.0m))
                   || (TypeOf(asked) == typeof(DateTimeOffset)
                       && AreApart(new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero), new DateTimeOffset(2001, 2, 3, 9, 5, 6, TimeSpan.FromHours(5)))));

        bool AreApart(object one, object other) => Json(asked, one) != Json(asked, other);
    });

    /// <summary>A decimal with each number of decimal places it may have.</summary>
    private static IEnumerable<decimal> Scaled(decimal number)
    {
        // Divided by a one of 28 zeros, a decimal loses the zeros it ends in.
        var shortest = number / 1.0000000000000000000000000000m;
        return Enumerable.Range(shortest.Scale, 29 - shortest.Scale).Select(scale => (scale, each: shortest + new decimal(0, 0, 0, false, (byte)scale)))
            .TakeWhile(pair => pair.each.Scale == pair.scale).Select(pair => pair.each);
    }

    /// <summary>What to give the client's serializer for it to write a value as it writes a member: the value itself, unless the member has a converter of its own.</summary>
    public object? Stored(MemberInfo member, object? value) => OwnOf(member) is { } own ? new CosmosMemberValue(own.Converter, Declared(member), value) : value;

    /// <summary>
    ///     Where what a member reads of a value once written stands beside the value: before it where the converter drops a part of it
    ///     (<c>12:00:00.5</c> as a whole second), after it where it rounds up, and 0 where it keeps the value.
    /// </summary>
    public int Kept(MemberInfo member, object value)
    {
        try
        {
            return value is DateTime date ? KeptDate(member, date)
                : ReadBack(member, value) is IComparable held && held.GetType() == value.GetType() ? Math.Sign(held.CompareTo(value))
                : 0;
        }
        catch (Exception failure) when (IsRefusal(failure))
        {
            // A converter that only writes.
            return 0;
        }
    }

    /// <summary>
    ///     Told by what the converter writes of the dates beside it, and not by comparing the two: the one that is read may have
    ///     another kind, or none, and what a clock is beside another depends on the zone and on the day.
    /// </summary>
    private int KeptDate(MemberInfo member, DateTime given)
    {
        var text = Json(member, given);
        var (first, last) = (!IsAlike(given, -1), !IsAlike(given, 1));
        if ((first && last) || ReadBack(member, given) is not DateTime read)
        {
            // Every date is written apart.
            return 0;
        }

        // The date the text stands for, of the kind that is written as the text again: a converter may write a date in UTC and read it as one
        // of no kind. A kind that is so by chance alone, half a day from UTC, is told in the other half of the year. More than one may be
        // left, and the one meant is where a converter leaves a date: at the start of those it writes alike, at their end, or halfway.
        DateTime[] held = [.. new[] { read.Kind, DateTimeKind.Utc, DateTimeKind.Local, DateTimeKind.Unspecified }.Distinct().Where(kind => IsReadAs(kind, -182) && IsReadAs(kind, 182))
            .Select(kind => DateTime.SpecifyKind(read, kind)).Where(date => IsAlike(date))];
        return held.Length == 0 ? 0
            : Array.Exists(held, date => !IsAlike(date, -1)) ? first ? 0 : -1
            : Array.Exists(held, date => !IsAlike(date, 1)) ? last ? 0 : 1
            : Math.Sign(Alike(held.FirstOrDefault(date => Math.Abs(Alike(date, -1) - Alike(date, 1)) <= 1, held[0]), -1) - Alike(given, -1));

        bool IsReadAs(DateTimeKind kind, int days) =>
            (days < 0 ? given - DateTime.MinValue : DateTime.MaxValue - given).TotalDays <= Math.Abs(days) + 1
            || (given.AddDays(days) is var other && ReadBack(member, other) is DateTime held && Holds(member, DateTime.SpecifyKind(held, kind)) == Holds(member, other));

        bool IsAlike(DateTime date, long ticks = 0) =>
            (ticks >= 0 ? date.Ticks <= DateTime.MaxValue.Ticks - ticks : date.Ticks >= -ticks) && Holds(member, date.AddTicks(ticks)) == text;

        // How many ticks before a date, or after it, are written as it is.
        long Alike(DateTime date, int way)
        {
            var (inside, outside) = (0L, 1L);
            while (IsAlike(date, way * outside))
            {
                (inside, outside) = (outside, outside * 2);
            }

            while (outside - inside > 1)
            {
                var middle = inside + (outside - inside) / 2;
                (inside, outside) = IsAlike(date, way * middle) ? (middle, outside) : (inside, middle);
            }

            return inside;
        }
    }

    /// <summary>What a member reads of a value once written.</summary>
    private object? ReadBack(MemberInfo member, object? value)
    {
        if (OwnOf(member) is not { } own)
        {
            return value is null ? null : Held.MakeGenericMethod(value.GetType()).Invoke(this, BindingFlags.DoNotWrapExceptions, null, [Json(value)], null);
        }

        var asked = new CosmosMemberValue(own.Converter, Declared(member), value) { Reads = true };
        Json(asked);
        return asked.Read;
    }

    private T Read<T>(string json) => _serializer.FromStream<T>(new MemoryStream(Encoding.UTF8.GetBytes(json)));

    private static bool IsRefusal(Exception failure) => failure is not (OutOfMemoryException or StackOverflowException or OperationCanceledException);

    private string Write<T>(T value)
    {
        using var stream = _serializer.ToStream(value);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim('\uFEFF', ' ', '\r', '\n');
    }

    // The labels' own converter refuses the member that stands for an unknown one, so it is not asked for a sample.
    private CosmosStoredForm Of(Type type) => _types.GetOrAdd(type, asked =>
        asked.IsEnum && _serializer is CosmosEntitySerializer own && own.IsLabelEnum(asked) ? CosmosStoredForm.Label : FormOf(asked, Json));

    /// <summary>What a document holds for what is of a type, told by what is written of a few values of it.</summary>
    private static CosmosStoredForm FormOf(Type type, Func<object, string> json)
    {
        if (type.IsEnum)
        {
            return Array.TrueForAll([.. Enum.GetValues(type).Cast<object>()], member => IsWritten(member, Convert.ToDecimal(member, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)))
                ? CosmosStoredForm.Value
                : CosmosStoredForm.Label;
        }

        // A converter may change a few values alone, and the ones it does are the least of a type: an empty text or a zero, written as a null.
        return type == typeof(string) ? IsWritten(" Ab 1", "\" Ab 1\"") && IsKept("", "\"\"") ? CosmosStoredForm.Value : CosmosStoredForm.Other
            : type == typeof(bool) ? IsWritten(true, "true") && IsWritten(false, "false") ? CosmosStoredForm.Value : CosmosStoredForm.Other
            : ValueInterpreter.IsNumber(type) && IsWritten(Convert.ChangeType(3, type, CultureInfo.InvariantCulture), "3")
                                               && CosmosSamples.Numbers(type).All(number => IsKept(number, Convert.ToString(number, CultureInfo.InvariantCulture)!)) ? CosmosStoredForm.Value
            : type == typeof(DateTime) && IsWritten(new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddMilliseconds(500), "\"2001-02-03T04:05:06.5Z\"")
                                       && IsKept(DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), "\"0001-01-01T00:00:00Z\"") ? CosmosStoredForm.Date
            : type == typeof(DateTimeOffset) && IsWritten(new DateTimeOffset(2001, 2, 3, 4, 5, 6, 500, TimeSpan.Zero), "\"2001-02-03T04:05:06.5\\u002B00:00\"")
                                             && IsKept(DateTimeOffset.MinValue, "\"0001-01-01T00:00:00\\u002B00:00\"") ? CosmosStoredForm.Date
            : Sorts(CosmosSamples.Ascending(type), json) ? CosmosStoredForm.Sortable
            : CosmosStoredForm.Other;

        // One the converter refuses is in no document, and changes nothing of what the others are.
        bool IsKept(object sample, string expected) => Asked(sample, json) is null || IsWritten(sample, expected);

        // Compared as the JSON they are: two serializers escape the same text differently.
        bool IsWritten(object sample, string expected)
        {
            if (Asked(sample, json) is not { } written)
            {
                return false;
            }

            using var plain = JsonDocument.Parse(expected);
            return written.ValueKind == plain.RootElement.ValueKind && (plain.RootElement.ValueKind switch
            {
                JsonValueKind.String => written.GetString() == plain.RootElement.GetString(),
                JsonValueKind.Number => written.GetDouble() == plain.RootElement.GetDouble(),
                _ => true,
            });
        }
    }

    /// <summary>Whether values in their order are written in it: as numbers, or as texts that sort as they do. One the converter refuses is in no document.</summary>
    private static bool Sorts(IReadOnlyList<object> ascending, Func<object, string> json)
    {
        var written = ascending.Select(sample => Asked(sample, json)).OfType<JsonElement>().ToList();
        return written.Count > ascending.Count / 2 && written[0].ValueKind is JsonValueKind.Number or JsonValueKind.String && written.TrueForAll(each => each.ValueKind == written[0].ValueKind)
               && Enumerable.Range(1, written.Count - 1).All(index => Compared(written[index - 1], written[index]) <= 0)
               && Compared(written[0], written[^1]) < 0;

        static int Compared(JsonElement one, JsonElement other) => one.ValueKind == JsonValueKind.Number
            ? one.GetDouble().CompareTo(other.GetDouble())
            : string.CompareOrdinal(one.GetString(), other.GetString());
    }

    /// <summary>What is written of a sample; <c>null</c> for one the converter refuses.</summary>
    private static JsonElement? Asked(object sample, Func<object, string> json)
    {
        try
        {
            using var written = JsonDocument.Parse(json(sample));
            return written.RootElement.Clone();
        }
        catch (Exception failure) when (IsRefusal(failure))
        {
            return null;
        }
    }
}
