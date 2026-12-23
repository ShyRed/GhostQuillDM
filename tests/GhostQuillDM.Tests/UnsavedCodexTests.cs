using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.CodexApi;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// What the host types into the Codex's editors is kept until it is saved or discarded, and an entry changed meanwhile is shown beside it (#98,
/// spec §8, ADR-0030): the real web UI in a <see cref="BrowserTab"/> against the real server. What the Archivist does to an entry meanwhile is
/// done through the host's API, a rebuild's part directly in the database.
/// </summary>
public sealed class UnsavedCodexTests : IAsyncLifetime
{
    private const string Unsaved = "You have unsaved changes.";
    private const string Back = "Your unsaved changes are back.";
    private const string Newer = "This entry has changed since you began.";
    private const string NewVersion = "The new version";
    private const string Discard = "Discard changes";
    private const string Continue = "Continue editing";
    private const string ShowSecrets = "Show DM-only entries";
    private const string HideSecrets = "Hide them again";

    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private Table _table = null!;
    private long _jorg;
    private long _cult;

    private string Codex => $"#/adventures/{_table.Id}/codex";

    public async Task InitializeAsync()
    {
        _table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), Reply("The tide turns.")));
        (await _table.Alice.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        _jorg = (await _table.Alice.CreateCardOk(_table.Id, Card("Jörg", aliases: ["the innkeeper"], description: "Keeps the inn."))).Id!.Value;
        _cult = (await _table.Alice.CreateCardOk(_table.Id, Card("SECRET-CULT", "faction", description: "SECRET-PLANS", visibility: "dm_only"))).Id!.Value;
        // One closed chapter and a synopsis, as if rounds had been played.
        _app.Scalar("DROP TRIGGER chapters_of_final_rounds; SELECT 1", _table.Id);
        CloseChapter(lastRound: 2, "Mira arrives.");
        WriteSynopsis("So far, so good.");
    }

    public async Task DisposeAsync()
    {
        _tabs.ForEach(tab => tab.Dispose());
        await _table.DisposeAsync();
        _app.Dispose();
    }

    /// <summary>The chapter from round 0 on closes (again, after a rebuild dropped it).</summary>
    private void CloseChapter(int lastRound, string summary)
    {
        _app.Scalar("DELETE FROM chapters WHERE adventure_id = $id; SELECT 1", _table.Id);
        _app.Scalar($"INSERT INTO chapters (adventure_id, first_round, last_round, closed_by, summary, rounds_summarized, closed_at) VALUES ($id, 0, {lastRound}, 'scene', '{summary}', 3, '2026-12-01T00:00:00Z') RETURNING id", _table.Id);
    }

    private void WriteSynopsis(string text) =>
        _app.Scalar($"INSERT INTO synopses (adventure_id, through_round, chapters, text, created_at) VALUES ($id, 2, 1, '{text}', '2026-12-01T00:00:00Z') RETURNING id", _table.Id);

    /// <summary>A rebuild of the memory drops the chapters and the synopsis first; it writes them again in the background.</summary>
    private void DropStory() => _app.Scalar("DELETE FROM synopses WHERE adventure_id = $id; DELETE FROM chapters WHERE adventure_id = $id; SELECT 1", _table.Id);

    private static int Requests(BrowserTab tab, string part) => int.Parse(tab.Run($"return requests.filter((r) => r.includes('{part}')).length;"), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A rebuild drops the card.</summary>
    private void DropCard(long id) => _app.Scalar("DELETE FROM entity_cards WHERE id = $id; SELECT 1", id);

    private BrowserTab Open(string? hash = null)
    {
        var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), hash ?? Codex);
        _tabs.Add(tab);
        return tab;
    }

    private BrowserTab Rebuild(BrowserTab tab, string how)
    {
        switch (how)
        {
            case "another page":
                tab.Hash = "#/account";
                Assert.DoesNotContain(Discard, tab.Page);
                tab.Hash = Codex;
                return tab;
            case "language":
                tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");
                Assert.Contains("ngespeicherte", tab.Page);
                tab.Run("const lang = document.getElementById('lang'); lang.value = 'en'; lang.dispatch('change');");
                return tab;
            default:
                _tabs.Remove(tab);
                tab = tab.Reload();
                _tabs.Add(tab);
                return tab;
        }
    }

    /// <summary>Clicks a button of one entry: `card`, `note`, `chapter` or `synopsis`, with its id, first round or `current`.</summary>
    private static BrowserTab PressTool(BrowserTab tab, string kind, object entry)
    {
        tab.Run($"document.getElementById('app').querySelector('[id=\"codex-{kind}-{entry}\"]').dispatch('click');");
        return tab;
    }

    private static string Field(string kind) => kind switch { "card" => "description", "note" => "note", _ => "text" };

    private object Entry(string kind) => kind switch { "chapter" => 0, "synopsis" => "current", _ => _jorg };

    private static string Focused(BrowserTab tab) => tab.Run("return document.activeElement?.isConnected ? document.activeElement.attributes.id ?? document.activeElement.attributes.name ?? document.activeElement.textContent : 'nothing';");

    private async Task<CodexCardRow> CardAsync(long id) => Assert.Single((await _table.Alice.CodexOk(_table.Id, secrets: true)).Cards, c => c.Id == id);

    /// <summary>What an entry says now: the card's description, its notes, the chapter's summary or the synopsis.</summary>
    private async Task<string> SavedAsync(string kind)
    {
        var codex = await _table.Alice.CodexOk(_table.Id, secrets: true);
        return kind switch
        {
            "card" => codex.Cards.Single(c => c.Id == _jorg).Description,
            "note" => string.Join('|', codex.Cards.Single(c => c.Id == _jorg).Notes.Select(n => n.Text)),
            "chapter" => codex.Chapters[0].Summary,
            _ => codex.Synopsis!.Text,
        };
    }

    // ---- Kept until saved or discarded

    public static TheoryData<string, string> EditorsAndRebuilds()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in new[] { "card", "note", "chapter", "synopsis" })
        {
            foreach (var how in new[] { "another page", "language", "reload" })
            {
                data.Add(kind, how);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(EditorsAndRebuilds))]
    public async Task An_editor_is_open_again_with_the_text_after_the_page_was_rebuilt(string kind, string how)
    {
        var before = await SavedAsync(kind);
        var tab = PressTool(Open(), kind, Entry(kind)).Type(Field(kind), "Typed here.");
        Assert.Contains(Unsaved, tab.Page);
        Assert.True(tab.WarnsOnClosing);

        tab = Rebuild(tab, how);

        Assert.Equal("Typed here.", tab.Value(Field(kind)));
        Assert.Contains(Back, tab.Page);
        Assert.Equal(before, await SavedAsync(kind));

        tab.PressIn(Field(kind), kind == "note" ? "Add note" : "Save");

        Assert.Equal("Typed here.", await SavedAsync(kind));
        Assert.Contains(kind == "note" ? "Note added." : "Saved and pinned.", tab.Page);
        Assert.Empty(tab.SessionStorage);
        Assert.Equal($"codex-{kind}-{Entry(kind)}", Focused(tab));
    }

    [Fact]
    public async Task A_new_card_is_kept_too_and_every_field_comes_back()
    {
        var tab = Open().Press("New card").Type("name", "Eldmoor").Type("kind", "place").Type("aliases", "the moor\nold moor").Type("description", "Foggy.");

        tab = Rebuild(tab, "reload");
        Assert.Equal(("Eldmoor", "place", "the moor\nold moor", "Foggy."), (tab.Value("name"), tab.Value("kind"), tab.Value("aliases"), tab.Value("description")));
        tab.PressIn("name", "Save");

        var card = Assert.Single((await _table.Alice.CodexOk(_table.Id)).Cards, c => c.Name == "Eldmoor");
        Assert.Equal(("place", "Foggy."), (card.Kind, card.Description));
        Assert.Equal(["the moor", "old moor"], card.Aliases);
        Assert.Empty(tab.SessionStorage);
        tab.Press("New card");
        Assert.Equal("", tab.Value("name"));
    }

    [Fact]
    public async Task Opening_another_editor_and_going_back_keep_the_text_and_the_page_says_where_it_is()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed for Jörg.");
        PressTool(tab, "chapter", 0).Type("text", "Typed for the chapter.");
        Assert.Contains("Unsaved changes: Jörg", tab.Page);
        Assert.DoesNotContain("Unsaved changes: Chapter 1", tab.Page);
        PressTool(tab, "note", _jorg).Type("note", "Typed as a note.").PressIn("note", "Back");
        Assert.Equal($"codex-note-{_jorg}", Focused(tab));

        // Closed by the host: nothing is open on the next visit, everything is still there.
        tab = Rebuild(tab, "reload");
        Assert.Equal("null", tab.Run("return document.getElementById('app').querySelector('form');"));
        foreach (var name in new[] { "Jörg", "Chapter 1", "A note on Jörg" })
        {
            Assert.Contains($"Unsaved changes: {name}", tab.Page);
        }
        Assert.Equal("Typed for Jörg.", tab.Press(Continue).Value("description"));
        Assert.Equal("name", Focused(tab));
        // What is left waiting now: the chapter first.
        Assert.Equal("Typed for the chapter.", tab.Press(Continue).Value("text"));
        tab.PressIn("text", "Save");
        Assert.Equal("Typed for the chapter.", await SavedAsync("chapter"));
        Assert.Contains("Unsaved changes: Jörg", tab.Page);

        // Discarded where it waits.
        tab.Press(Discard).Press("Really discard?").Press(Discard).Press("Really discard?");
        Assert.DoesNotContain("Unsaved changes", tab.Page);
        Assert.Empty(tab.SessionStorage);
        Assert.Equal("Keeps the inn.", PressTool(tab, "card", _jorg).Value("description"));
    }

    [Fact]
    public void Discarding_in_the_editor_shows_the_saved_entry_again()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.").Type("kind", "place");
        tab.Press(Discard).Press("Really discard?");

        Assert.Equal(("Keeps the inn.", "npc"), (tab.Value("description"), tab.Value("kind")));
        Assert.Contains("Changes discarded.", tab.Page);
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public void Showing_the_dm_only_entries_and_giving_another_entry_back_leave_the_open_editor_alone()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.");

        tab.Press(ShowSecrets);
        Assert.Contains("SECRET-CULT", tab.Page);
        Assert.Equal("Typed here.", tab.Value("description"));
        tab.Press("Give back to the Archivist");
        Assert.Contains("Given back to the Archivist.", tab.Page);
        Assert.Equal("Typed here.", tab.Value("description"));
        tab.Press(HideSecrets);
        Assert.DoesNotContain("SECRET", tab.Page);
        Assert.Equal("Typed here.", tab.Value("description"));
        Assert.Contains(Unsaved, tab.Page);
    }

    [Fact]
    public async Task What_is_typed_while_a_save_is_under_way_is_not_lost()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "First.");
        tab.Run($"requests.length = 0; hold = 'PUT /api/adventures/{_table.Id}/codex/cards/{_jorg}';");
        tab.PressIn("description", "Save").PressIn("description", "Save").Type("description", "First. Second.");
        tab.Run("release();");

        Assert.Equal("1", tab.Run("return requests.filter((r) => r.startsWith('PUT')).length;"));
        Assert.Equal("First.", (await CardAsync(_jorg)).Description);
        Assert.Contains("Unsaved changes: Jörg", tab.Page);
        tab.Press(Continue);
        Assert.Equal("First. Second.", tab.Value("description"));
        Assert.DoesNotContain(NewVersion, tab.Page);
        tab.PressIn("description", "Save");
        Assert.Equal("First. Second.", (await CardAsync(_jorg)).Description);
    }

    // ---- Read out (the page is no live region)

    /// <summary>The one thing screen readers were told.</summary>
    private static string Once(BrowserTab tab)
    {
        var heard = tab.Heard();
        Assert.NotEqual("", heard);
        Assert.DoesNotContain(" | ", heard);
        return heard;
    }

    /// <summary>The page is built anew where it stands, without another visit.</summary>
    private static void RebuildInPlace(BrowserTab tab) => tab.Run("document.getElementById('lang').dispatch('change');");

    [Fact]
    public void Each_note_is_read_out_once_and_not_again_when_the_page_is_rebuilt()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed for Jörg.");
        Assert.Equal(Unsaved, Once(tab));
        PressTool(tab, "chapter", 0);
        Assert.Equal("Unsaved changes: Jörg", Once(tab));
        tab.Type("text", "Typed for the chapter.");
        Assert.Equal(Unsaved, Once(tab));

        // What waits was told; the open editor now says that its text is back, and the next rebuild has nothing new.
        RebuildInPlace(tab);
        Assert.Equal(Back, Once(tab));
        RebuildInPlace(tab);
        tab.Type("search", "Jörg").Type("search", "");
        Assert.Equal("", tab.Heard());

        // Another visit tells both again.
        tab.Hash = "#/account";
        Assert.Equal("", tab.Heard());
        tab.Hash = Codex;
        Assert.Equal(["Unsaved changes: Jörg", Back], tab.Heard().Split(" | ").Order(StringComparer.Ordinal));

        tab.PressIn("text", "Back");
        Assert.Equal("Unsaved changes: Chapter 1", Once(tab));
        tab.Press(Continue);
        Assert.Equal(Back, Once(tab));
        tab.PressIn("description", "Save");
        Assert.Equal("Saved and pinned.", Once(tab));
        tab.Press(Discard);
        Assert.Equal("Really discard?", Once(tab));
        tab.Press("Really discard?");
        Assert.Equal("Changes discarded.", Once(tab));
    }

    [Fact]
    public void Nothing_of_a_dm_only_entry_is_read_out_before_the_host_asks()
    {
        const string NotShown = "There are unsaved changes to an entry that is not shown here. Continuing also shows the DM-only entries.";
        var tab = PressTool(Open().Press(ShowSecrets), "card", _cult).Type("description", "SECRET, typed.");
        tab.Heard();

        tab.Press(HideSecrets);
        Assert.Equal(NotShown, Once(tab));
        tab.Hash = "#/account";
        tab.Hash = Codex;
        Assert.Equal(NotShown, Once(tab));
        RebuildInPlace(tab);
        Assert.Equal("", tab.Heard());

        tab.Press(ShowSecrets);
        Assert.Equal("Unsaved changes: SECRET-CULT", Once(tab));
    }

    // ---- An entry changed meanwhile

    [Theory]
    [InlineData("card")]
    [InlineData("chapter")]
    [InlineData("synopsis")]
    public async Task A_conflict_keeps_the_editor_open_and_shows_the_new_version_and_only_the_next_save_replaces_it(string kind)
    {
        async Task ChangeAsync(string text) => (kind switch
        {
            "card" => await _table.Alice.UpdateCard(_table.Id, _jorg, Card("Jörg", aliases: ["the innkeeper"], description: text)),
            "chapter" => await _table.Alice.SetChapter(_table.Id, 0, text),
            _ => await _table.Alice.SetSynopsis(_table.Id, text),
        }).EnsureSuccessStatusCode();
        var tab = PressTool(Open(), kind, Entry(kind)).Type(Field(kind), "Typed here.");
        await ChangeAsync("Changed elsewhere.");
        tab.Heard();

        tab.PressIn(Field(kind), "Save");

        Assert.Equal("Changed elsewhere.", await SavedAsync(kind));
        Assert.Equal("Typed here.", tab.Value(Field(kind)));
        Assert.Contains(Newer, tab.Page);
        Assert.Contains("Changed elsewhere.", tab.Run("return visible(document.getElementById('app').querySelector('.draft-newer'));"));
        // It is announced once, and the note itself is no live region that would be read a second time.
        Assert.StartsWith(Newer, Once(tab), StringComparison.Ordinal);
        Assert.Equal("0 0", tab.Run("const note = document.getElementById('app').querySelector('.draft-newer').parentNode; return `${note.querySelectorAll('[role]').length} ${note.querySelectorAll('[aria-live]').length}`;"));

        // Yet another version stops the save again and is shown instead.
        await ChangeAsync("Changed again.");
        tab.PressIn(Field(kind), "Save");
        Assert.Equal("Changed again.", await SavedAsync(kind));
        Assert.Contains("Changed again.", tab.Run("return visible(document.getElementById('app').querySelector('.draft-newer'));"));
        Assert.Contains("has changed once more", tab.Page);
        Assert.StartsWith("This entry has changed once more.", Once(tab), StringComparison.Ordinal);

        // It is still shown after a reload.
        tab = Rebuild(tab, "reload");
        Assert.Equal("Typed here.", tab.Value(Field(kind)));
        Assert.Contains("Changed again.", tab.Run("return visible(document.getElementById('app').querySelector('.draft-newer'));"));

        tab.PressIn(Field(kind), "Save");
        Assert.Equal("Typed here.", await SavedAsync(kind));
        Assert.Empty(tab.SessionStorage);
        Assert.DoesNotContain(NewVersion, tab.Page);
    }

    [Fact]
    public async Task Discarding_after_a_conflict_keeps_the_new_version()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.");
        await _table.Alice.UpdateCardOk(_table.Id, _jorg, Card("Jörg", description: "Changed elsewhere."));
        tab.PressIn("description", "Save").Press(Discard).Press("Really discard?");

        Assert.Equal(("Changed elsewhere.", ""), (tab.Value("description"), tab.Value("aliases")));
        Assert.DoesNotContain(NewVersion, tab.Page);
    }

    [Fact]
    public async Task A_card_changed_while_the_visit_was_elsewhere_shows_its_new_version_at_once()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.");
        tab.Hash = "#/account";
        await _table.Alice.UpdateCardOk(_table.Id, _jorg, Card("Jörg", description: "Changed elsewhere."));
        tab.Hash = Codex;

        Assert.Contains(NewVersion, tab.Page);
        tab.PressIn("description", "Save");
        Assert.Equal("Typed here.", (await CardAsync(_jorg)).Description);
    }

    [Fact]
    public async Task A_card_changed_between_the_check_and_the_save_is_shown_too()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.");
        tab.Run($"hold = 'PUT /api/adventures/{_table.Id}/codex/cards/{_jorg}';");
        tab.PressIn("description", "Save");
        await _table.Alice.UpdateCardOk(_table.Id, _jorg, Card("Jörg", description: "Changed elsewhere."));
        // The server refuses it (card_changed).
        tab.Run("release();");

        Assert.Equal("Changed elsewhere.", (await CardAsync(_jorg)).Description);
        Assert.Equal("Typed here.", tab.Value("description"));
        Assert.Contains(NewVersion, tab.Page);
        Assert.Contains("Changed elsewhere.", tab.Page);
        tab.PressIn("description", "Save");
        Assert.Equal("Typed here.", (await CardAsync(_jorg)).Description);
    }

    [Fact]
    public async Task A_chapter_closed_again_with_other_rounds_is_a_new_version_even_with_the_same_summary()
    {
        var tab = PressTool(Open(), "chapter", 0).Type("text", "Typed here.");
        CloseChapter(lastRound: 4, "Mira arrives.");

        tab.PressIn("text", "Save");

        Assert.Equal("Mira arrives.", await SavedAsync("chapter"));
        Assert.Contains("rounds 0–4", tab.Run("return visible(document.getElementById('app').querySelector('.draft-newer'));"));
        tab.PressIn("text", "Save");
        Assert.Equal("Typed here.", await SavedAsync("chapter"));
    }

    // ---- DM-only entries

    [Theory]
    [InlineData("another page")]
    [InlineData("language")]
    [InlineData("reload")]
    public async Task Text_of_a_dm_only_card_is_kept_and_stays_hidden_until_the_host_asks_for_it(string how)
    {
        var tab = PressTool(Open().Press(ShowSecrets), "card", _cult).Type("description", "SECRET-EDIT.");
        tab.Run("requests.length = 0;");

        tab = Rebuild(tab, how);

        Assert.Contains("unsaved changes to an entry that is not shown here", tab.Page);
        Assert.DoesNotContain("SECRET", tab.Page);
        Assert.Equal("null", tab.Run("return document.getElementById('app').querySelector('form');"));
        Assert.Equal("0", tab.Run("return requests.filter((r) => r.includes('secrets')).length;"));

        tab.Press(Continue);
        Assert.Equal(("SECRET-CULT", "SECRET-EDIT."), (tab.Value("name"), tab.Value("description")));
        tab.PressIn("description", "Save");
        Assert.Equal("SECRET-EDIT.", (await CardAsync(_cult)).Description);
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public void Hiding_the_dm_only_entries_hides_an_editor_with_one_and_keeps_its_text()
    {
        var tab = PressTool(Open().Press(ShowSecrets), "card", _cult).Type("description", "SECRET-EDIT.");

        tab.Press(HideSecrets);

        Assert.DoesNotContain("SECRET", tab.Page);
        Assert.Equal("null", tab.Run("return document.getElementById('app').querySelector('form');"));
        tab.Press(ShowSecrets);
        Assert.Contains("Unsaved changes: SECRET-CULT", tab.Page);
        Assert.Equal("SECRET-EDIT.", tab.Press(Continue).Value("description"));
    }

    [Theory]
    [InlineData("card", "New card")]
    [InlineData("note", null)]
    public void What_is_typed_as_dm_only_stays_hidden_on_the_next_visit_too(string kind, string? press)
    {
        var tab = Open();
        _ = press is null ? PressTool(tab, "note", _jorg) : tab.Press(press);
        tab.Type(kind == "card" ? "name" : "note", "SECRET-IDEA").Type("visibility", "dm_only");

        tab = Rebuild(tab, "reload");

        Assert.Contains("There are unsaved changes to a DM-only entry.", tab.Page);
        Assert.DoesNotContain("SECRET-IDEA", tab.Page);
        Assert.Equal("null", tab.Run("return document.getElementById('app').querySelector('form');"));
        // Its entry is one the host sees anyway: nothing else secret has to be shown for it.
        Assert.Equal("SECRET-IDEA", tab.Press(Continue).Value(kind == "card" ? "name" : "note"));
        Assert.Equal("0", tab.Run("return requests.filter((r) => r.includes('secrets')).length;"));
    }

    [Fact]
    public async Task A_card_made_dm_only_meanwhile_is_neither_shown_nor_asked_for_nor_replaced_before_the_host_asks()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.");
        await _table.Alice.UpdateCardOk(_table.Id, _jorg, Card("Jörg", description: "SECRET-POISONER", visibility: "dm_only"));

        // As often as the host tries.
        tab.PressIn("description", "Save").PressIn("description", "Save");

        Assert.Equal(("SECRET-POISONER", "dm_only"), ((await CardAsync(_jorg)).Description, (await CardAsync(_jorg)).Visibility));
        Assert.Equal("Typed here.", tab.Value("description"));
        Assert.DoesNotContain("SECRET", tab.Page + string.Concat(tab.SessionStorage.Values));
        Assert.Equal("0", tab.Run("return requests.filter((r) => r.includes('secrets')).length;"));
        Assert.Contains("is no longer shown here, so nothing was saved", tab.Page);

        tab.Press(ShowSecrets);
        Assert.Equal("Typed here.", tab.Value("description"));
        tab.PressIn("description", "Save");
        Assert.Equal("SECRET-POISONER", (await CardAsync(_jorg)).Description);
        Assert.Contains("SECRET-POISONER", tab.Run("return visible(document.getElementById('app').querySelector('.draft-newer'));"));
        Assert.Contains("DM only", tab.Run("return visible(document.getElementById('app').querySelector('.draft-newer'));"));
        tab.PressIn("description", "Save");
        Assert.Equal("Typed here.", (await CardAsync(_jorg)).Description);
    }

    // ---- Drafts nobody can save any more

    [Fact]
    public void A_card_a_rebuild_dropped_brings_no_text_back()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed for Jörg.");
        tab.Hash = "#/account";
        DropCard(_jorg);

        tab.Hash = Codex;

        Assert.DoesNotContain("Typed", tab.Page);
        Assert.DoesNotContain("Unsaved changes: ", tab.Page);
        // Whether the card is gone or DM-only, the page only knows once the host asks.
        tab.Press(Continue);
        Assert.Contains("This entry is no longer in the Codex", tab.Page);
        Assert.False(tab.Offers(Continue));
        Assert.Empty(tab.SessionStorage);
        // The button that was pressed is gone with the note.
        Assert.Equal("New card", Focused(tab));
    }

    [Theory]
    [InlineData("chapter", true)]
    [InlineData("chapter", false)]
    [InlineData("synopsis", true)]
    [InlineData("synopsis", false)]
    public async Task Text_of_a_chapter_or_the_synopsis_waits_until_a_rebuild_has_written_it_again(string kind, bool sameText)
    {
        var before = await SavedAsync(kind);
        var tab = PressTool(Open(), kind, Entry(kind)).Type("text", "Typed here.");
        DropStory();

        // The open editor says so and keeps the text; closed, it is listed, with nothing to continue for now.
        tab.PressIn("text", "Save");
        Assert.Contains("This entry is not in the Codex at the moment, so nothing was saved.", tab.Page);
        Assert.Equal("Typed here.", tab.Value("text"));
        tab.PressIn("text", "Back");
        var name = kind == "chapter" ? "Chapter from round 0" : "The story so far";
        Assert.Contains($"Unsaved changes: {name}. It is not in the Codex at the moment.", tab.Page);
        Assert.False(tab.Offers(Continue));
        tab = Rebuild(tab, "reload");
        Assert.Contains($"Unsaved changes: {name}. It is not in the Codex at the moment.", tab.Page);
        Assert.False(tab.Offers(Continue));
        Assert.True(tab.Offers(Discard));
        // It is no DM-only entry, so none are loaded for it; and showing them does not drop it either.
        Assert.Equal(0, Requests(tab, "secrets"));
        tab.Press(ShowSecrets).Press(HideSecrets);
        Assert.Contains($"Unsaved changes: {name}.", tab.Page);

        CloseChapter(2, kind == "chapter" && !sameText ? "Written anew." : "Mira arrives.");
        WriteSynopsis(kind == "synopsis" && !sameText ? "Written anew." : "So far, so good.");
        tab = Rebuild(tab, "reload");
        tab.Press(Continue);
        Assert.Equal("Typed here.", tab.Value("text"));
        if (sameText)
        {
            Assert.DoesNotContain(NewVersion, tab.Page);
            Assert.Equal(before, await SavedAsync(kind));
        }
        else
        {
            Assert.Contains("Written anew.", tab.Run("return visible(document.getElementById('app').querySelector('.draft-newer'));"));
        }
        tab.PressIn("text", "Save");
        Assert.Equal("Typed here.", await SavedAsync(kind));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public void Text_of_a_dropped_chapter_can_be_discarded_where_it_waits()
    {
        var tab = PressTool(Open(), "chapter", 0).Type("text", "Typed here.");
        tab.Hash = "#/account";
        DropStory();
        tab.Hash = Codex;

        tab.Press(Discard).Press("Really discard?");

        Assert.DoesNotContain("Unsaved changes", tab.Page);
        Assert.Empty(tab.SessionStorage);
        Assert.Equal("New card", Focused(tab));
    }

    [Theory]
    [InlineData("card")]
    [InlineData("note")]
    public void Saving_to_an_entry_that_is_gone_says_so_and_leaves_the_text_on_the_page(string kind)
    {
        var tab = PressTool(Open().Press(ShowSecrets), kind, Entry(kind)).Type(Field(kind), "Typed here.");
        DropCard(_jorg);

        tab.PressIn(Field(kind), kind == "note" ? "Add note" : "Save");

        Assert.Contains("This entry is no longer in the Codex", tab.Page);
        Assert.Equal("Typed here.", tab.Value(Field(kind)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_finished_or_deleted_adventure_brings_no_text_back(bool deleted)
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.");
        tab.Hash = "#/account";
        (deleted ? await _table.Alice.DeleteAsync($"/api/adventures/{_table.Id}") : await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        tab.Hash = Codex;

        Assert.DoesNotContain("Typed here.", tab.Page);
        Assert.False(tab.Offers(Discard));
        Assert.Empty(tab.SessionStorage);
    }

    [Theory]
    [InlineData("card")]
    [InlineData("note")]
    public async Task Saving_after_the_adventure_was_deleted_says_that_the_adventure_is_gone(string kind)
    {
        var tab = PressTool(Open(), kind, _jorg).Type(Field(kind), "Typed here.");
        (await _table.Alice.DeleteAsync($"/api/adventures/{_table.Id}")).EnsureSuccessStatusCode();

        tab.PressIn(Field(kind), kind == "note" ? "Add note" : "Save");

        Assert.Contains("You no longer have access to this adventure.", tab.Page);
        Assert.DoesNotContain("no longer in the Codex", tab.Page);
        Assert.Equal("Typed here.", tab.Value(Field(kind)));
    }

    // ---- A save that ends when the page looks different

    [Theory]
    [InlineData("card")]
    [InlineData("note")]
    public async Task Something_new_saved_while_the_user_was_away_is_neither_unsaved_nor_saved_twice(string kind)
    {
        var tab = Open();
        _ = kind == "card" ? tab.Press("New card").Type("name", "Eldmoor").Type("description", "Foggy.") : PressTool(tab, "note", _jorg).Type("note", "Limps.");
        var url = $"POST /api/adventures/{_table.Id}/codex/cards{(kind == "note" ? $"/{_jorg}/notes" : "")}";
        var (field, press) = kind == "card" ? ("name", "Save") : ("note", "Add note");
        tab.Run($"requests.length = 0; hold = '{url}';");
        tab.PressIn(field, press);
        tab.Hash = "#/account";
        tab.Hash = Codex;

        // Not answered yet: the text is there, and a second press sends nothing.
        Assert.NotEqual("", tab.Value(field));
        tab.PressIn(field, press);
        Assert.Equal(1, Requests(tab, url));
        tab.Heard();
        tab.Run("release();");

        Assert.Equal("null", tab.Run("return document.getElementById('app').querySelector('form');"));
        Assert.DoesNotContain("nsaved changes", tab.Page);
        Assert.Contains(kind == "card" ? "Eldmoor" : "Limps.", tab.Page);
        Assert.Contains(kind == "card" ? "Saved and pinned." : "Note added.", tab.Page);
        Assert.Equal(kind == "card" ? "Saved and pinned." : "Note added.", Once(tab));
        Assert.Empty(tab.SessionStorage);
        Assert.Equal(1, Requests(tab, url));
        var cards = (await _table.Alice.CodexOk(_table.Id)).Cards;
        Assert.Single(kind == "card" ? cards.Where(c => c.Name == "Eldmoor").Select(c => c.Name) : cards.Single(c => c.Id == _jorg).Notes.Select(n => n.Text));
    }

    [Theory]
    [InlineData("card")]
    [InlineData("note")]
    public async Task What_is_typed_into_the_form_of_something_new_while_that_is_being_sent_stays_as_unsaved_changes(string kind)
    {
        var tab = Open();
        _ = kind == "card" ? tab.Press("New card").Type("name", "Eldmoor") : PressTool(tab, "note", _jorg).Type("note", "Eldmoor");
        var url = $"POST /api/adventures/{_table.Id}/codex/cards{(kind == "note" ? $"/{_jorg}/notes" : "")}";
        var (field, press) = kind == "card" ? ("name", "Save") : ("note", "Add note");
        tab.Run($"requests.length = 0; hold = '{url}';");
        tab.PressIn(field, press).PressIn(field, "Back");
        _ = kind == "card" ? tab.Press("New card") : PressTool(tab, "note", _jorg);
        tab.Type(field, "Fogmere").PressIn(field, press);
        Assert.Equal(1, Requests(tab, url));
        Assert.Contains("still being saved", tab.Page);
        tab.Run("release();");

        // The first one is there, and the second one is still in its form, unsaved.
        Assert.Equal("Fogmere", tab.Value(field));
        Assert.Contains(Unsaved, tab.Page);
        Assert.Contains("Eldmoor", tab.Page);
        tab = Rebuild(tab, "reload");
        Assert.Equal("Fogmere", tab.Value(field));
        tab.PressIn(field, press);

        Assert.Empty(tab.SessionStorage);
        var cards = (await _table.Alice.CodexOk(_table.Id)).Cards;
        var names = kind == "card" ? cards.Select(c => c.Name).ToList() : cards.Single(c => c.Id == _jorg).Notes.Select(n => n.Text).ToList();
        Assert.Single(names, "Eldmoor");
        Assert.Single(names, "Fogmere");
    }

    [Fact]
    public async Task A_save_that_finds_a_newer_version_leaves_what_was_typed_into_the_reopened_editor()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "First.");
        await _table.Alice.UpdateCardOk(_table.Id, _jorg, Card("Jörg", description: "Changed elsewhere."));
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/codex';");
        tab.PressIn("description", "Save").PressIn("description", "Back");
        PressTool(tab, "card", _jorg).Type("description", "First. Second.");
        tab.Run("release();");

        Assert.Equal("First. Second.", tab.Value("description"));
        Assert.Contains(Newer, tab.Page);
        tab = Rebuild(tab, "reload");
        Assert.Equal("First. Second.", tab.Value("description"));
        Assert.Contains("Changed elsewhere.", tab.Page);
        Assert.Equal("Changed elsewhere.", (await CardAsync(_jorg)).Description);
        tab.PressIn("description", "Save");
        Assert.Equal("First. Second.", (await CardAsync(_jorg)).Description);
    }

    [Fact]
    public void Back_during_a_save_leaves_the_keyboard_at_the_entry()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.");
        tab.Run($"hold = 'PUT /api/adventures/{_table.Id}/codex/cards/{_jorg}';");
        tab.PressIn("description", "Save").PressIn("description", "Back");
        tab.Run("release();");
        Assert.Equal($"codex-card-{_jorg}", Focused(tab));

        // Not when the host has gone on meanwhile.
        PressTool(tab, "card", _jorg).Type("description", "Typed again.");
        tab.Run($"hold = 'PUT /api/adventures/{_table.Id}/codex/cards/{_jorg}';");
        tab.PressIn("description", "Save").PressIn("description", "Back");
        tab.Run("named('search').focus(); release();");
        Assert.Equal("search", Focused(tab));
    }

    [Theory]
    [InlineData("newer")]
    [InlineData("newer at the last moment")]
    [InlineData("refused")]
    public async Task Back_during_a_save_that_fails_leaves_the_keyboard_at_the_entry(string why)
    {
        async Task Elsewhere() => await _table.Alice.UpdateCardOk(_table.Id, _jorg, Card("Jörg", description: "Changed elsewhere."));
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.");
        if (why == "newer")
        {
            await Elsewhere();
        }
        else if (why == "refused")
        {
            tab.Type("name", "");
        }
        tab.Run($"hold = '{(why == "newer at the last moment" ? $"PUT /api/adventures/{_table.Id}/codex/cards/{_jorg}" : $"GET /api/adventures/{_table.Id}/codex")}';");
        tab.PressIn("description", "Save").PressIn("description", "Back");
        if (why == "newer at the last moment")
        {
            await Elsewhere();
        }
        tab.Run("release();");

        Assert.NotEqual("Typed here.", (await CardAsync(_jorg)).Description);
        Assert.Equal($"codex-card-{_jorg}", Focused(tab));
    }

    [Fact]
    public async Task A_save_stopped_by_a_newer_version_does_not_leave_the_reopened_editor_saying_that_it_is_saving()
    {
        const string saving = "still being saved";
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.");
        await _table.Alice.UpdateCardOk(_table.Id, _jorg, Card("Jörg", description: "Changed elsewhere."));
        // The check of the version is slow, and the page loads the Codex anew when the host comes back.
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/codex';");
        tab.PressIn("description", "Save");
        tab.Run("globalThis.first = release;");
        tab.Hash = "#/account";
        tab.Hash = Codex;
        Assert.Contains(Newer, tab.Page);
        tab.PressIn("description", "Save");
        Assert.Contains(saving, tab.Page);
        tab.Run("first();");

        Assert.DoesNotContain(saving, tab.Page);
        Assert.Contains(Newer, tab.Page);
        Assert.True(tab.Offers("Discard changes"));
        Assert.Equal("Changed elsewhere.", (await CardAsync(_jorg)).Description);
        tab.PressIn("description", "Save");
        Assert.Equal("Typed here.", (await CardAsync(_jorg)).Description);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_save_refused_while_the_user_was_away_says_why_when_they_are_back(bool backBefore)
    {
        var tab = Open().Press("New card").Type("description", "Foggy.");
        tab.Run($"hold = 'POST /api/adventures/{_table.Id}/codex/cards';");
        tab.PressIn("name", "Save");
        tab.Hash = "#/account";
        if (backBefore)
        {
            tab.Hash = Codex;
            tab.PressIn("name", "Save");
            Assert.Contains("still being saved", tab.Page);
        }
        tab.Run("release();");
        tab.Hash = Codex;
        if (!backBefore)
        {
            tab = Rebuild(tab, "reload");
        }

        const string why = "Not saved: ";
        Assert.Contains(why, tab.Page);
        Assert.DoesNotContain("still being saved", tab.Page);
        Assert.Contains(why, tab.Heard());
        Assert.Equal("Foggy.", tab.Value("description"));
        // Typed on, and saved: nothing of it is left.
        tab.Type("name", "Eldmoor");
        Assert.DoesNotContain(why, tab.Page);
        tab.PressIn("name", "Save");
        Assert.Single((await _table.Alice.CodexOk(_table.Id)).Cards, c => c.Name == "Eldmoor");
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task What_was_hidden_while_a_stopped_save_was_loading_it_stays_hidden()
    {
        var tab = PressTool(Open().Press(ShowSecrets), "card", _jorg).Type("description", "Typed here.");
        await _table.Alice.UpdateCardOk(_table.Id, _jorg, Card("Jörg", description: "Changed elsewhere."));
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/codex?secrets=true';");
        tab.PressIn("description", "Save").Press(HideSecrets);

        tab.Run("release();");

        // The newer version stops the save, so nothing is loaded after it.
        Assert.Contains(Newer, tab.Page);
        Assert.DoesNotContain("SECRET", tab.Page);
        Assert.True(tab.Offers(ShowSecrets));
    }

    [Fact]
    public void A_note_that_waits_goes_when_its_text_was_saved_after_all()
    {
        var tab = PressTool(Open(), "note", _jorg).Type("note", "Limps.");
        tab.Run($"hold = 'POST /api/adventures/{_table.Id}/codex/cards/{_jorg}/notes';");
        tab.PressIn("note", "Add note").PressIn("note", "Back");
        tab.Hash = "#/account";
        tab.Hash = Codex;
        Assert.Contains("Unsaved changes: A note on Jörg", tab.Page);

        tab.Run("release();");

        Assert.DoesNotContain("Unsaved changes", tab.Page);
        Assert.False(tab.Offers(Continue));
    }

    [Fact]
    public async Task A_save_a_newer_version_stopped_is_told_also_when_another_editor_is_open()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.");
        await _table.Alice.UpdateCardOk(_table.Id, _jorg, Card("Jörg", description: "Changed elsewhere."));
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/codex';");
        tab.PressIn("description", "Save");
        PressTool(tab, "chapter", 0);

        tab.Run("release();");

        Assert.Contains("Jörg: Not saved, because a newer version has been saved in the meantime.", tab.Run("return visible(document.getElementById('app').querySelector('.msg-error'));"));
        Assert.Equal("Mira arrives.", tab.Value("text"));
        // The editor the host left stays closed on the next visit too.
        tab = Rebuild(tab, "reload");
        Assert.Equal("null", tab.Run("return document.getElementById('app').querySelector('form');"));
        Assert.Contains("Changed elsewhere.", tab.Press(Continue).Page);
    }

    [Fact]
    public async Task A_refused_save_is_told_with_its_name_when_another_editor_is_open_but_never_with_a_dm_only_one()
    {
        var tab = PressTool(Open().Press(ShowSecrets), "card", _cult).Type("name", "");
        tab.Run($"hold = 'PUT /api/adventures/{_table.Id}/codex/cards/{_cult}?secrets=true';");
        tab.PressIn("name", "Save");
        PressTool(tab, "chapter", 0);
        tab.Run("release();");
        Assert.StartsWith("SECRET-CULT: ", tab.Run("return visible(document.getElementById('app').querySelector('.msg-error'));"), StringComparison.Ordinal);

        PressTool(tab, "card", _cult);
        tab.Run($"hold = 'PUT /api/adventures/{_table.Id}/codex/cards/{_cult}?secrets=true';");
        tab.PressIn("name", "Save").Press(HideSecrets);
        tab.Run("release();");
        Assert.StartsWith("An entry: ", tab.Run("return visible(document.getElementById('app').querySelector('.msg-error'));"), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", tab.Page);
        Assert.Equal("SECRET-PLANS", (await CardAsync(_cult)).Description);
    }

    [Fact]
    public async Task Hiding_the_dm_only_entries_holds_though_a_save_was_loading_them()
    {
        var tab = PressTool(Open().Press(ShowSecrets), "card", _jorg).Type("description", "Typed here.");
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/codex?secrets=true';");
        tab.PressIn("description", "Save").Press(HideSecrets);
        Assert.DoesNotContain("SECRET", tab.Page);

        tab.Run("release();");

        Assert.DoesNotContain("SECRET", tab.Page);
        Assert.True(tab.Offers(ShowSecrets));
        Assert.Equal("Typed here.", (await CardAsync(_jorg)).Description);
    }

    // ---- Which editor comes back, and the keyboard

    [Fact]
    public void A_dm_only_editor_that_stays_hidden_does_not_keep_another_one_from_coming_back()
    {
        var tab = PressTool(Open().Press(ShowSecrets), "card", _cult).Type("description", "SECRET, typed.");
        tab.Hash = "#/account";
        tab.Hash = Codex;
        PressTool(tab, "card", _jorg).Type("description", "Typed here.");
        tab.Hash = "#/account";
        tab.Hash = Codex;

        Assert.Equal("Typed here.", tab.Value("description"));
    }

    [Fact]
    public void The_keyboard_goes_on_at_the_entry_that_was_given_back()
    {
        var tab = PressTool(Open(), "chapter", 0).Type("text", "Pinned.").PressIn("text", "Save");
        // As a browser does: the pressed button has the focus, and the page is drawn anew.
        tab.Run("const give = pressable('Give back to the Archivist').at(-1); give.focus(); give.dispatch('click');");

        Assert.Contains("Given back to the Archivist.", tab.Page);
        Assert.NotEqual("nothing", Focused(tab));
        Assert.StartsWith("codex-", Focused(tab), StringComparison.Ordinal);
    }

    [Fact]
    public void Both_buttons_of_a_waiting_note_say_whose_they_are()
    {
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Typed here.").PressIn("description", "Back");

        Assert.Equal("Unsaved changes: Jörg | Unsaved changes: Jörg",
            tab.Run("return [...pressable('Continue editing'), ...pressable('Discard changes')].map((b) => b.attributes['aria-description']).join(' | ');"));
    }

    [Fact]
    public async Task The_words_are_german_in_the_german_ui()
    {
        (await _table.Alice.PutAsJsonAsync("/api/auth/me/language", new { language = "de" })).EnsureSuccessStatusCode();
        var tab = PressTool(Open(), "card", _jorg).Type("description", "Hier getippt.");
        await _table.Alice.UpdateCardOk(_table.Id, _jorg, Card("Jörg", description: "Woanders geändert."));
        tab.PressIn("description", "Speichern");

        Assert.Contains("Dieser Eintrag hat sich geändert, seit du angefangen hast.", tab.Page);
        Assert.Contains("Die neue Fassung", tab.Page);
        tab.PressIn("description", "Zurück");
        Assert.Contains("Ungespeicherte Änderungen: Jörg", tab.Page);
    }
}
