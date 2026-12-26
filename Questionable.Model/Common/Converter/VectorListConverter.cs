using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Questionable.Model.Common.Converter;

public sealed class VectorListConverter : JsonConverter<List<Vector3>>
{
    public override List<Vector3> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException();

        List<Vector3> result = new();
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.EndArray:
                    return result;

                case JsonTokenType.StartObject:
                    Vector3 vec = new();
                    while (reader.Read())
                    {
                        if (reader.TokenType == JsonTokenType.EndObject)
                            break;

                        if (reader.TokenType != JsonTokenType.PropertyName)
                            throw new JsonException();

                        string? propertyName = reader.GetString();
                        if (propertyName == null || !reader.Read())
                            throw new JsonException();

                        switch (propertyName)
                        {
                            case nameof(Vector3.X):
                                vec.X = reader.GetSingle();
                                break;

                            case nameof(Vector3.Y):
                                vec.Y = reader.GetSingle();
                                break;

                            case nameof(Vector3.Z):
                                vec.Z = reader.GetSingle();
                                break;

                            default:
                                throw new JsonException();
                        }
                    }

                    result.Add(vec);
                    break;

                default:
                    throw new JsonException();
            }
        }

        throw new JsonException();
    }

    public override void Write(Utf8JsonWriter writer, List<Vector3> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (Vector3 vec in value)
        {
            writer.WriteStartObject();
            writer.WriteNumber(nameof(Vector3.X), vec.X);
            writer.WriteNumber(nameof(Vector3.Y), vec.Y);
            writer.WriteNumber(nameof(Vector3.Z), vec.Z);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}
