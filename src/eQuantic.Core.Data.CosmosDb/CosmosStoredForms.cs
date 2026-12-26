using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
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
}

/// <summary>
///     How a client's serializer writes each member: what a filter that computes has to know, since it computes with what the
///     document holds. The serializer itself is asked, with a value of the member's type, so a converter of the application's
///     counts whoever registered it.
/// </summary>
internal sealed class CosmosStoredForms
{
    private static readonly ConditionalWeakTable<CosmosSerializer, CosmosStoredForms> BySerializer = [];
    private static readonly CosmosStoredForms OfTheSdk = new(null);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly MethodInfo Written = typeof(CosmosStoredForms).GetMethod(nameof(Write), BindingFlags.NonPublic | BindingFlags.Instance)!;

    private readonly CosmosSerializer? _serializer;
    private readonly ConcurrentDictionary<Type, CosmosStoredForm> _types = new();
    private readonly ConcurrentDictionary<PropertyInfo, CosmosStoredForm> _members = new();

    private CosmosStoredForms(CosmosSerializer? serializer) => _serializer = serializer;

    /// <summary>The forms of a client's documents; the SDK's own serializer when the client was given none.</summary>
    public static CosmosStoredForms Of(CosmosClient client) =>
        client.ClientOptions.Serializer is { } serializer ? BySerializer.GetValue(serializer, static each => new CosmosStoredForms(each)) : OfTheSdk;

    /// <summary>What a document holds for a member.</summary>
    public CosmosStoredForm Of(PropertyInfo member) => _members.GetOrAdd(member, property =>
        _serializer is CosmosEntitySerializer && DateStorageRules.For(property) is not null && DateStorageRules.IsDate(property.PropertyType) ? CosmosStoredForm.UtcDate
        : property.GetCustomAttributes(inherit: true).Any(attribute => attribute.GetType().Name is "JsonConverterAttribute" or "JsonNumberHandlingAttribute") ? CosmosStoredForm.Other
        : Of(Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType));

    /// <summary>A value as the serializer writes it, which a comparison with a member names.</summary>
    public string Json(object value) => (string)Written.MakeGenericMethod(value.GetType()).Invoke(this, [value])!;

    private string Write<T>(T value)
    {
        if (_serializer is null)
        {
            return JsonSerializer.Serialize(value, Web);
        }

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
