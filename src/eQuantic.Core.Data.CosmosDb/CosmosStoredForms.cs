using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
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

    /// <summary>An enum as a text.</summary>
    Label,

    /// <summary>A day or a time of day, whose text sorts as it does.</summary>
    Sortable,

    /// <summary>Anything else, or a value a converter writes its own way: equal to another alone.</summary>
    Other,

    /// <summary>What a converter given to the member alone writes, which no value of its type tells: equal to another such member alone.</summary>
    OfTheMember,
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

    private readonly CosmosSerializer _serializer;
    private readonly ConcurrentDictionary<Type, CosmosStoredForm> _types = new();
    private readonly ConcurrentDictionary<MemberInfo, CosmosStoredForm> _members = new();
    private readonly ConcurrentDictionary<MemberInfo, string?> _converters = new();
    private readonly ConcurrentDictionary<Type, char> _opening = new();

    // Each library reads its own attributes alone: which of the two a serializer is made of shows in what it writes.
    private readonly Lazy<bool> _readsNewtonsoft;
    private readonly Lazy<bool> _readsSystemText;
    private readonly Lazy<bool> _writesFields;

    private CosmosStoredForms(CosmosSerializer serializer)
    {
        _serializer = serializer;
        _readsNewtonsoft = new Lazy<bool>(() => Writes(new OfNewtonsoft(), nameof(DayOfWeek.Friday), unasked: true));
        _readsSystemText = new Lazy<bool>(() => Writes(new OfSystemText(), nameof(DayOfWeek.Friday), unasked: true));
        _writesFields = new Lazy<bool>(() => Writes(new OfFields(), "\"kept\"", unasked: false));
    }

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
    public static CosmosStoredForms Of(CosmosClient client) => BySerializer.GetValue(client.ClientOptions.Serializer, static each => new CosmosStoredForms(each));

    /// <summary>What a document holds for a member.</summary>
    /// <exception cref="NotSupportedException">It is a field, and the serializer writes none.</exception>
    public CosmosStoredForm Of(MemberInfo member) => _members.GetOrAdd(member, asked =>
        asked is FieldInfo && !_writesFields.Value && !(_readsSystemText.Value && asked.IsDefined(typeof(JsonIncludeAttribute)))
            ? throw new NotSupportedException($"'{asked.Name}' is a field, and the client's serializer writes no field to a document. Make it a property.")
        : _serializer is CosmosEntitySerializer && asked is PropertyInfo property && DateStorageRules.For(property) is not null && DateStorageRules.IsDate(property.PropertyType) ? CosmosStoredForm.UtcDate
        : ConverterOf(asked) is not null ? CosmosStoredForm.OfTheMember
        : Of(TypeOf(asked)));

    /// <summary>Whether a document holds a member as an array, which has a length: the bytes of an array are a text, and a list a converter writes is what it writes.</summary>
    public bool IsList(MemberInfo member) => Of(member) != CosmosStoredForm.OfTheMember && IsList(TypeOf(member));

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
    public static Type TypeOf(MemberInfo member) =>
        (member is FieldInfo field ? field.FieldType : ((PropertyInfo)member).PropertyType) is var type && Nullable.GetUnderlyingType(type) is { } underlying ? underlying : type;

    /// <summary>The converter a member alone is given, with what it is given; <c>null</c> for a member written as its type is.</summary>
    public string? ConverterOf(MemberInfo member) => _converters.GetOrAdd(member, asked =>
        asked.GetCustomAttributesData().FirstOrDefault(attribute => typeof(JsonConverterAttribute).IsAssignableFrom(attribute.AttributeType) ? _readsSystemText.Value
            : typeof(Newtonsoft.Json.JsonConverterAttribute).IsAssignableFrom(attribute.AttributeType) && _readsNewtonsoft.Value) is { } converter ? converter.ToString()
        : ValueInterpreter.IsNumber(TypeOf(asked))
          && (asked.GetCustomAttribute<JsonNumberHandlingAttribute>() ?? asked.ReflectedType?.GetCustomAttribute<JsonNumberHandlingAttribute>(inherit: false))
              ?.Handling.HasFlag(JsonNumberHandling.WriteAsString) == true && _readsSystemText.Value ? nameof(JsonNumberHandling.WriteAsString)
        : null);

    /// <summary>The clock a document holds for a date of the application's, which a serializer that keeps every date in UTC moves.</summary>
    public DateTime Clock(DateTime date)
    {
        // The form of a date is found with one in UTC, which is therefore written as it is.
        if (date.Kind == DateTimeKind.Utc || date == DateTime.MinValue || date == DateTime.MaxValue)
        {
            return OwnDates.Clock(date);
        }

        var fraction = date.Ticks % TimeSpan.TicksPerSecond;
        using var written = JsonDocument.Parse(Json(date.AddTicks(-fraction)));
        return written.RootElement.ValueKind == JsonValueKind.String && written.RootElement.GetString() is { Length: >= 19 } text
               && DateTime.TryParseExact(text.AsSpan(0, 19), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var clock)
            ? clock.AddTicks(fraction)
            : OwnDates.Clock(date);
    }

    /// <summary>A value as the serializer writes it, which a comparison with a member names.</summary>
    public string Json(object value) => (string)Written.MakeGenericMethod(value.GetType()).Invoke(this, BindingFlags.DoNotWrapExceptions, null, [value], null)!;

    private string Write<T>(T value)
    {
        using var stream = _serializer.ToStream(value);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim('\uFEFF', ' ', '\r', '\n');
    }

    private CosmosStoredForm Of(Type type) => _types.GetOrAdd(type, asked =>
    {
        if (asked.IsEnum)
        {
            // The labels' own converter refuses the member that stands for an unknown one, so it is not asked for a sample.
            return _serializer is CosmosEntitySerializer own && own.IsLabelEnum(asked) ? CosmosStoredForm.Label
                : Enum.GetValues(asked) is { Length: > 0 } members && Json(members.GetValue(0)!) is ['"', ..] ? CosmosStoredForm.Label
                : CosmosStoredForm.Value;
        }

        return asked == typeof(string) ? Written("a", "\"a\"", CosmosStoredForm.Value)
            : asked == typeof(bool) ? Written(true, "true", CosmosStoredForm.Value)
            : asked == typeof(DateTime) ? Written(new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddMilliseconds(500), "\"2001-02-03T04:05:06.5Z\"", CosmosStoredForm.Date)
            : asked == typeof(DateTimeOffset) ? Written(new DateTimeOffset(2001, 2, 3, 4, 5, 6, 500, TimeSpan.Zero), "\"2001-02-03T04:05:06.5\\u002B00:00\"", CosmosStoredForm.Date)
            : asked == typeof(DateOnly) ? Written(new DateOnly(2001, 2, 3), "\"2001-02-03\"", CosmosStoredForm.Sortable)
            : asked == typeof(TimeOnly) ? Written(new TimeOnly(4, 5, 6), "\"04:05:06\"", CosmosStoredForm.Sortable)
            : ValueInterpreter.IsNumber(asked) ? Written(Convert.ChangeType(3, asked, CultureInfo.InvariantCulture), "3", CosmosStoredForm.Value)
            : CosmosStoredForm.Other;

        // Compared as the JSON they are: two serializers escape the same text differently.
        CosmosStoredForm Written(object sample, string expected, CosmosStoredForm form)
        {
            using var actual = JsonDocument.Parse(Json(sample));
            using var plain = JsonDocument.Parse(expected);
            return actual.RootElement.ValueKind == plain.RootElement.ValueKind && (plain.RootElement.ValueKind switch
            {
                JsonValueKind.String => actual.RootElement.GetString() == plain.RootElement.GetString(),
                JsonValueKind.Number => actual.RootElement.GetDouble() == plain.RootElement.GetDouble(),
                _ => true,
            }) ? form : CosmosStoredForm.Other;
        }
    });
}
