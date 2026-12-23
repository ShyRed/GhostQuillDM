using System.Text.Json;
using GhostQuillDM.Llm;

namespace GhostQuillDM.Tests;

/// <summary>
/// The JSON chat's own schema check (#16, ADR-0020): the subset local servers enforce (type, required, enum, integer bounds, maxItems,
/// additionalProperties false), with a message the model's retry can act on.
/// </summary>
public sealed class JsonSchemaTests
{
    private static readonly JsonSchema Fact = JsonSchema.Object(
        ("text", JsonSchema.String()),
        ("importance", JsonSchema.Integer(null, 1, 10)),
        ("visibility", JsonSchema.Enum(null, "public", "dm_only")),
        ("entities", JsonSchema.Array(JsonSchema.String(), maxItems: 2)),
        ("weight", JsonSchema.Number()),
        ("secret", JsonSchema.Boolean()));

    private static readonly JsonSchema Round = JsonSchema.Object(("facts", JsonSchema.Array(Fact, maxItems: 3)));

    private const string GoodFact = """{"text":"The bridge fell.","importance":7,"visibility":"public","entities":["bridge"],"weight":0.5,"secret":false}""";

    private static string? Check(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Round.Validate(document.RootElement);
    }

    [Fact]
    public void A_matching_value_passes() => Assert.Null(Check($$"""{"facts":[{{GoodFact}}]}"""));

    [Theory]
    [InlineData("""{"facts":{}}""", "$.facts: expected an array.")]
    [InlineData("""{}""", "$: missing property \"facts\".")]
    [InlineData("""{"facts":[],"extra":true}""", "$: unexpected property \"extra\".")]
    [InlineData("""{"facts":[1,2,3,4]}""", "$.facts: 4 items, at most 3 allowed.")]
    [InlineData("""{"facts":[{"text":"x","importance":0,"visibility":"public","entities":[],"weight":1,"secret":true}]}""", "$.facts[0].importance: 0 is below the minimum 1.")]
    [InlineData("""{"facts":[{"text":"x","importance":11,"visibility":"public","entities":[],"weight":1,"secret":true}]}""", "$.facts[0].importance: 11 is above the maximum 10.")]
    [InlineData("""{"facts":[{"text":"x","importance":2.5,"visibility":"public","entities":[],"weight":1,"secret":true}]}""", "$.facts[0].importance: expected an integer.")]
    [InlineData("""{"facts":[{"text":"x","importance":2,"visibility":"secret","entities":[],"weight":1,"secret":true}]}""", "$.facts[0].visibility: \"secret\" is not one of \"public\", \"dm_only\".")]
    [InlineData("""{"facts":[{"text":5,"importance":2,"visibility":"public","entities":[],"weight":1,"secret":true}]}""", "$.facts[0].text: expected a string.")]
    [InlineData("""{"facts":[{"text":"x","importance":2,"visibility":"public","entities":["a","b","c"],"weight":1,"secret":true}]}""", "$.facts[0].entities: 3 items, at most 2 allowed.")]
    [InlineData("""{"facts":[{"text":"x","importance":2,"visibility":"public","entities":[],"weight":"1","secret":true}]}""", "$.facts[0].weight: expected a number.")]
    [InlineData("""{"facts":[{"text":"x","importance":2,"visibility":"public","entities":[],"weight":1,"secret":"no"}]}""", "$.facts[0].secret: expected true or false.")]
    public void A_value_that_breaks_the_schema_is_told_where_and_how(string json, string error) => Assert.Equal(error, Check(json));

    [Fact]
    public void The_schema_document_requires_every_property_and_forbids_others()
    {
        using var document = JsonDocument.Parse(Round.ToJson());
        var fact = document.RootElement.GetProperty("properties").GetProperty("facts");

        Assert.Equal(3, fact.GetProperty("maxItems").GetInt32());
        var items = fact.GetProperty("items");
        Assert.False(items.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["text", "importance", "visibility", "entities", "weight", "secret"], items.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["public", "dm_only"], items.GetProperty("properties").GetProperty("visibility").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.False(items.GetProperty("properties").GetProperty("weight").TryGetProperty("minimum", out _));
    }

    [Fact]
    public void Without_its_number_bounds_a_schema_keeps_everything_else_at_every_depth()
    {
        var sent = Round.WithoutNumberBounds();

        Assert.Equal((true, false), (Round.HasNumberBounds, sent.HasNumberBounds));
        Assert.Equal(Round.ToJson().Replace(",\"minimum\":1,\"maximum\":10", "").Replace(",\"maxItems\":2", "").Replace(",\"maxItems\":3", ""), sent.ToJson());
        Assert.Contains("\"enum\":[\"public\",\"dm_only\"]", sent.ToJson());
        // Any of the three counts, alone and nested.
        Assert.True(JsonSchema.Object(("a", JsonSchema.Integer(minimum: 0))).HasNumberBounds);
        Assert.True(JsonSchema.Array(JsonSchema.Integer(maximum: 5)).HasNumberBounds);
        Assert.True(JsonSchema.Array(JsonSchema.String(), maxItems: 0).HasNumberBounds);
        Assert.False(JsonSchema.Object(("a", JsonSchema.Enum(null, "x")), ("b", JsonSchema.Array(JsonSchema.Integer()))).HasNumberBounds);
    }
}
