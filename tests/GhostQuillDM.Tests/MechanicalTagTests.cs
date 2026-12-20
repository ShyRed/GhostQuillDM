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
    [InlineData("[[hp: Mira | –1]]", "hp", -1)]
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
    [InlineData("Narration.\n[[hp: Mira | lots]]")]
    [InlineData("Narration.\n[[hp: Mira | 3]]")]
    [InlineData("Narration.\n[[check: Mira | Agility]]")]
    [InlineData("Narration.\n[[check: Mira | Agility | hard]]")]
    [InlineData("Narration.\n[[item+: Mira | ]]")]
    [InlineData("Narration.\n[[hp: Mira | -3")]
    [InlineData("Narration.\n[[hp: Mi")]
    [InlineData("Narration.\n[[hp: Mira | -3\nMore narration.")]
    [InlineData("Narration.\n[[item+: Mira | rope] and more")]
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
    [InlineData("The sign on the door says [[Closed]].")]
    [InlineData("[Check: the lock holds] and [hp: 3] are the DM's own notes.")]
    [InlineData("The note says\n  [Check: the lock holds] and it does.")]
    [InlineData("A broken [[hp Mira -3]] is no tag: only [[keyword: starts one.")]
    [InlineData("[[teleport: Mira | home]]")]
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
        // As a model streams it, with LF line breaks whatever the checkout made of this file.
        var turn = Turn.ReplaceLineEndings("\n");
        var expected = MechanicalTags.Parse(turn).Narration;
        for (var size = 1; size <= 7; size++)
        {
            for (var offset = 0; offset < size; offset++)
            {
                var filter = new TagFilter();
                var shown = Split(turn, size, offset).Select(filter.Push).ToList();
                Assert.All(shown, piece => Assert.DoesNotContain("[", piece));
                Assert.Equal(expected, (string.Concat(shown) + filter.Finish()).TrimEnd());
            }
        }
    }

    [Fact]
    public void A_possible_tag_start_is_held_back_until_it_is_known_not_to_be_one()
    {
        var filter = new TagFilter();

        Assert.Equal("She ", filter.Push("She ["));
        Assert.Equal("", filter.Push("["));
        Assert.Equal("", filter.Push("hp: Mi"));
        Assert.Equal(" waves.", filter.Push("ra | -1]] waves."));
        Assert.Equal(" ", filter.Push(" [[c"));
        Assert.Equal("[[cool]] grin.", filter.Push("ool]] grin."));
        Assert.Equal(" ", filter.Push(" [[h"));
        // The text ends in what can only be the start of a tag: it stays hidden, and counts as a tag cut off.
        Assert.Equal("", filter.Finish());
        Assert.False(filter.Spans[^1].Closed);
    }

    [Theory]
    [InlineData("Narration.\n[hp: Mira | -3]")]
    [InlineData("Narration.\n[hp: Mira | -3]  \nMore narration.")]
    [InlineData("Narration.\n  [ Item+ : Mira | rope]")]
    [InlineData("Narration.\n[check: Mira | Agility | 13")]
    [InlineData("Narration.\n[hp: Mi")]
    public void A_line_of_nothing_but_a_single_bracket_tag_is_a_broken_tag_hidden_and_rewritten(string text)
    {
        var parsed = MechanicalTags.Parse(text);

        var broken = Assert.Single(parsed.Broken);
        Assert.StartsWith("[", broken.TrimStart());
        Assert.Empty(parsed.Tags);
        Assert.DoesNotContain("Mira", parsed.Narration);
        Assert.DoesNotContain("[", parsed.Narration);
        Assert.StartsWith("Narration.", parsed.Narration);
    }

    [Fact]
    public void A_line_starting_with_a_single_bracket_tag_is_held_back_while_it_streams_until_its_line_shows_whether_it_is_one()
    {
        var hidden = new TagFilter();
        Assert.Equal("Done.\n", hidden.Push("Done.\n[h"));
        Assert.Equal("", hidden.Push("p: Mira | -3]"));
        Assert.Equal("\nNext.", hidden.Push("  \nNext."));
        Assert.False(Assert.Single(hidden.Spans).Closed);

        var prose = new TagFilter();
        Assert.Equal("Done.\n", prose.Push("Done.\n[Check: the lock"));
        Assert.Equal("", prose.Push(" holds] "));
        Assert.Equal("[Check: the lock holds] and it does.", prose.Push("and it does."));
        Assert.Empty(prose.Spans);

        // Within a line a single bracket never starts a tag, so nothing is held back there.
        Assert.Equal("Mira says [hp", new TagFilter().Push("Mira says [hp"));
    }

    [Fact]
    public void A_tag_ends_at_its_last_closing_bracket_so_brackets_inside_it_stay_in_its_text()
    {
        var parsed = MechanicalTags.Parse("Mira finds it.\n[[item+: Mira | map [old]]]");

        Assert.Equal("Mira finds it.", parsed.Narration);
        Assert.Equal("map [old]", Assert.Single(parsed.Tags).Text);
    }

    [Fact]
    public void Removing_tags_changes_nothing_else_in_the_narration_not_even_trailing_spaces()
    {
        var parsed = MechanicalTags.Parse("A hard break  \nfollows.\n\n[[hp: Mira | -1]]\n\nThe end.  \n[[item+: Mira | rope]]");

        Assert.Equal("A hard break  \nfollows.\n\nThe end.  ", parsed.Narration);
        Assert.Equal(2, parsed.Tags.Count);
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
