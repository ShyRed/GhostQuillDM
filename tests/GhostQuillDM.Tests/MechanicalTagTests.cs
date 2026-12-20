using GhostQuillDM.Turns;

namespace GhostQuillDM.Tests;

/// <summary>
/// Mechanical tags (#13, ADR-0019): the fixed tag line format the DM ends a turn with, how a turn's text splits into the narration players
/// see and the tags, and the stream filter that hides tags from players even when a tag is split across stream deltas.
/// </summary>
public sealed class MechanicalTagTests
{
    private const string Turn = """
        The arrow grazes Mira's arm, and the poison burns.

        > Who goes there?

        [[hp: Mira | -3]]
        [[condition+: Mira | poisoned]]
        [[item+: Mira | silver key]]
        [[item-: Mira | rope]]
        [[condition-: Mira | hidden]]
        [[check: Mira | Agility | 13]]
        """;

    [Fact]
    public void A_turn_splits_into_its_narration_and_its_tags_in_order()
    {
        var parsed = MechanicalTags.Parse(Turn);

        Assert.Equal("The arrow grazes Mira's arm, and the poison burns.\n\n> Who goes there?", parsed.Narration);
        Assert.False(parsed.Malformed);
        Assert.Equal(
        [
            new MechanicalTag(MechanicalTagKinds.Hp, "Mira", Amount: -3),
            new MechanicalTag(MechanicalTagKinds.ConditionAdded, "Mira", Text: "poisoned"),
            new MechanicalTag(MechanicalTagKinds.ItemGained, "Mira", Text: "silver key"),
            new MechanicalTag(MechanicalTagKinds.ItemLost, "Mira", Text: "rope"),
            new MechanicalTag(MechanicalTagKinds.ConditionRemoved, "Mira", Text: "hidden"),
            new MechanicalTag(MechanicalTagKinds.Check, "Mira", Attribute: "Agility", Difficulty: 13),
        ], parsed.Tags);
    }

    [Theory]
    [InlineData("[[HP : Mira | +2]]", "hp", 2)]
    [InlineData("[[hp: Mira | −4]]", "hp", -4)]
    [InlineData("[hp: Mira | -1]", "hp", -1)]
    [InlineData("[[ condition + : Mira | blessed ]]", "condition+", 0)]
    public void Small_variations_of_the_format_still_parse(string line, string kind, int amount)
    {
        var parsed = MechanicalTags.Parse($"Narration.\n{line}");

        Assert.False(parsed.Malformed);
        var tag = Assert.Single(parsed.Tags);
        Assert.Equal((kind, "Mira"), (tag.Kind, tag.Character));
        if (kind == "hp")
        {
            Assert.Equal(amount, tag.Amount);
        }
        Assert.Equal("Narration.", parsed.Narration);
    }

    [Theory]
    [InlineData("Narration.\n[[hp Mira -3]]")]
    [InlineData("Narration.\n[[hp: Mira | lots]]")]
    [InlineData("Narration.\n[[hp: Mira | 3]]")]
    [InlineData("Narration.\n[[check: Mira | Agility]]")]
    [InlineData("Narration.\n[[check: Mira | Agility | hard]]")]
    [InlineData("Narration.\n[[teleport: Mira | home]]")]
    [InlineData("Narration.\n[[item+: Mira | ]]")]
    [InlineData("Narration.\n[[hp: Mira | -3")]
    [InlineData("Narration.\n[[hp: Mi")]
    [InlineData("Narration.\n[hp: Mira | -3\nMore narration.")]
    public void Something_tag_like_that_does_not_parse_or_a_turn_ending_mid_tag_is_malformed_and_hidden(string text)
    {
        var parsed = MechanicalTags.Parse(text);

        Assert.True(parsed.Malformed);
        Assert.DoesNotContain("[", parsed.Narration);
        Assert.DoesNotContain("Mira", parsed.Narration);
        Assert.StartsWith("Narration.", parsed.Narration);
    }

    [Theory]
    [InlineData("She [smiles] and waves.")]
    [InlineData("A note reads: [Cool water, 3 coins].")]
    [InlineData("The bracket at the end [")]
    [InlineData("Ice [I mean it] cracks.")]
    public void Brackets_in_ordinary_narration_are_left_alone(string text)
    {
        var parsed = MechanicalTags.Parse(text);

        Assert.Equal(text, parsed.Narration);
        Assert.Empty(parsed.Tags);
        Assert.False(parsed.Malformed);
    }

    [Fact]
    public void Tags_are_hidden_from_the_stream_however_the_text_is_split_into_deltas()
    {
        var expected = MechanicalTags.Parse(Turn).Narration;
        for (var size = 1; size <= 7; size++)
        {
            for (var offset = 0; offset < size; offset++)
            {
                var filter = new TagFilter();
                var visible = new System.Text.StringBuilder();
                var pieces = Split(Turn, size, offset);
                foreach (var piece in pieces)
                {
                    var shown = filter.Push(piece);
                    Assert.DoesNotContain("[", shown);
                    visible.Append(shown);
                }
                visible.Append(filter.Finish());
                Assert.Equal(expected, visible.ToString().TrimEnd());
            }
        }
    }

    [Fact]
    public void A_possible_tag_start_is_held_back_until_it_is_known_not_to_be_one()
    {
        var filter = new TagFilter();

        Assert.Equal("She ", filter.Push("She ["));
        Assert.Equal("", filter.Push("c"));
        Assert.Equal("[cool] grin.", filter.Push("ool] grin."));
        Assert.Equal(" ", filter.Push(" [["));
        Assert.Equal("", filter.Push("hp: Mira | -1]]"));
        Assert.Equal("", filter.Finish());
    }

    [Fact]
    public void Tags_format_back_into_tag_lines_that_parse_the_same()
    {
        var tags = MechanicalTags.Parse(Turn).Tags;

        var lines = MechanicalTags.Format(tags);

        Assert.Equal("[[hp: Mira | -3]]", lines.Split('\n')[0]);
        Assert.Equal(tags, MechanicalTags.Parse($"x\n{lines}").Tags);
    }

    private static IEnumerable<string> Split(string text, int size, int offset)
    {
        if (offset > 0)
        {
            yield return text[..Math.Min(offset, text.Length)];
        }
        for (var i = offset; i < text.Length; i += size)
        {
            yield return text.Substring(i, Math.Min(size, text.Length - i));
        }
    }
}
