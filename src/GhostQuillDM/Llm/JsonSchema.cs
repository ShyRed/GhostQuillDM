using System.Globalization;
using System.Text;
using System.Text.Json;

namespace GhostQuillDM.Llm;

/// <summary>
/// A JSON schema for the JSON chat (ADR-0020), limited to what local servers enforce by grammar and what we validate ourselves: types,
/// <c>required</c> (every property of an object is required), <c>enum</c> (of strings), integer <c>minimum</c>/<c>maximum</c>,
/// <c>maxItems</c>, and <c>additionalProperties: false</c> on every object. Built in code, so no schema can use a keyword a local server would
/// skip silently or our validator would not check (docs/research/local-llm-servers.md §2). Not every server takes them all: Anthropic's API refuses
/// the number bounds, so it gets the schema without them (<see cref="WithoutNumberBounds"/>). Immutable.
/// </summary>
public sealed class JsonSchema
{
    private enum Kind
    {
        Object,
        Array,
        String,
        Integer,
        Number,
        Boolean,
    }

    private readonly Kind _kind;
    private readonly IReadOnlyList<(string Name, JsonSchema Schema)> _properties;
    private readonly IReadOnlyList<string>? _enum;
    private readonly long? _minimum;
    private readonly long? _maximum;
    private readonly JsonSchema? _items;
    private readonly int? _maxItems;
    private readonly bool _mayBeMissing;

    private JsonSchema(Kind kind, string? description, IReadOnlyList<(string, JsonSchema)>? properties = null, IReadOnlyList<string>? values = null,
        long? minimum = null, long? maximum = null, JsonSchema? items = null, int? maxItems = null, bool mayBeMissing = false)
    {
        _kind = kind;
        _mayBeMissing = mayBeMissing;
        Description = description;
        _properties = properties ?? [];
        _enum = values;
        _minimum = minimum;
        _maximum = maximum;
        _items = items;
        _maxItems = maxItems;
    }

    /// <summary>Tells the model what the value means (written into the schema, which the prompt also carries).</summary>
    public string? Description { get; }

    /// <summary>An object with exactly these properties, all required, no others.</summary>
    public static JsonSchema Object(params (string Name, JsonSchema Schema)[] properties)
    {
        if (properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
        {
            throw new ArgumentException("Property names must be distinct.", nameof(properties));
        }
        return new JsonSchema(Kind.Object, null, properties);
    }

    public static JsonSchema String(string? description = null) => new(Kind.String, description);

    /// <summary>A string that is one of <paramref name="values"/>.</summary>
    public static JsonSchema Enum(string? description, params string[] values) =>
        values.Length == 0 ? throw new ArgumentException("An enum needs values.", nameof(values)) : new(Kind.String, description, values: values);

    public static JsonSchema Integer(string? description = null, long? minimum = null, long? maximum = null) =>
        new(Kind.Integer, description, minimum: minimum, maximum: maximum);

    /// <summary>A number; bounds are left out on purpose, as llama.cpp does not enforce them on numbers.</summary>
    public static JsonSchema Number(string? description = null) => new(Kind.Number, description);

    public static JsonSchema Boolean(string? description = null) => new(Kind.Boolean, description);

    public static JsonSchema Array(JsonSchema items, int? maxItems = null, string? description = null) =>
        new(Kind.Array, description, items: items, maxItems: maxItems);

    /// <summary>
    /// The same schema for a property the caller can read a reply without: the document still requires it, so a server's grammar makes the model
    /// write it, but a reply that leaves it out (possible without a grammar) is not refused for it.
    /// </summary>
    public JsonSchema MayBeMissing() => new(_kind, Description, _properties, _enum, _minimum, _maximum, _items, _maxItems, mayBeMissing: true);

    /// <summary>
    /// The same shape (types, properties, required, no extra properties) without its value bounds: no integer minimum or maximum, no enum, no
    /// <c>maxItems</c>. For checking a reply whose out-of-bounds values the caller drops one by one, while the server still gets the strict schema
    /// (<see cref="LlmGateway.ChatJsonAsync"/>). Not for sending: that is <see cref="WithoutNumberBounds"/>, which keeps the enums.
    /// </summary>
    public JsonSchema WithoutBounds() => new(_kind, Description, [.. _properties.Select(p => (p.Name, p.Schema.WithoutBounds()))],
        items: _items?.WithoutBounds(), mayBeMissing: _mayBeMissing);

    /// <summary>Whether the schema, or one inside it, has a <c>minimum</c>, a <c>maximum</c> or a <c>maxItems</c>.</summary>
    public bool HasNumberBounds => _minimum is not null || _maximum is not null || _maxItems is not null
        || _items is { HasNumberBounds: true } || _properties.Any(p => p.Schema.HasNumberBounds);

    /// <summary>
    /// The same schema without <c>minimum</c>, <c>maximum</c> and <c>maxItems</c>; everything else stays, <c>enum</c> too. What a server gets in
    /// <c>response_format</c> that refuses these three (ADR-0020, #86).
    /// </summary>
    public JsonSchema WithoutNumberBounds() => new(_kind, Description, [.. _properties.Select(p => (p.Name, p.Schema.WithoutNumberBounds()))],
        _enum, items: _items?.WithoutNumberBounds(), mayBeMissing: _mayBeMissing);

    /// <summary>The schema document, compact.</summary>
    public string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteTo(writer);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>The schema document as a <see cref="JsonElement"/>, for <c>response_format</c>.</summary>
    public JsonElement ToElement()
    {
        using var document = JsonDocument.Parse(ToJson());
        return document.RootElement.Clone();
    }

    private void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("type", _kind switch
        {
            Kind.Object => "object",
            Kind.Array => "array",
            Kind.String => "string",
            Kind.Integer => "integer",
            Kind.Number => "number",
            _ => "boolean",
        });
        if (Description is not null)
        {
            writer.WriteString("description", Description);
        }
        if (_enum is not null)
        {
            writer.WriteStartArray("enum");
            foreach (var value in _enum)
            {
                writer.WriteStringValue(value);
            }
            writer.WriteEndArray();
        }
        if (_minimum is { } minimum)
        {
            writer.WriteNumber("minimum", minimum);
        }
        if (_maximum is { } maximum)
        {
            writer.WriteNumber("maximum", maximum);
        }
        if (_items is not null)
        {
            writer.WritePropertyName("items");
            _items.WriteTo(writer);
        }
        if (_maxItems is { } maxItems)
        {
            writer.WriteNumber("maxItems", maxItems);
        }
        if (_kind == Kind.Object)
        {
            writer.WriteStartObject("properties");
            foreach (var (name, schema) in _properties)
            {
                writer.WritePropertyName(name);
                schema.WriteTo(writer);
            }
            writer.WriteEndObject();
            writer.WriteStartArray("required");
            foreach (var (name, _) in _properties)
            {
                writer.WriteStringValue(name);
            }
            writer.WriteEndArray();
            writer.WriteBoolean("additionalProperties", false);
        }
        writer.WriteEndObject();
    }

