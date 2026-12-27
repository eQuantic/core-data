using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Newtonsoft.Json.Linq;

namespace eQuantic.Core.Data.CosmosDb;

/// <summary>
///     A value as one member writes it, through the converter the member alone is given: a serializer asked with the value by
///     itself knows nothing of that converter. It is given to the client's serializer like any other object, and writes itself with
///     the settings that serializer has, whichever of the two libraries it is made of.
/// </summary>
/// <param name="converter">The member's converter, of the library the serializer is made of.</param>
/// <param name="type">The member's type.</param>
/// <param name="value">The value.</param>
[JsonConverter(typeof(OfSystemText))]
[Newtonsoft.Json.JsonConverter(typeof(OfNewtonsoft))]
internal sealed class CosmosMemberValue(object converter, Type type, object? value)
{
    private static readonly MethodInfo WrittenAs = typeof(CosmosMemberValue).GetMethod(nameof(WriteAs), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo HeldAs = typeof(CosmosMemberValue).GetMethod(nameof(ReadAs), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>Whether what is written is read again, into <see cref="Read" />.</summary>
    public bool Reads { get; init; }

    /// <summary>Whether the value is what a document holds, which the member's converter reads and does not write.</summary>
    public bool IsHeld { get; init; }

    /// <summary>What the member reads of what was written.</summary>
    public object? Read { get; private set; }

    /// <summary>Writes the value, with the settings of a serializer of System.Text.Json.</summary>
    public void Write(Utf8JsonWriter writer, JsonSerializerOptions options)
    {
        if (converter is not JsonConverter)
        {
            // An attribute of Newtonsoft's says nothing to this library.
            JsonSerializer.Serialize(writer, value, type, options);
            return;
        }

        var own = converter is JsonConverterFactory factory
            ? factory.CreateConverter(factory.CanConvert(type) ? type : Nullable.GetUnderlyingType(type) ?? type, options)!
            : (JsonConverter)converter;
        var written = new ArrayBufferWriter<byte>();
        using (var inner = new Utf8JsonWriter(written, new JsonWriterOptions { Encoder = options.Encoder }))
        {
            if (IsHeld)
            {
                JsonSerializer.Serialize(inner, value, options);
            }
            else
            {
                Call(WrittenAs, own, inner, value, options);
            }
        }

        writer.WriteRawValue(written.WrittenSpan);
        if (Reads)
        {
            Read = Call(HeldAs, own, written.WrittenMemory, type, options);
        }
    }

    private static object? Call(MethodInfo method, JsonConverter own, params object?[] arguments) =>
        method.MakeGenericMethod(own.Type!).Invoke(null, BindingFlags.DoNotWrapExceptions, null, [own, .. arguments], null);

    private static void WriteAs<T>(JsonConverter<T> own, Utf8JsonWriter writer, object? value, JsonSerializerOptions options)
    {
        // A null is written as one, unless the converter says it writes them too.
        if (value is null && (default(T) is not null || !own.HandleNull))
        {
            writer.WriteNullValue();
        }
        else
        {
            own.Write(writer, (T)value!, options);
        }
    }

    private static object? ReadAs<T>(JsonConverter<T> own, ReadOnlyMemory<byte> written, Type type, JsonSerializerOptions options)
    {
        var reader = new Utf8JsonReader(written.Span);
        reader.Read();
        return own.Read(ref reader, type, options);
    }

    private void Write(Newtonsoft.Json.JsonWriter writer, Newtonsoft.Json.JsonSerializer serializer)
    {
        // Newtonsoft asks no converter for a null, nor one that only reads.
        if (value is null || converter is not Newtonsoft.Json.JsonConverter { CanWrite: true } own)
        {
            serializer.Serialize(writer, value);
        }
        else if (!Reads)
        {
            own.WriteJson(writer, value, serializer);
        }
        else
        {
            var written = new JTokenWriter();
            if (IsHeld)
            {
                serializer.Serialize(written, value);
            }
            else
            {
                own.WriteJson(written, value, serializer);
            }

            written.Token!.WriteTo(writer);
            using var reader = written.Token.CreateReader();
            reader.Read();
            Read = own.ReadJson(reader, type, null, serializer);
        }
    }

    private sealed class OfSystemText : JsonConverter<CosmosMemberValue>
    {
        public override CosmosMemberValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, CosmosMemberValue value, JsonSerializerOptions options) => value.Write(writer, options);
    }

    private sealed class OfNewtonsoft : Newtonsoft.Json.JsonConverter<CosmosMemberValue>
    {
        public override CosmosMemberValue ReadJson(Newtonsoft.Json.JsonReader reader, Type objectType, CosmosMemberValue? existingValue, bool hasExistingValue,
            Newtonsoft.Json.JsonSerializer serializer) => throw new NotSupportedException();

        public override void WriteJson(Newtonsoft.Json.JsonWriter writer, CosmosMemberValue? value, Newtonsoft.Json.JsonSerializer serializer) => value!.Write(writer, serializer);
    }

    /// <summary>What <see cref="JsonNumberHandlingAttribute" /> asks of a number its member or its class has written as a text.</summary>
    internal sealed class NumberAsText : JsonConverter<object>
    {
        private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> InText = [];

        public override bool CanConvert(Type typeToConvert) => true;

        public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            JsonSerializer.Deserialize(ref reader, typeToConvert, Of(options));

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options) => JsonSerializer.Serialize(writer, value, value.GetType(), Of(options));

        private static JsonSerializerOptions Of(JsonSerializerOptions options) => InText.GetValue(options,
            static each => new JsonSerializerOptions(each) { NumberHandling = JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString });
    }
}
