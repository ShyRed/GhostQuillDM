using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>
/// Going from screen to screen (wwwroot/js/app.js, spec §8): the page is no live region, so the focus goes to the new screen's heading, and a
/// screen not visited before starts at its top. The real web UI in a <see cref="BrowserTab"/> against the real server.
/// </summary>
public sealed class NavigationTests : IAsyncLifetime
{
    private readonly TestApp _app = new();
    private Table _table = null!;

    public async Task InitializeAsync() => _table = await Table.CreateAsync(_app, FakeLlmServer.Reply("The tide turns."));

    public async Task DisposeAsync()
    {
        await _table.DisposeAsync();
        _app.Dispose();
    }

    private string Adventure => $"#/adventures/{_table.Id}";

    [Fact]
    public void Another_screen_starts_at_its_top_with_the_focus_on_its_heading()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure);
        tab.Run("scrollTo(0, 5000);");

        tab.Hash = "#/account";

        Assert.StartsWith("h1: ", tab.Focused, StringComparison.Ordinal);
        Assert.Equal("0", tab.Run("return scrollY;"));
    }

    [Fact]
    public void Coming_back_to_a_screen_leaves_the_scroll_position_to_the_browser()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure);
        tab.Hash = "#/account";
        tab.Run("scrollTo(0, 700); history.back();");

        Assert.Equal(Adventure, tab.Hash);
        Assert.Equal("h1: Bereit zum Start?", tab.Focused);
        Assert.Equal("700", tab.Run("return scrollY;"));
    }

    [Fact]
    public void The_first_page_and_a_change_of_the_language_take_no_focus()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure);
        Assert.DoesNotContain("h1", tab.Focused);

        tab.Run("const lang = document.getElementById('lang'); lang.focus(); lang.value = 'de'; lang.dispatch('change');");

        Assert.StartsWith("select: ", tab.Focused, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_out_in_another_tab_moves_the_focus_like_any_other_change_of_the_screen()
    {
        var browser = new SimulatedBrowser(_table.Alice);
        (await _table.Alice.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        using var tab = new BrowserTab(browser, Adventure);
        using var other = new BrowserTab(browser, "#/account");

        tab.Press("Sign out");
        tab.TellOtherTabs();

        Assert.Equal("h1: Sign in", tab.Focused);
        Assert.Equal("h1: Sign in", other.Focused);
    }

    [Fact]
    public void Signing_in_at_a_link_puts_the_focus_on_the_page_it_leads_to()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_app.Browser()), Adventure);

        tab.Type("username", "alice").Type("password", Api.Password).Press("Sign in");

        Assert.Equal("h1: Bereit zum Start?", tab.Focused);
    }
}