    /// <summary>
    /// What is wrong with <paramref name="value"/>, as one sentence naming where (e.g. <c>$.facts[2].importance: 42 is above the maximum
    /// 10.</c>), for the model's retry; null when it matches.
    /// </summary>
    public string? Validate(JsonElement value) => Validate(value, "$");

    private string? Validate(JsonElement value, string path) => _kind switch
    {
        Kind.Object => ValidateObject(value, path),
        Kind.Array => ValidateArray(value, path),
        Kind.String => ValidateString(value, path),
        Kind.Integer => ValidateInteger(value, path),
        Kind.Number => value.ValueKind == JsonValueKind.Number ? null : $"{path}: expected a number.",
        _ => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : $"{path}: expected true or false.",
    };

    private string? ValidateObject(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return $"{path}: expected an object.";
        }
        var names = _properties.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!names.Contains(property.Name))
            {
                return $"{path}: unexpected property \"{property.Name}\".";
            }
        }
        foreach (var (name, schema) in _properties)
        {
            if (!value.TryGetProperty(name, out var child))
            {
                if (schema._mayBeMissing)
                {
                    continue;
                }
                return $"{path}: missing property \"{name}\".";
            }
            if (schema.Validate(child, $"{path}.{name}") is { } error)
            {
                return error;
            }
        }
        return null;
    }

    private string? ValidateArray(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            return $"{path}: expected an array.";
        }
        var length = value.GetArrayLength();
        if (_maxItems is { } maxItems && length > maxItems)
        {
            return $"{path}: {length} items, at most {maxItems} allowed.";
        }
        return value.EnumerateArray()
            .Select((item, index) => _items!.Validate(item, string.Create(CultureInfo.InvariantCulture, $"{path}[{index}]")))
            .FirstOrDefault(error => error is not null);
    }

    private string? ValidateString(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return $"{path}: expected a string.";
        }
        if (_enum is not null && !_enum.Contains(value.GetString(), StringComparer.Ordinal))
        {
            return $"{path}: \"{value.GetString()}\" is not one of {string.Join(", ", _enum.Select(v => $"\"{v}\""))}.";
        }
        return null;
    }

    /// <summary>A whole number, also written with a zero fraction (<c>5.0</c>), as JSON Schema counts integers.</summary>
    private static bool TryGetInteger(JsonElement value, out long number)
    {
        number = 0;
        if (value.ValueKind != JsonValueKind.Number)
        {
            return false;
        }
        if (value.TryGetInt64(out number))
        {
            return true;
        }
        if (value.TryGetDecimal(out var exact) && exact == decimal.Truncate(exact) && exact >= long.MinValue && exact <= long.MaxValue)
        {
            number = (long)exact;
            return true;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="value"/> (which matches this schema) as JSON text with every integer written without a fraction, so <c>5.0</c>
    /// deserializes into an <c>int</c> as it validated.
    /// </summary>
    public string Normalize(JsonElement value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Normalize(value, writer);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private void Normalize(JsonElement value, Utf8JsonWriter writer)
    {
        switch (_kind)
        {
            case Kind.Integer when TryGetInteger(value, out var number):
                writer.WriteNumberValue(number);
                break;
            case Kind.Object when value.ValueKind == JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var (name, schema) in _properties)
                {
                    if (value.TryGetProperty(name, out var child))
                    {
                        writer.WritePropertyName(name);
                        schema.Normalize(child, writer);
                    }
                }
                writer.WriteEndObject();
                break;
            case Kind.Array when value.ValueKind == JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    _items!.Normalize(item, writer);
                }
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private string? ValidateInteger(JsonElement value, string path)
    {
        if (!TryGetInteger(value, out var number))
        {
            return $"{path}: expected an integer.";
        }
        if (_minimum is { } minimum && number < minimum)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{path}: {number} is below the minimum {minimum}.");
        }
        if (_maximum is { } maximum && number > maximum)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{path}: {number} is above the maximum {maximum}.");
        }
        return null;
    }
}
