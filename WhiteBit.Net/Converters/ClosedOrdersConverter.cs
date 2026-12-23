using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Text.Json;
using WhiteBit.Net.Objects.Models;
using CryptoExchange.Net.Converters.SystemTextJson;
using System.Text.Json.Serialization.Metadata;

namespace WhiteBit.Net.Converters
{
    internal class ClosedOrdersConverter : JsonConverter<Dictionary<string, WhiteBitClosedOrder[]>>
    {
        private static readonly JsonSerializerOptions _deserializeOptions = SerializerOptions.WithConverters(new WhiteBitSourceGenerationContext());

        /// <inheritdoc />
        public override Dictionary<string, WhiteBitClosedOrder[]>? Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartArray:
                    _ = JsonSerializer.Deserialize<object[]>(ref reader, (JsonTypeInfo<object[]>)options.GetTypeInfo(typeof(object[])));
                    return default;
                case JsonTokenType.StartObject:
                    return JsonSerializer.Deserialize<Dictionary<string, WhiteBitClosedOrder[]>>(ref reader, (JsonTypeInfo<Dictionary<string, WhiteBitClosedOrder[]>>)_deserializeOptions.GetTypeInfo(typeof(Dictionary<string, WhiteBitClosedOrder[]>)));
            }
            ;

            return default;
        }

        /// <inheritdoc />
        public override void Write(Utf8JsonWriter writer, Dictionary<string, WhiteBitClosedOrder[]> value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, value, _deserializeOptions.GetTypeInfo(typeof(Dictionary<string, WhiteBitClosedOrder[]>)));
    }
}
